//! wafluent-core: the WhatsApp connection behind WAFluent.
//!
//! Started by the WinUI app with redirected stdio. Events go out on stdout and
//! commands come in on stdin, one JSON object per line (see `protocol.rs`).
//! Logs go to stderr. Closing stdin shuts the connection down cleanly.
#![recursion_limit = "512"]

mod actions;
mod avatars;
mod call_log;
mod calls;
mod channels;
mod media;
mod media_sniff;
mod media_upload;
mod extract;
mod favorites;
mod protocol;
mod status;
mod stickers;
mod store;

use std::collections::{HashMap, HashSet};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use log::{error, info, warn};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::sync::{Notify, mpsc};
use whatsapp_rust::prelude::*;

use protocol::{Command, DownloadWhen, Event as Out};
use store::{ChatMeta, FullNameSource, PushNameSource, Store, StoredMessage, format_phone, normalize_jid};

type Tx = mpsc::UnboundedSender<Out>;
type Db = Arc<Mutex<Store>>;

/// The kind of work a history page was requested for. Wire requests and view insertions are
/// deliberately separate: an answer can update the store without moving any view.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum HistoryKind {
    InitialPage,
    ScrollBack,
    Around,
    MediaBackfill,
    /// Reserved for the incoming group-history bundle path; like an unmatched chunk it is
    /// store-only and must never acquire a conversation view's insertion policy.
    #[allow(dead_code)]
    GroupBundle,
}

impl HistoryKind {
    fn as_str(self) -> &'static str {
        match self {
            Self::InitialPage => "initialPage",
            Self::ScrollBack => "scrollBack",
            Self::Around => "around",
            Self::MediaBackfill => "mediaBackfill",
            Self::GroupBundle => "groupBundle",
        }
    }

    fn insertion(self) -> Insertion {
        match self {
            Self::InitialPage => Insertion::Replace,
            Self::ScrollBack => Insertion::Prepend,
            Self::Around => Insertion::Reveal,
            Self::MediaBackfill | Self::GroupBundle => Insertion::StoreOnly,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Insertion {
    Replace,
    Prepend,
    Reveal,
    StoreOnly,
}

impl Insertion {
    fn as_str(self) -> &'static str {
        match self {
            Self::Replace => "replace",
            Self::Prepend => "prepend",
            Self::Reveal => "reveal",
            Self::StoreOnly => "storeOnly",
        }
    }
}

const DEFAULT_HISTORY_PAGE: u32 = 50;
const MAX_HISTORY_PAGE: u32 = 500;

fn history_page_count(ab_count: i32, fallback: u32) -> u32 {
    if ab_count > 0 {
        (ab_count as u32).min(MAX_HISTORY_PAGE)
    } else {
        fallback.clamp(1, MAX_HISTORY_PAGE)
    }
}

/// One policy snapshot per connection, shared by the UI, app watchdog and vendor registry.
#[derive(Clone, Copy, Debug)]
struct HistoryPolicy {
    count: u32,
    timeout: Duration,
}

impl HistoryPolicy {
    fn from_ab(count: i32, timeout: Duration) -> Self {
        let timeout_ms = timeout.as_millis().clamp(1_000, 120_000) as u64;
        Self {
            count: history_page_count(count, DEFAULT_HISTORY_PAGE),
            timeout: Duration::from_millis(timeout_ms),
        }
    }

    fn timeout_ms(self) -> u64 {
        self.timeout.as_millis() as u64
    }
}

impl Default for HistoryPolicy {
    fn default() -> Self {
        Self { count: DEFAULT_HISTORY_PAGE, timeout: Duration::from_secs(10) }
    }
}

/// The full message address a request is anchored to, not just its bare id.
#[derive(Clone, Debug)]
struct HistoryAnchor {
    remote_jid: String,
    from_me: bool,
    id: String,
    participant: String,
    /// Unix seconds, as stored and displayed by the app.
    ts: i64,
}

impl HistoryAnchor {
    fn empty(chat_id: &str) -> Self {
        Self {
            remote_jid: chat_id.to_string(),
            from_me: false,
            id: String::new(),
            participant: String::new(),
            ts: 0,
        }
    }
}

/// One owned request. `request_id` belongs to the requesting view; `session_id` is the current
/// phone request and changes on an alternate-address retry. Pending work is keyed by request_id.
#[derive(Clone, Debug)]
struct Pending {
    request_id: String,
    session_id: Option<String>,
    chat_id: String,
    address_generation: String,
    generation: u64,
    /// Authenticated connection this owner was registered under; zero is local-only work.
    connection_generation: u64,
    anchor: HistoryAnchor,
    request_address: String,
    count: u32,
    timeout: Duration,
    kind: HistoryKind,
    insertion: Insertion,
    view: &'static str,
    state: &'static str,
    other_tried: bool,
    dedup_key: Option<(String, String)>,
}

/// Pending owners and terminal ids share one lock, so registration, cancellation, a response,
/// and a watchdog cannot all believe they won the same request. Tombstones last for the process
/// lifetime: evicting them would reopen request-id/session ABA for sufficiently late events.
#[derive(Default)]
struct HistoryRegistry {
    pending: HashMap<String, Pending>,
    finished: HashSet<String>,
}

impl HistoryRegistry {
    fn finish(&mut self, request_id: String) {
        self.finished.insert(request_id);
    }
}

/// The first sync after linking. The phone sends the recent chats, then (asked for a full sync, as
/// the Windows client asks) a year of older history. The app stays on its loading screen until the
/// recent part is in; the rest arrives behind the open app.
#[derive(Default)]
struct FirstSync {
    /// Linked, and the recent chats aren't all here yet.
    active: bool,
    started: Option<std::time::Instant>,
    /// When the phone last sent history by itself (not the answer to a chat's own request).
    last_chunk: Option<std::time::Instant>,
    progress: u32,
    connected: bool,
    /// "Syncing older messages…" is showing over the chat list.
    banner: bool,
}

/// Kept in the store while the first sync runs, so closing the app half-way doesn't lose it.
const FIRST_SYNC_FLAG: &str = "first_sync_pending";

/// Settings › Download attachments: when each kind is saved as its message arrives, and whether the
/// automatic ones pause on a connection Windows charges for.
#[derive(Clone, Copy)]
pub(crate) struct Downloads {
    photos: DownloadWhen,
    videos: DownloadWhen,
    audio: DownloadWhen,
    documents: DownloadWhen,
    metered: bool,
}

impl Default for Downloads {
    /// Nothing is fetched unasked until the app says otherwise (it does, as it starts).
    fn default() -> Self {
        Self {
            photos: DownloadWhen::Open,
            videos: DownloadWhen::Open,
            audio: DownloadWhen::Open,
            documents: DownloadWhen::Open,
            metered: false,
        }
    }
}

/// The biggest attachment saved without being asked, whatever its kind: one clip can be most of a
/// gigabyte, and the disk is the user's.
const AUTOMATIC_LIMIT: u64 = 16 * 1024 * 1024;

impl Downloads {
    /// Whether an attachment is saved as it arrives: its kind is set to "always", the connection
    /// isn't metered, and it isn't too big. Everything else waits for its chat to be opened.
    fn automatic(&self, media_type: &str, bytes: u64) -> bool {
        if self.metered || bytes > AUTOMATIC_LIMIT {
            return false;
        }
        let when = match media_type {
            "image" | "sticker" => self.photos,
            "video" => self.videos,
            "audio" => self.audio,
            _ => self.documents,
        };
        when == DownloadWhen::Always
    }
}

/// Everything the event handlers share.
#[derive(Clone)]
pub(crate) struct Ctx {
    tx: Tx,
    pub(crate) db: Db,
    pub(crate) data_dir: PathBuf,
    /// Pinged whenever the chat list changed in bulk; a debounced task sends one snapshot.
    pub(crate) chats_dirty: Arc<Notify>,
    /// Owned history requests by the requesting view's request id, including their current
    /// phone session, full anchor, address generation and insertion policy.
    history_requests: Arc<Mutex<HistoryRegistry>>,
    /// AB policy captured once on Connected and shared by every owned request.
    history_policy: Arc<Mutex<HistoryPolicy>>,
    /// Short critical sections for generation-checked connection-state commits after awaits.
    /// Vendor calls and history decoding stay outside this lock.
    connection_events: Arc<tokio::sync::Mutex<()>>,
    /// Profile-picture fetch queue (see avatars.rs).
    pub(crate) avatars: mpsc::UnboundedSender<avatars::Request>,
    /// Attachment download queue (see media.rs).
    media: mpsc::UnboundedSender<media::Request>,
    /// (chat, anchor message) -> owning request for media details. Failed, cancelled, timed-out
    /// and retired requests release only their own key, so an old outcome cannot free a new owner.
    backfill: Arc<Mutex<HashMap<(String, String), String>>>,
    /// Spaces those requests out so a long chat doesn't flood the phone.
    backfill_gate: Arc<tokio::sync::Mutex<()>>,
    /// Pinged whenever the call history changed; a debounced task sends the list (call_log.rs).
    pub(crate) calls_dirty: Arc<Notify>,
    /// Pinged whenever the status updates changed; a debounced task sends the list (status.rs).
    pub(crate) statuses_dirty: Arc<Notify>,
    /// The call that's ringing or in progress (see calls.rs).
    pub(crate) calls: Arc<Mutex<calls::Calls>>,
    /// Where the first sync after linking has got to.
    sync: Arc<Mutex<FirstSync>>,
    /// How attachments are saved as they arrive (Settings › Download attachments).
    downloads: Arc<Mutex<Downloads>>,
    /// Pinged on logging out: this process ends, and the app starts another on a clean session.
    quit: Arc<Notify>,
}

impl Ctx {
    pub(crate) fn send(&self, event: Out) {
        let _ = self.tx.send(event);
    }

    /// A lifecycle state for the app's banner or loading screen. `detail` is the *key* of the
    /// sentence that goes beside it and `detail_arg` what that sentence names (an error's text, a
    /// percentage): the app holds those words in its own language (Helpers/Loc), so the core says
    /// which sentence it is and never what language to say it in.
    fn status(&self, state: &'static str, detail: Option<&'static str>, detail_arg: Option<String>) {
        let (first, progress) = {
            let sync = self.sync();
            (sync.active, sync.active.then_some(sync.progress))
        };
        self.send(Out::Status { state, detail, detail_arg, first, progress });
    }

    fn sync(&self) -> std::sync::MutexGuard<'_, FirstSync> {
        self.sync.lock().unwrap_or_else(|p| p.into_inner())
    }

    fn downloads(&self) -> std::sync::MutexGuard<'_, Downloads> {
        self.downloads.lock().unwrap_or_else(|p| p.into_inner())
    }

    fn history_policy(&self) -> HistoryPolicy {
        *self.history_policy.lock().unwrap_or_else(|p| p.into_inner())
    }

    fn history(&self) -> std::sync::MutexGuard<'_, HistoryRegistry> {
        self.history_requests.lock().unwrap_or_else(|p| p.into_inner())
    }

    pub(crate) fn db(&self) -> std::sync::MutexGuard<'_, Store> {
        self.db.lock().unwrap_or_else(|p| p.into_inner())
    }
}

fn main() {
    let mut logger = env_logger::Builder::from_env(
        // Call signalling is logged (ids only): a call that fails can only be understood from it.
        // Message reception is logged by the library only for stanzas it cannot decrypt and hands
        // back as a placeholder — a view-once the phone keeps to itself, a fanout for a kind this
        // client has no shape for — and it names each one with its id, which is the only report
        // that such a message arrived at all: nothing is stored for it anywhere else.
        env_logger::Env::default().default_filter_or(
            "info,whatsapp_rust=warn,whatsapp_rust::client::lifecycle=info,whatsapp_rust::message::receive=info,wacore=warn,whatsapp_rust::handlers::call=debug",
        ),
    );
    // Recon: the library tags some of its logs with targets of their own ("Client/AppState"), and
    // a target with a slash cannot be named in the spec string — env_logger reads it as a regex and
    // drops the whole spec. Set here, matching is a plain prefix, and the batches say whether a
    // collection was read to the end. lifecycle=info (in the spec above) carries the reconnect,
    // backoff and pause/resume lines. The keepalive target keeps the default level: its warnings
    // (a failed ping, the watchdog forcing a reconnect) are logged, but not every routine ping.
    for module in ["Client/AppState", "Client/Contacts", "Client/AccountSync"] {
        logger.filter_module(module, log::LevelFilter::Debug);
    }
    logger.target(env_logger::Target::Stderr).init();

    let data_dir = data_dir();
    if let Err(e) = std::fs::create_dir_all(&data_dir) {
        eprintln!("cannot create {}: {e}", data_dir.display());
        std::process::exit(1);
    }
    media_upload::clear_scratch(&data_dir.join("media").join("upload"));

    let rt = tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()
        .expect("tokio runtime");
    rt.block_on(run(data_dir));
}

/// `--data-dir <path>`, defaulting to %LOCALAPPDATA%\WAFluent.
fn data_dir() -> PathBuf {
    let args: Vec<String> = std::env::args().collect();
    if let Some(i) = args.iter().position(|a| a == "--data-dir")
        && let Some(dir) = args.get(i + 1)
    {
        return PathBuf::from(dir);
    }
    let base = std::env::var_os("LOCALAPPDATA").map(PathBuf::from).unwrap_or_else(|| PathBuf::from("."));
    base.join("WAFluent")
}

async fn run(dir: PathBuf) {
    let (tx, mut rx) = mpsc::unbounded_channel::<Out>();

    // Single writer keeps stdout lines whole.
    let writer = tokio::spawn(async move {
        let mut out = tokio::io::stdout();
        while let Some(event) = rx.recv().await {
            let Ok(mut line) = serde_json::to_vec(&event) else { continue };
            line.push(b'\n');
            if out.write_all(&line).await.is_err() || out.flush().await.is_err() {
                break;
            }
        }
    });

    let store = match Store::open(&dir.join("wafluent.db")) {
        Ok(s) => s,
        Err(e) => {
            let _ = tx.send(Out::Status {
                state: "error",
                detail: Some("text.localDatabase"),
                detail_arg: Some(e.to_string()),
                first: false,
                progress: None,
            });
            return;
        }
    };
    // Reading a number's layout out of the phone-number metadata costs 150 ms the first time —
    // more than a whole page of a chat. Read it now, on a thread of its own, while the app
    // connects, rather than in the middle of the first group page that shows a number.
    std::thread::spawn(|| {
        let _ = format_phone("15551234567");
    });
    let (avatar_tx, avatar_rx) = mpsc::unbounded_channel();
    let (media_tx, media_rx) = mpsc::unbounded_channel();
    // Closed in the middle of its first sync: it carries on from the loading screen.
    let first_sync = store.flag(FIRST_SYNC_FLAG);
    let ctx = Ctx {
        tx,
        db: Arc::new(Mutex::new(store)),
        data_dir: dir.clone(),
        chats_dirty: Arc::new(Notify::new()),
        history_requests: Arc::default(),
        history_policy: Arc::default(),
        connection_events: Arc::default(),
        avatars: avatar_tx,
        media: media_tx,
        backfill: Arc::default(),
        backfill_gate: Arc::default(),
        calls: Arc::default(),
        calls_dirty: Arc::new(Notify::new()),
        statuses_dirty: Arc::new(Notify::new()),
        sync: Arc::new(Mutex::new(FirstSync {
            active: first_sync,
            started: first_sync.then(std::time::Instant::now),
            ..Default::default()
        })),
        downloads: Arc::default(),
        quit: Arc::new(Notify::new()),
    };
    ctx.status("starting", None, None);
    // Sticker, favourites and call-log mutations arrive as native events now (0.9.0 dispatches
    // those app-state collections itself; see on_event) — the patch's sinks for them are gone.
    // These two have their dispatch side back with the 0.9 port: every <call> stanza reaches
    // link_call, and a channel stanza that is not a post reaches channel_note (the call sites are
    // listed in vendor/README.md).
    whatsapp_rust::wafluent_hooks::on_link_call({
        let ctx = ctx.clone();
        move |m| calls::link_call(&ctx, m)
    });
    whatsapp_rust::wafluent_hooks::on_channel_note({
        let ctx = ctx.clone();
        move |note| channels::note(&ctx, note)
    });

    ctx.db().call_cards_once();
    // Show what we already have while connecting.
    let cached = ctx.db().chats();
    if !cached.is_empty() {
        ctx.send(Out::Chats { chats: cached });
    }
    if let Some((_, path, _)) = ctx.db().avatar(avatars::SELF_ID).filter(|(_, p, _)| !p.is_empty()) {
        ctx.send(Out::Avatar { chat_id: avatars::SELF_ID.into(), path: Some(path) });
    }

    status::send(&ctx);   // the rail's dot: status updates kept from before
    spawn_snapshot_debouncer(ctx.clone());
    spawn_first_sync_watch(ctx.clone());
    spawn_expiry(ctx.clone());
    call_log::spawn_debouncer(ctx.clone());
    status::spawn_debouncer(ctx.clone());
    call_log::backfill_notices_once(&ctx);
    avatars::retry_missing_once(&ctx);

    let session = dir.join("whatsapp.db");
    let backend = match SqliteStore::open(&session.to_string_lossy()).await {
        Ok(b) => b,
        Err(e) => {
            ctx.status("error", Some("text.sessionStore"), Some(e.to_string()));
            return;
        }
    };

    // Paired the way WhatsApp for Windows pairs (the whole row of its device properties, which go
    // together): the phone then sends a year of history, not just the last few messages of the
    // newest chats. Only read when linking; a PC that's already linked keeps what it has.
    let windows = whatsapp_rust::wacore::store::DevicePropsOverride::new()
        .with_os("Windows")
        .with_platform_type(wa::device_props::PlatformType::UWP)
        .with_require_full_sync(true)
        .with_history_sync_config({
            let mut config = whatsapp_rust::wacore::store::device::default_history_sync_config();
            config.full_sync_days_limit = Some(365);
            config.on_demand_ready = Some(true);
            config.complete_on_demand_ready = Some(true);
            config
        });

    let bot = Bot::builder()
        .with_backend(backend)
        .with_device_props(windows)
        .with_watched_ab_props([
            whatsapp_rust::wacore::iq::abprops::web::HISTORY_SYNC_ON_DEMAND_MESSAGE_COUNT,
        ])
        .on_qr_code({
            let ctx = ctx.clone();
            move |code, timeout| {
                let ctx = ctx.clone();
                async move {
                    ctx.status("qr", None, None);
                    ctx.send(Out::Qr { code, timeout_secs: timeout.as_secs() });
                }
            }
        })
        .on_message({
            let ctx = ctx.clone();
            move |m| {
                let ctx = ctx.clone();
                async move {
                    if let Some(vote) = extract::poll_vote(&m.message) {
                        poll_vote(&ctx, &m.client, &m.info, vote).await;
                    } else {
                        on_message(&ctx, &m.message, &m.info);
                        let chat_id = m.info.source.chat.to_non_ad_string();
                        // Settings › Download attachments: its file is saved now, when its kind says so.
                        auto_download(&ctx, &chat_id, &m.info.id);
                        // A group this PC hasn't a name for (it wasn't in the phone's history): ask for it.
                        if ctx.db().group_is_nameless(&chat_id) {
                            name_group(&ctx, &m.client, chat_id);
                        }
                    }
                }
            }
        })
        .on_event({
            let ctx = ctx.clone();
            move |event, client| {
                let ctx = ctx.clone();
                // The vendor runs handlers on independent tasks and does not guarantee cross-event
                // ordering. Capture the generation at dispatch, before the async body can be delayed
                // by a newer connection, so an old disconnect cannot retire or relabel the new one.
                let event_generation = client.connection_generation();
                async move { on_event(&ctx, &client, event, event_generation).await }
            }
        })
        .build()
        .await;

    let bot = match bot {
        Ok(bot) => bot,
        Err(e) => {
            ctx.status("error", Some("text.couldNotStart"), Some(e.to_string()));
            return;
        }
    };

    let handle = bot.spawn();
    let client = handle.client();
    avatars::spawn(ctx.clone(), Arc::clone(&client), avatar_rx);
    media::spawn(ctx.clone(), Arc::clone(&client), media_rx);

    // Commands from the UI until it closes stdin.
    let mut lines = BufReader::new(tokio::io::stdin()).lines();
    loop {
        // Logged out (here, or from the phone): whatsapp-rust's client doesn't reconnect after that,
        // and the session it keeps is no use, so no new QR code would ever come. This process
        // ends instead; the app deletes the session and starts a fresh one (CoreClient.cs).
        let line = tokio::select! {
            line = lines.next_line() => match line {
                Ok(Some(line)) => line,
                _ => break,
            },
            _ = ctx.quit.notified() => {
                info!("logged out: stopping, for the app to start a new link");
                break;
            }
        };
        let line = line.trim_start_matches('\u{feff}').trim();
        if line.is_empty() {
            continue;
        }
        match serde_json::from_str::<Command>(line) {
            Ok(cmd) => on_command(&ctx, &client, cmd).await,
            Err(e) => warn!("bad command {line:?}: {e}"),
        }
    }

    info!("shutting down");
    // Bounded: after the server refused the session (a 401 connect failure) the client can sit in
    // its shutdown for good, and this process has to end either way for the app to start a new link.
    let _ = tokio::time::timeout(Duration::from_secs(3), handle.shutdown()).await;
    drop(ctx);
    let _ = tokio::time::timeout(Duration::from_secs(2), writer).await;
    // That bound is not enough on its own: what wedges then keeps the runtime from ever returning
    // from block_on, so the process would live on with nothing to do, holding whatsapp.db, and the
    // app would wait for a stdout that never closes. The store is closed above; end here.
    std::process::exit(0);
}

/// History sync and app-state sync produce hundreds of changes in bursts;
/// send at most one full chat list per 700 ms.
fn spawn_snapshot_debouncer(ctx: Ctx) {
    tokio::spawn(async move {
        loop {
            ctx.chats_dirty.notified().await;
            tokio::time::sleep(Duration::from_millis(700)).await;
            let chats = ctx.db().chats();
            ctx.send(Out::Chats { chats });
        }
    });
}

/// Clear the older-history strip through one transition. `force` is for a terminal chunk or
/// connection event; the watchdog and owned-request outcomes use the same 45-second quiet bound.
fn clear_older_banner(ctx: &Ctx, force: bool) {
    let (cleared, connected) = {
        let mut sync = ctx.sync();
        let quiet = sync.last_chunk.map(|t| t.elapsed());
        let cleared = !sync.active
            && sync.banner
            && (force || quiet.is_none_or(|quiet| quiet > Duration::from_secs(45)));
        if cleared {
            sync.banner = false;
        }
        (cleared, sync.connected)
    };
    if cleared && connected {
        ctx.status("connected", None, None);
    }
}

/// The first sync mustn't hold the loading screen for good: a phone that goes quiet for half a
/// minute (or never starts) ends it, and what's missing is asked for chat by chat as before.
/// The same for "Syncing older messages…" when the last of the older history never says it's done.
fn spawn_first_sync_watch(ctx: Ctx) {
    tokio::spawn(async move {
        loop {
            tokio::time::sleep(Duration::from_secs(2)).await;
            let stalled = {
                let sync = ctx.sync();
                let quiet = sync.last_chunk.map(|t| t.elapsed());
                let limit = if sync.last_chunk.is_some() { 300 } else { 90 };
                sync.active
                    && (quiet.is_some_and(|q| q > Duration::from_secs(30))
                        || sync.started.is_some_and(|t| t.elapsed() > Duration::from_secs(limit)))
            };
            if stalled {
                first_sync_end(&ctx, "the phone went quiet");
            } else {
                clear_older_banner(&ctx, false);
            }
        }
    });
}

/// The recent chats are in (or the phone stopped sending): the app leaves its loading screen.
fn first_sync_end(ctx: &Ctx, why: &str) {
    let connected = {
        let mut sync = ctx.sync();
        if !sync.active {
            return;
        }
        sync.active = false;
        sync.banner = false;
        sync.connected
    };
    ctx.db().remove_flag(FIRST_SYNC_FLAG);
    info!("first sync over: {why}");
    ctx.chats_dirty.notify_one();
    ctx.status(if connected { "connected" } else { "connecting" }, None, None);
}

/// A chunk of history the phone sent by itself. While the first sync runs it moves the loading
/// screen's bar; the recent part finishing (or older history starting) ends it. After that, older
/// history shows as a strip over the chat list until it's done.
fn history_progress(ctx: &Ctx, kind: i32, progress: Option<u32>) {
    use wa::history_sync::HistorySyncType as Kind;
    let recent = kind == Kind::RECENT as i32;
    let older = kind == Kind::FULL as i32;
    let (first, done) = {
        let mut sync = ctx.sync();
        sync.last_chunk = Some(std::time::Instant::now());
        let first = sync.active;
        if first && recent {
            sync.progress = sync.progress.max(progress.unwrap_or(0).min(100));
        } else if first && kind == Kind::INITIAL_BOOTSTRAP as i32 {
            sync.progress = sync.progress.max(3);
        }
        let done = first && ((recent && progress.is_some_and(|p| p >= 100)) || older);
        (first, done)
    };
    if done {
        first_sync_end(ctx, "the recent chats are in");
    } else if first {
        ctx.status("syncing", Some("text.loadingYourChatsEllipsis"), None);
        return;
    }
    if !older {
        return;
    }
    match progress {
        Some(p) if p < 100 => {
            ctx.sync().banner = true;
            ctx.status("syncing", Some("text.syncingOlderMessagesPercent"), Some(p.to_string()));
        }
        _ => clear_older_banner(ctx, true),
    }
}

/// A chunk that could not be decoded is terminal too: it must not leave the first-sync screen or
/// an older-history percentage up as though more of the same chunk were still coming.
fn history_chunk_failed(ctx: &Ctx, kind: i32, reason: &str) {
    use wa::history_sync::HistorySyncType as Kind;
    let first = ctx.sync().active;
    if first {
        first_sync_end(ctx, &format!("history chunk failed: {reason}"));
    } else if kind == Kind::FULL as i32 {
        clear_older_banner(ctx, true);
    }
}

/// Disappearing messages: once a minute, messages whose time is up are removed here too.
fn spawn_expiry(ctx: Ctx) {
    tokio::spawn(async move {
        loop {
            let expired = ctx.db().expired(store::unix_now());
            let mut chats = std::collections::BTreeSet::new();
            for (chat_id, id) in expired {
                if chat_id == status::CHAT {
                    status::remove(&ctx, &id);   // a status update is 24 hours old
                    ctx.statuses_dirty.notify_one();
                    continue;
                }
                if ctx.db().delete_message(&chat_id, &id) {
                    ctx.send(Out::MessageRemoved { chat_id: chat_id.clone(), message_id: id });
                    chats.insert(chat_id);
                }
            }
            // Pins that ran out unpin themselves, like on the phone.
            chats.extend(ctx.db().expire_pins(store::unix_now()));
            for chat_id in chats {
                send_chat(&ctx, &chat_id);
            }
            tokio::time::sleep(Duration::from_secs(60)).await;
        }
    });
}

/// A toast: `key` names the sentence (the app holds the words, in the language it runs in) and
/// `args` fills its named holes — `{name}`, `{count}` — with words the app can say as they are,
/// or with a token it knows a word for (`{action: "chat.archive"}`, `{what: "video"}`).
pub(crate) fn toast(ctx: &Ctx, ok: bool, key: &'static str, args: &[(&str, &str)]) {
    let named: std::collections::HashMap<String, String> =
        args.iter().map(|(k, v)| ((*k).to_string(), (*v).to_string())).collect();
    ctx.send(Out::Notice { ok, key, args: (!named.is_empty()).then_some(named) });
}

/// A notice in the middle of a chat, shown at once: which sentence it is and who it names. It has
/// no text of its own — the app says it in the language it runs in.
pub(crate) fn add_notice(ctx: &Ctx, chat_id: &str, notice: serde_json::Value, ts: i64) {
    let stored = StoredMessage {
        id: format!("notice-{ts}-{:x}", rand_u32()),
        from_me: false,
        sender: String::new(),
        push_name: String::new(),
        ts,
        kind: "system".into(),
        text: String::new(),
        file_name: String::new(),
        status: 0,
    };
    let dto = {
        let db = ctx.db();
        db.insert_message(chat_id, &stored);
        db.insert_extra(chat_id, &stored.id, &[], Some(&notice));
        db.to_dto(chat_id, stored)
    };
    ctx.send(Out::Message { chat_id: chat_id.to_string(), message: dto });
}

/// A call's card in its chat (like the one the phone writes): on your side when you made the
/// call. `result`: connected | missed | rejected | cancelled; `duration`: seconds talked.
pub(crate) fn add_call_card(ctx: &Ctx, chat_id: &str, outgoing: bool, video: bool, result: &str, duration: i64, ts: i64) {
    let stored = StoredMessage {
        // "notice-": the Calls page has this call from its own log, not from this message.
        id: format!("notice-{ts}-{:x}", rand_u32()),
        from_me: outgoing,
        sender: String::new(),
        push_name: String::new(),
        ts,
        kind: "call".into(),
        text: extract::call_title(video, result == "missed").into(),
        file_name: String::new(),
        status: 0,
    };
    let details = serde_json::json!({ "call": { "video": video, "result": result, "duration": duration.max(0) } });
    let dto = {
        let db = ctx.db();
        db.insert_message(chat_id, &stored);
        db.insert_extra(chat_id, &stored.id, &[], Some(&details));
        db.to_dto(chat_id, stored)
    };
    ctx.send(Out::Message { chat_id: chat_id.to_string(), message: dto });
    send_chat(ctx, chat_id);
}

fn rand_u32() -> u32 {
    let mut b = [0u8; 4];
    let _ = getrandom::fill(&mut b);
    u32::from_le_bytes(b)
}

/// The chat's disappearing-messages timer changed (here, on the phone, or by the other side).
pub(crate) fn ephemeral_changed(ctx: &Ctx, chat_id: &str, seconds: u32, who: &str, ts: i64) {
    let previous = ctx.db().ephemeral(chat_id);
    if !ctx.db().set_ephemeral(chat_id, seconds) {
        return;   // already so (our own change coming back)
    }
    add_notice(
        ctx,
        chat_id,
        extract::notice(extract::ephemeral_key(seconds, previous), json!({ "who": who_arg(who), "when": seconds })),
        ts,
    );
    send_chat(ctx, chat_id);
}

async fn on_command(ctx: &Ctx, client: &Arc<Client>, cmd: Command) {
    // A channel isn't a chat: nobody is typing in it or online, and reading it tells no one.
    if let Command::WatchPresence { chat_id } | Command::SendTyping { chat_id, .. } | Command::MarkRead { chat_id } = &cmd
        && channels::is_channel(chat_id)
    {
        return;
    }
    match cmd {
        Command::Reconnect => {
            // The app saw Windows wake from suspend: the socket died silently and the keepalive
            // needs minutes to notice. Tear it down and reconnect now, skipping the backoff.
            info!("reconnect requested by the app (power resume)");
            client.reconnect_immediately().await;
        }
        Command::LoadChannels => channels::load(ctx, client),
        Command::SearchChannels { query } => channels::search(ctx, client, query),
        Command::ChannelAction { chat_id, action } => channels::action(ctx, client, chat_id, action),
        Command::CallAudio { data } => calls::microphone(ctx, &data),
        Command::SetFavourites { ids } => favorites::set(ctx, client, ids),
        Command::JoinCallLink { url, video } => calls::join_link(ctx, client, url, video),
        Command::LoadCalls => call_log::send(ctx),
        Command::LoadStatuses => status::send(ctx),
        Command::StatusSeen { ids } => status::seen(ctx, client, ids),
        Command::ReplyStatus { id, text } => status::reply(ctx, client, id, text).await,
        Command::DeleteCall { id } => {
            if ctx.db().remove_call(&id) {
                call_log::send(ctx);
            }
        }
        Command::CreateCallLink { video } => call_log::create_link(ctx, client, video),
        Command::StartCall { chat_id, video } => calls::start(ctx, client, chat_id, video),
        Command::AcceptCall { call_id, video } => calls::accept(ctx, client, call_id, video),
        Command::CallVideo { data } => calls::camera(ctx, &data),
        Command::SetCallVideo { on } => calls::set_video(ctx, client, on),
        Command::RejectCall { call_id } => calls::reject(ctx, client, call_id).await,
        Command::EndCall => calls::end(ctx, client, "ended").await,
        Command::MuteCall { muted } => calls::mute(ctx, muted),
        Command::LoadMessages { chat_id, limit, request_id, generation } => {
            if channels::is_channel(&chat_id) {
                let messages = ctx.db().messages(&chat_id, limit.unwrap_or(300));
                // What's kept at once (when there is any), then the channel's newest posts from WhatsApp.
                if !messages.is_empty() {
                    queue_sender_pictures(ctx, &chat_id, &messages);
                    ctx.send(Out::Messages { chat_id: chat_id.clone(), messages });
                }
                channels::posts(ctx, client, chat_id, false);
                return;
            }
            load_initial_page(ctx, chat_id, limit.unwrap_or(300), request_id, generation);
        }
        Command::LoadOlderUntil {
            chat_id,
            before_ts,
            before_id,
            before_from_me,
            before_participant,
            until_ts,
            target_id,
            target_from_me,
            target_participant,
            request_id,
            generation,
        } => load_around(
            ctx,
            chat_id,
            before_ts,
            before_id,
            before_from_me,
            before_participant,
            until_ts,
            target_id,
            target_from_me,
            target_participant,
            request_id,
            generation,
        ),
        Command::CancelHistory { request_id } => cancel_history(ctx, &request_id),
        Command::MessageInfo { chat_id, message_id } => {
            let receipts = ctx.db().receipts(&chat_id, &message_id);
            ctx.send(Out::MessageInfo { chat_id, message_id, receipts });
        }
        Command::SearchMessages { chat_id, query } => {
            let (results, oldest_ts) = {
                let db = ctx.db();
                (db.search(&chat_id, &query), db.oldest_ts(&chat_id))
            };
            ctx.send(Out::SearchResults { chat_id, query, results, oldest_ts });
        }
        Command::FindMessageAt { chat_id, ts } => {
            let found = ctx.db().message_at(&chat_id, ts);
            ctx.send(Out::FoundMessage {
                chat_id,
                message_id: found.as_ref().map(|f| f.0.clone()),
                ts: found.map_or(ts, |f| f.1),
            });
        }
        Command::LoadOlder { chat_id, .. } if channels::is_channel(&chat_id) => channels::posts(ctx, client, chat_id, true),
        Command::LoadOlder {
            chat_id,
            before_ts,
            before_id,
            before_from_me,
            before_participant,
            limit,
            request_id,
            generation,
        } => {
            load_older(
                ctx,
                Some(client),
                chat_id,
                before_ts,
                before_id,
                before_from_me,
                before_participant,
                limit.unwrap_or(100),
                request_id,
                generation,
            );
        }
        Command::VotePoll { chat_id, message_id, options } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { vote_poll(&ctx, &client, chat_id, message_id, options).await });
        }
        Command::OpenNumber { phone } => open_number(ctx, client, &phone).await,
        Command::LoadStickers => {
            let (favorites, stickers) = {
                let db = ctx.db();
                (db.favorites(), db.recent_stickers(32))
            };
            ctx.send(Out::Stickers { favorites, stickers });
        }
        Command::SetStickerFavorite {
            chat_id,
            message_id,
            id,
            favorite,
        } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move {
                stickers::set_favorite(&ctx, &client, chat_id, message_id, id, favorite).await;
            });
        }
        Command::RemoveRecentSticker { id } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { stickers::remove_recent(&ctx, &client, id).await });
        }
        Command::SendMedia {
            chat_id,
            path,
            kind,
            caption,
            mime,
            width,
            height,
            seconds,
            thumb,
            temp_id,
            waveform,
        } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            let media = actions::Outgoing { path, kind, caption, mime, width, height, seconds, thumb, waveform };
            let id = temp_id.clone();
            let (start_tx, start_rx) = tokio::sync::oneshot::channel();
            let task = tokio::spawn(async move {
                // The registration is visible before a fast upload can remove it.
                let _ = start_rx.await;
                actions::send_media(&ctx, &client, chat_id, media, temp_id.clone()).await;
                actions::uploads().remove(&temp_id);
            });
            actions::uploads().insert(id, task.abort_handle());
            let _ = start_tx.send(());
        }
        Command::CancelSend { temp_id } => {
            if let Some(task) = actions::uploads().remove(&temp_id) {
                task.abort();
            }
        }
        Command::SendContacts { chat_id, contacts } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::send_contacts(&ctx, &client, chat_id, contacts).await });
        }
        Command::SendPoll { chat_id, question, options, multiple, hide_voters, end_time } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            let poll = actions::NewPoll { question, options, multiple, hide_voters, end_time };
            tokio::spawn(async move { actions::send_poll(&ctx, &client, chat_id, poll).await });
        }
        Command::SendGif { to, path, width, height, seconds, thumb } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::send_gif(&ctx, &client, to, path, width, height, seconds, thumb).await });
        }
        Command::SendStored { chat_id, message_id, to } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::forward(&ctx, &client, chat_id, message_id, vec![to], false).await });
        }
        Command::SetPresence { available } => {
            let client = Arc::clone(client);
            tokio::spawn(async move {
                let result = if available { client.presence().set_available().await } else { client.presence().set_unavailable().await };
                if let Err(e) = result {
                    warn!("presence {available} failed: {e}");
                }
            });
        }
        Command::WatchPresence { chat_id } => {
            if chat_id.ends_with("@g.us") {
                return; // group typing arrives without subscribing
            }
            let Ok(jid) = chat_id.parse::<Jid>() else { return };
            let client = Arc::clone(client);
            tokio::spawn(async move {
                if let Err(e) = client.presence().subscribe(jid).await {
                    warn!("presence subscribe {chat_id} failed: {e}");
                }
            });
        }
        Command::SendTyping { chat_id, state } => {
            use whatsapp_rust::wacore::types::presence::ChatActivity;
            if ctx.db().is_me(&chat_id) {
                return;   // nobody to tell in "Message yourself"
            }
            let Ok(jid) = chat_id.parse::<Jid>() else { return };
            let state = match state.as_str() {
                "typing" => ChatActivity::Typing,
                "recording" => ChatActivity::RecordingAudio,
                _ => ChatActivity::Idle,
            };
            let client = Arc::clone(client);
            tokio::spawn(async move {
                if let Err(e) = client.chatstate().send(&jid, state).await {
                    warn!("typing state to {jid} failed: {e}");
                }
            });
        }
        Command::DownloadMedia { chat_id, message_id, force } => {
            let _ = ctx.media.send(media::Request { chat_id, message_id, force });
        }
        Command::StorageUsage => storage_usage(&ctx),
        Command::SetDownloads { photos, videos, audio, documents, metered } => {
            *ctx.downloads() = Downloads { photos, videos, audio, documents, metered };
            info!("downloads: photos {photos:?}, videos {videos:?}, audio {audio:?}, documents {documents:?}, metered {metered}");
        }
        Command::DeleteMedia { chat_id, message_id } => delete_media(&ctx, &chat_id, message_id.as_deref()),
        Command::BackfillMedia { chat_id, before_id, request_id, generation } => {
            backfill_media(ctx, Some(client), chat_id, before_id, request_id, generation);
        }
        Command::GroupMembers { chat_id } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { group_members(&ctx, &client, chat_id).await });
        }
        Command::SendText { chat_id, text, reply_to, temp_id, mentions, link, everyone } => {
            // Sending waits on the server; keep reading commands meanwhile.
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { send_text(&ctx, &client, chat_id, text, reply_to, temp_id, mentions, link, everyone).await });
        }
        Command::ChatAction { chat_id, action, until_ms } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::chat_action(&ctx, &client, chat_id, action, until_ms).await });
        }
        Command::SaveContact { chat_id, first_name, last_name, sync_to_phone } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::save_contact(&ctx, &client, chat_id, first_name, last_name, sync_to_phone).await });
        }
        Command::ReportContact { chat_id } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::report_contact(&ctx, &client, chat_id).await });
        }
        Command::ExportLines { chat_id } => {
            let lines = ctx.db().export_lines(&chat_id);
            ctx.send(Out::ExportLines { chat_id, lines });
        }
        Command::Forward { chat_id, message_id, to } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::forward(&ctx, &client, chat_id, message_id, to, true).await });
        }
        Command::PinMessage { chat_id, message_id, pin, duration } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::pin_message(&ctx, &client, chat_id, message_id, pin, duration).await });
        }
        Command::EditMessage { chat_id, message_id, text } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::edit_message(&ctx, &client, chat_id, message_id, text).await });
        }
        Command::StarMessage { chat_id, message_id, star } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::star_message(&ctx, &client, chat_id, message_id, star).await });
        }
        Command::DeleteMessage { chat_id, message_id, for_everyone } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::delete_message(&ctx, &client, chat_id, message_id, for_everyone).await });
        }
        Command::Report { chat_id, message_id } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::report(&ctx, &client, chat_id, message_id).await });
        }
        Command::LoadStarred => {
            let items = ctx.db().starred();
            ctx.send(Out::Starred { items });
        }
        Command::SetEphemeral { chat_id, seconds } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::set_ephemeral(&ctx, &client, chat_id, seconds).await });
        }
        Command::LoadContacts => {
            // What's stored, at once; then again with the block list as it is now (someone
            // blocked on the phone since the app connected).
            let contacts = ctx.db().contacts();
            ctx.send(Out::Contacts { contacts });
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move {
                update_blocklist(&ctx, &client).await;
                let contacts = ctx.db().contacts();
                ctx.send(Out::Contacts { contacts });
            });
        }
        Command::SetGroupSubject { chat_id, subject } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::set_group_subject(&ctx, &client, chat_id, subject).await });
        }
        Command::SetGroupDescription { chat_id, description } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::set_group_description(&ctx, &client, chat_id, description).await });
        }
        Command::SetGroupPicture { chat_id, path } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::set_group_picture(&ctx, &client, chat_id, path).await });
        }
        Command::AddGroupMembers { chat_id, members } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::add_group_members(&ctx, &client, chat_id, members).await });
        }
        Command::CreateGroup { subject, members } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::create_group(&ctx, &client, subject, members).await });
        }
        Command::SaveNewContact { phone, first_name, last_name, sync_to_phone } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move {
                let Some(chat_id) = resolve_number(&ctx, &client, &phone).await else { return };
                actions::save_contact(&ctx, &client, chat_id.clone(), first_name, last_name, sync_to_phone).await;
                ctx.send(Out::Opened { chat_id });
            });
        }
        Command::LoadChatMedia { chat_id } => {
            let (media, docs, links) = ctx.db().chat_media(&chat_id);
            ctx.send(Out::ChatMedia { chat_id, media, docs, links });
        }
        Command::SetPinned { chat_id, pinned } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { set_pinned(&ctx, &client, chat_id, pinned).await });
        }
        Command::React { chat_id, message_id, emoji } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { react(&ctx, &client, chat_id, message_id, emoji).await });
        }
        Command::MarkRead { chat_id } => {
            let chat = {
                let db = ctx.db();
                db.mark_read(&chat_id);
                db.chat(&chat_id)
            };
            if let Some(chat) = chat {
                ctx.send(Out::Chat { chat });
            }
        }
        Command::Logout => {
            let _ = client.logout().await;
            forget_everything(ctx);
        }
    }
}

/// A group's name, asked from WhatsApp and kept: for a group stored without one, which would
/// otherwise show as its number.
pub(crate) fn name_group(ctx: &Ctx, client: &Arc<Client>, chat_id: String) {
    let (ctx, client) = (ctx.clone(), client.clone());
    tokio::spawn(async move {
        let Ok(jid) = chat_id.parse::<Jid>() else { return };
        match client.groups().fetch_metadata(&jid).await {
            Ok(meta) if meta.subject.as_deref().is_some_and(|s| !s.is_empty()) => {
                ctx.db().set_chat_name(&chat_id, meta.subject.as_deref().unwrap_or(""));
                send_chat(&ctx, &chat_id);
            }
            Ok(_) => {}
            Err(e) => warn!("name of a group: {e}"),
        }
    });
}

/// A group's members for the @mention list (you left out), named as the chat list names them.
/// A group changed here: its members and details are read again and sent.
pub(crate) async fn refresh_group(ctx: &Ctx, client: &Arc<Client>, chat_id: String) {
    group_members(ctx, client, chat_id).await;
}

async fn group_members(ctx: &Ctx, client: &Arc<Client>, chat_id: String) {
    let Ok(jid) = chat_id.parse::<Jid>() else { return };
    let meta = match client.groups().fetch_metadata(&jid).await {
        Ok(meta) => meta,
        Err(e) => {
            warn!("members of {chat_id}: {e}");
            return;
        }
    };
    let info = {
        let db = ctx.db();
        let mine = |p: &whatsapp_rust::features::GroupParticipant| {
            db.is_me(&p.jid.to_non_ad_string()) || p.phone_number.as_ref().is_some_and(|pn| db.is_me(&pn.to_non_ad_string()))
        };
        let creator = meta.creator_pn.as_ref().or(meta.creator.as_ref()).map(|j| j.to_non_ad_string());
        crate::protocol::GroupInfoDto {
            members: meta.participants.len() as u32,
            contacts: meta
                .participants
                .iter()
                .filter(|p| !mine(p))
                .filter(|p| db.is_saved(&p.phone_number.as_ref().unwrap_or(&p.jid).to_non_ad_string()))
                .count() as u32,
            creator: match &creator {
                Some(c) if db.is_me(c) => extract::SELF.to_string(),
                Some(c) => db.person_name(c, ""),
                None => String::new(),
            },
            created: meta.creation_time.unwrap_or(0) as i64,
            description: meta.description.clone().unwrap_or_default(),
            admin: meta.participants.iter().any(|p| mine(p) && p.is_admin()),
        }
    };
    ctx.send(Out::GroupInfo { chat_id: chat_id.clone(), info });
    if meta.subject.as_deref().is_some_and(|s| !s.is_empty()) && ctx.db().group_is_nameless(&chat_id) {
        ctx.db().set_chat_name(&chat_id, meta.subject.as_deref().unwrap_or(""));
        send_chat(ctx, &chat_id);
    }
    let members = {
        let db = ctx.db();
        meta.participants
            .iter()
            .filter(|p| !db.is_me(&p.jid.to_non_ad_string()))
            .map(|p| {
                let id = p.jid.to_non_ad_string();
                let pn = p.phone_number.as_ref().map(|j| j.to_non_ad_string());
                let name = db.person_label(pn.as_deref().unwrap_or(&id), "");
                crate::protocol::MemberDto {
                    chat_id: db.canonical(pn.as_deref().unwrap_or(&id)),
                    phone: pn.as_ref().map(|j| j.split('@').next().unwrap_or("").to_string()).unwrap_or_default(),
                    jid: id,
                    name,
                }
            })
            .collect::<Vec<_>>()
    };
    ctx.send(Out::GroupMembers { chat_id, members });
}

#[allow(clippy::too_many_arguments)]
async fn send_text(
    ctx: &Ctx,
    client: &Arc<Client>,
    chat_id: String,
    text: String,
    reply_to: Option<String>,
    temp_id: String,
    mentions: Vec<String>,
    link: Option<protocol::LinkPreview>,
    everyone: bool,
) {
    let jid = match chat_id.parse::<Jid>() {
        Ok(jid) => jid,
        Err(e) => {
            ctx.send(Out::SendFailed { chat_id, temp_id, reason: format!("Bad chat id: {e}") });
            return;
        }
    };

    // A reply carries a copy of what it quotes (kind, text) plus who wrote it.
    let quoted = reply_to.as_deref().and_then(|id| {
        let db = ctx.db();
        let m = db.message(&chat_id, id)?;
        let media = db.media_dto(&chat_id, id);
        Some((m, media))
    });
    let (message, quote) = match quoted {
        Some((m, media)) => {
            let participant = if m.from_me {
                let own = client.persistence_manager().get_device_snapshot();
                // Same address family as the chat: LID chats quote your LID.
                let mine = if jid.server == Server::Lid { own.lid.as_ref().or(own.pn.as_ref()) } else { own.pn.as_ref().or(own.lid.as_ref()) };
                mine.map(|j| j.to_non_ad_string()).unwrap_or_default()
            } else if m.sender.is_empty() {
                chat_id.clone()
            } else {
                m.sender.clone()
            };
            let (mime, seconds) = media.as_ref().map_or((String::new(), 0), |d| (d.mime.clone(), d.seconds));
            let quoted = extract::quoted_message(&m.kind, &m.text, &m.file_name, &mime, seconds);
            let context = whatsapp_rust::wacore::proto_helpers::build_quote_context(m.id.clone(), participant.clone(), &quoted);
            let quote = extract::Quote { id: m.id, sender: participant, kind: "", text: m.text, file_name: m.file_name };
            (wa::Message::text_with_context(text.clone(), context), Some(quote))
        }
        None => (wa::Message::text(text.clone()), None),
    };
    // @mentions ride in the context (a plain text message becomes an extended one).
    let message = if mentions.is_empty() && link.is_none() {
        message
    } else {
        let mut message = message;
        let mut ext = message.extended_text_message.as_option().cloned().unwrap_or_else(|| {
            let mut ext = wa::message::ExtendedTextMessage::default();
            ext.text = Some(text.clone());
            ext
        });
        if !mentions.is_empty() {
            let mut context = ext.context_info.as_option().cloned().unwrap_or_default();
            context.mentioned_jid = mentions.clone();
            // "@all": the everyone marker newer apps show, plus every member's mention (so all are pinged).
            if everyone {
                context.non_jid_mentions = Some(1);
            }
            ext.context_info = MessageField::some(context);
        }
        // The link card: WhatsApp shows it from these fields.
        if let Some(link) = &link {
            ext.matched_text = Some(link.url.clone());
            ext.title = (!link.title.is_empty()).then(|| link.title.clone());
            ext.description = (!link.description.is_empty()).then(|| link.description.clone());
            ext.jpeg_thumbnail = link.thumb.as_deref().and_then(|p| std::fs::read(p).ok()).filter(|t| !t.is_empty());
        }
        message.conversation = None;
        message.extended_text_message = MessageField::some(ext);
        message
    };

    // The card is kept like a received one (thumb and link details), so the bubble shows it.
    let card = link.is_some().then(|| extract::content(&message)).flatten();
    let timer = ctx.db().ephemeral(&chat_id);
    let sent = match client.send_message(jid, extract::with_expiration(message, timer)).await {
        Ok(sent) => sent,
        Err(e) => {
            warn!("send to {chat_id} failed: {e}");
            ctx.send(Out::SendFailed { chat_id, temp_id, reason: e.to_string() });
            return;
        }
    };

    let (dto, chat) = {
        let db = ctx.db();
        let stored = StoredMessage {
            id: sent.message_id.to_string(),
            from_me: true,
            sender: String::new(),
            push_name: String::new(),
            ts: store::unix_now(),
            kind: "text".into(),
            text,
            file_name: String::new(),
            status: 1,
        };
        db.ensure_chat(&chat_id, chat_id.ends_with("@g.us"));
        db.insert_message(&chat_id, &stored);
        db.set_expiry(&chat_id, &stored.id, stored.ts, timer);
        if let Some(card) = &card {
            db.insert_extra(&chat_id, &stored.id, &card.thumb, card.extra.as_ref());
        }
        if let Some(quote) = &quote {
            db.insert_quote(&chat_id, &stored.id, quote);
        }
        (db.to_dto(&chat_id, stored), db.chat(&chat_id))
    };
    ctx.send(Out::Sent { chat_id, temp_id, message: dto });
    if let Some(chat) = chat {
        ctx.send(Out::Chat { chat });
    }
}

/// Complete a live pin control from its transport envelope. The body carries the parent key;
/// the envelope carries the operation time and, for a group, the author when the body omitted it.
fn fill_pin_envelope(control: &mut extract::Control, is_group: bool, sender: &str, server_timestamp_ms: i64) {
    if let extract::Control::Pin(pin) = control {
        if pin.server_timestamp_ms <= 0 {
            pin.server_timestamp_ms = server_timestamp_ms;
        }
        if is_group && pin.parent.participant.is_empty() {
            pin.parent.participant = sender.to_string();
        }
    }
}

/// Delete-for-everyone, edits and pins arriving as messages.
fn apply_control(ctx: &Ctx, chat_id: &str, control: extract::Control, who: &str, event_key: extract::PinKey) {
    match control {
        extract::Control::Revoke(id) => {
            if ctx.db().set_deleted(chat_id, &id) {
                send_message_update(ctx, chat_id, &id);
                send_chat(ctx, chat_id);
            }
        }
        extract::Control::Edit(id, content) => {
            if ctx.db().set_edited(chat_id, &id, &content.text) {
                send_message_update(ctx, chat_id, &id);
                send_chat(ctx, chat_id);
            }
        }
        extract::Control::Pin(control) => {
            let at_ms = control.sender_timestamp_ms;
            let pinned = control.pinned;
            let event = control.with_event(event_key);
            let changed = ctx.db().apply_pin(chat_id, &event);
            if pinned && changed {
                // "Abdullah pinned a message", like the phone shows in the chat.
                add_notice(
                    ctx,
                    chat_id,
                    extract::notice("notice.pinned", json!({ "who": who_arg(who) })),
                    if at_ms > 0 { at_ms / 1000 } else { store::unix_now() },
                );
            }
            send_chat(ctx, chat_id);
        }
    }
}

pub(crate) fn send_chat(ctx: &Ctx, chat_id: &str) {
    if let Some(chat) = ctx.db().chat(chat_id) {
        ctx.send(Out::Chat { chat });
    }
}

pub(crate) fn send_message_update(ctx: &Ctx, chat_id: &str, message_id: &str) {
    let dto = {
        let db = ctx.db();
        db.message(chat_id, message_id).map(|m| db.to_dto(chat_id, m))
    };
    match dto {
        Some(message) => {
            info!("message update for {chat_id}/{message_id}");
            ctx.send(Out::MessageUpdated { chat_id: chat_id.to_string(), message });
        }
        None => warn!("message update for an unknown message {chat_id}/{message_id}"),
    }
}

/// "Mark as unread": a dot in the list (no number), like the phone, until the chat is opened.
pub(crate) fn mark_unread(ctx: &Ctx, chat_id: &str) {
    ctx.db().set_marked_unread(chat_id, true);
}

/// Who you blocked, from the server (the phone manages the list too).
fn refresh_blocklist(ctx: &Ctx, client: &Arc<Client>) {
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move { update_blocklist(&ctx, &client).await });
}

/// Fetches the block list and stores it (with each blocked person's number where known).
async fn update_blocklist(ctx: &Ctx, client: &Arc<Client>) {
    {
        let Ok(entries) = client.blocking().get_blocklist().await else { return };
        let mut ids = Vec::new();
        let (total, mut numbered) = (entries.len(), 0);
        for entry in entries {
            // WhatsApp lists blocks by LID; contacts are known by number. Keep the number
            // for each, so a blocked contact is recognised even with no chat.
            if entry.jid.is_lid()
                && let Ok(Some(known)) = client.get_lid_pn_entry(&entry.jid).await
            {
                ctx.db().set_number(&entry.jid.to_non_ad_string(), &known.phone_number);
                numbered += 1;
            }
            ids.push(chat_for(&ctx, &client, &entry.jid).await);
        }
        // Still unknown: ask WhatsApp for each saved contact's LID (once per contact list),
        // so the blocked LIDs can be matched to contacts by number.
        if numbered < total {
            let contacts = ctx.db().contact_number_jids();
            let flag = format!("contact_lids_v1_{}", contacts.len());
            if !ctx.db().flag(&flag) {
                let mut learned = 0;
                for chunk in contacts.chunks(100) {
                    let jids: Vec<Jid> = chunk.iter().filter_map(|j| j.parse().ok()).collect();
                    match client.contacts().is_on_whatsapp(&jids).await {
                        Ok(results) => {
                            let db = ctx.db();
                            for r in results {
                                let number = r.pn_jid.as_ref().unwrap_or(&r.jid);
                                if let Some(lid) = r.lid.as_ref().filter(|_| number.is_pn()) {
                                    db.set_number(&lid.to_non_ad_string(), &number.user);
                                    learned += 1;
                                } else if r.jid.is_lid() && let Some(pn) = &r.pn_jid {
                                    db.set_number(&r.jid.to_non_ad_string(), &pn.user);
                                    learned += 1;
                                }
                            }
                        }
                        Err(e) => warn!("looking up contacts' LIDs failed: {e}"),
                    }
                }
                let _ = ctx.db().set_flag(&flag);
                info!("contact LIDs learned: {learned} of {}", contacts.len());
            }
        }
        info!("blocklist: {total} blocked, {numbered} with a known number");
        ctx.db().set_blocklist(&ids);
        ctx.chats_dirty.notify_one();
    }
}

/// A chat setting from the phone with its date: taken only when it's the newest heard for that
/// chat (see `Store::setting_is_newest`). True when it was.
async fn chat_setting_at(ctx: &Ctx, client: &Arc<Client>, jid: &Jid, kind: &str, ts: i64, apply: impl FnOnce(&Store, &str)) -> bool {
    let id = chat_for(ctx, client, jid).await;
    let (taken, chat) = {
        let db = ctx.db();
        db.ensure_chat(&id, id.ends_with("@g.us"));   // settings come before the chats on a new link
        let taken = db.setting_is_newest(&id, kind, ts);
        if taken {
            apply(&db, &id);
        }
        (taken, db.chat(&id))
    };
    if taken {
        if let Some(chat) = chat {
            ctx.send(Out::Chat { chat });
        }
        ctx.chats_dirty.notify_one();
    }
    taken
}

/// Order a contact mutation by its own timestamp when present. Only an incremental update with
/// no wire time uses receipt time; an untimed full replay stays at zero and cannot look newer.
fn contact_action_ts(
    action_timestamp: Option<whatsapp_rust::wacore::time::Timestamp>,
    from_full_sync: bool,
) -> i64 {
    action_timestamp.map(|t| t.as_millis()).unwrap_or_else(|| {
        if from_full_sync {
            0
        } else {
            whatsapp_rust::wacore::time::now_millis()
        }
    })
}

fn contact_update_source(
    action_timestamp: Option<whatsapp_rust::wacore::time::Timestamp>,
    from_full_sync: bool,
) -> FullNameSource {
    if action_timestamp.is_some() || from_full_sync {
        FullNameSource::AppState
    } else {
        FullNameSource::AppStateLive
    }
}

/// `None` means no name field was carried; `Some("")` is an explicit clear.
fn contact_update_name(action: &wa::sync_action_value::ContactAction) -> Option<&str> {
    action.full_name.as_deref().or(action.first_name.as_deref())
}

/// A contact address accepted at the app-state boundary. The vendor parser already collapses
/// `@c.us`; normalize_jid also covers strings read directly from an older cache.
fn contact_jid(value: &str) -> Option<String> {
    let jid = value.parse::<Jid>().ok()?;
    if !jid.is_pn() && !jid.is_lid() {
        return None;
    }
    Some(normalize_jid(&jid.to_non_ad_string()))
}

/// Link only pairwise LID/PN evidence. A same-namespace alias or a lone optional field is not
/// allowed to merge two existing chats; Store::add_alias still checks row conflicts before moving.
fn link_contact_pair(db: &Store, left: &str, right: &str) {
    let (Ok(left_jid), Ok(right_jid)) = (left.parse::<Jid>(), right.parse::<Jid>()) else { return };
    let opposite = (left_jid.is_lid() && right_jid.is_pn()) || (left_jid.is_pn() && right_jid.is_lid());
    if !opposite {
        return;
    }
    let left = normalize_jid(&left_jid.to_non_ad_string());
    let right = normalize_jid(&right_jid.to_non_ad_string());
    if left != right {
        db.add_alias(&left, &right);
    }
}

/// The stored chat for a JID. The phone may name a chat by phone number while we keep
/// it under its LID (or the reverse): try the other form from the LID<->number map.
pub(crate) async fn chat_for(ctx: &Ctx, client: &Arc<Client>, jid: &Jid) -> String {
    let raw = jid.to_non_ad_string();
    let id = ctx.db().canonical(&raw);
    if ctx.db().chat(&id).is_some() {
        return id;
    }
    if let Ok(Some(entry)) = client.get_lid_pn_entry(jid).await {
        let other = if raw.ends_with("@lid") {
            format!("{}@s.whatsapp.net", entry.phone_number)
        } else {
            format!("{}@lid", entry.lid)
        };
        let db = ctx.db();
        let other = db.canonical(&other);
        if db.chat(&other).is_some() {
            db.add_alias(&raw, &other);
            return other;
        }
    }
    id
}

/// LID-only chats show a phone number once we know it: copy the connection's
/// LID<->number map (display only; it doesn't merge chats).
async fn learn_phone_numbers(ctx: &Ctx, client: &Arc<Client>) {
    let lids = ctx.db().lid_chats_without_number();
    let mut learned = 0;
    for lid in lids {
        let Ok(jid) = lid.parse::<Jid>() else { continue };
        if let Ok(Some(entry)) = client.get_lid_pn_entry(&jid).await {
            ctx.db().set_number(&lid, &entry.phone_number);
            learned += 1;
        }
    }
    if learned > 0 {
        info!("phone numbers learned for {learned} chats");
        ctx.chats_dirty.notify_one();
    }
}

/// Pins (regular_low) and mutes (regular_high) were ignored before; pull the full
/// state from the phone once so the list matches it. Later changes arrive as events.
/// The stored collection versions are reset first: regular_low was stuck on a patch
/// the server keeps resending ("expected 15, got 14"), so no pin change got through.
fn resync_chat_settings_once(ctx: &Ctx, client: &Arc<Client>) {
    // v4: the records are taken by date now (the newest wins), so the resync is worth doing once more.
    const FLAG: &str = "chat_settings_synced_v4";
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move {
        learn_phone_numbers(&ctx, &client).await;
        if ctx.db().flag(FLAG) {
            return;
        }
        use whatsapp_rust::sync_task::MajorSyncTask;
        use whatsapp_rust::wacore::appstate::patch_decode::WAPatchName;
        use whatsapp_rust::wacore::appstate::hash::HashState;
        let backend = client.persistence_manager().backend();
        for name in [WAPatchName::RegularLow, WAPatchName::RegularHigh] {
            if let Err(e) = backend.set_version(name.as_str(), HashState::default()).await {
                warn!("could not reset {}: {e}", name.as_str());
            }
            let _ = backend.clear_mutation_macs(name.as_str()).await;
            client.process_sync_task(MajorSyncTask::AppStateSync { name, full_sync: true }).await;
        }
        let _ = ctx.db().set_flag(FLAG);
        info!("chat settings resynced: {} pinned", ctx.db().pinned_count());
        ctx.chats_dirty.notify_one();
    });
}

/// A sticker starred or unstarred on the phone (app state, via the patched library).
fn favorite_sticker(ctx: &Ctx, client: &Arc<Client>, update: &whatsapp_rust::wacore::types::events::FavoriteStickerUpdate) {
    let action = &update.action;
    let key = if update.filehash.is_empty() {
        action.image_hash.clone().unwrap_or_default()
    } else {
        update.filehash.clone()
    };
    if key.is_empty() {
        return;
    }
    info!(
        "sticker event: key={} full={} fav={:?} url={} dp={} mk={} enc={} flen={:?} mime={:?} img={} lottie={:?}",
        key.chars().take(12).collect::<String>(),
        update.from_full_sync,
        action.is_favorite,
        action.url.is_some(),
        action.direct_path.is_some(),
        action.media_key.is_some(),
        action.file_enc_sha256.is_some(),
        action.file_length,
        action.mimetype.as_deref(),
        action.image_hash.is_some(),
        action.is_lottie,
    );
    // A full sync replays a key's whole star/unstar history in one burst; applying every
    // intermediate state makes the panel flicker, deletes files an earlier add just fetched
    // and re-triggers every failed download on each StickersChanged. Collapse the burst to
    // the last state per key.
    lock(&STICKER_PENDING).insert(key, update.clone());
    if !STICKER_DRAIN.swap(true, std::sync::atomic::Ordering::SeqCst) {
        let (ctx, client) = (ctx.clone(), Arc::clone(client));
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(700)).await;
            STICKER_DRAIN.store(false, std::sync::atomic::Ordering::SeqCst);
            let pending = std::mem::take(&mut *lock(&STICKER_PENDING));
            for (key, update) in pending {
                apply_favorite_sticker(&ctx, &client, &key, &update);
            }
        });
    }
}

static STICKER_PENDING: std::sync::LazyLock<Mutex<HashMap<String, whatsapp_rust::wacore::types::events::FavoriteStickerUpdate>>> = std::sync::LazyLock::new(|| Mutex::new(HashMap::new()));
static STICKER_DRAIN: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

fn lock<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|p| p.into_inner())
}

fn apply_favorite_sticker(ctx: &Ctx, client: &Arc<Client>, key: &str, update: &whatsapp_rust::wacore::types::events::FavoriteStickerUpdate) {
    let action = &update.action;
    // When the star happened, for the panel's order: the mutation's own action time, not the
    // local filing time — a full sync re-files everything and would order by replay otherwise.
    let media_ts = update
        .action_timestamp
        .unwrap_or(update.timestamp)
        .as_millis();
    let star_ts = media_ts / 1000;
    if action.is_favorite == Some(false) {
        // Un-starred on the phone (WA Web writes every change as a Set, so this is the remove).
        ctx.db().remove_favorite(key);
        info!(
            "favourite sticker removed (full sync: {})",
            update.from_full_sync
        );
        ctx.send(Out::StickersChanged);
        return;
    }
    // The key is the base64 plaintext SHA-256 of the sticker file; kept on the row, it lets the
    // download pass validation and lets a chat copy be found by hash when the mutation omits the
    // CDN fields (a live star omits them).
    let hash = store::sticker_file_hash(key);
    let build = |a: &wa::sync_action_value::StickerAction| -> Option<extract::Media> {
        Some(extract::Media {
            media_type: "sticker",
            direct_path: a.direct_path.clone()?,
            media_key: a.media_key.clone()?,
            file_sha256: hash.clone().unwrap_or_default(),
            file_enc_sha256: a.file_enc_sha256.clone()?,
            file_length: a.file_length.unwrap_or(0),
            mimetype: a.mimetype.clone().unwrap_or_else(|| "image/webp".into()),
            width: a.width.unwrap_or(0),
            height: a.height.unwrap_or(0),
            seconds: 0,
            waveform: Vec::new(),
            url: a.url.clone().unwrap_or_default(),
            media_key_timestamp: media_ts,
            is_lottie: a.is_lottie == Some(true),
            is_avatar: a.is_avatar_sticker == Some(true),
            ..Default::default()
        })
    };
    // Added. A full-sync mutation carries the CDN fields; a live one carries only the filehash —
    // the base64 plaintext SHA-256 of the file — because the phone assumes you already have the
    // sticker. The copy that came in a chat carried the same hash on its message, so its media
    // details are filed under the favourite and the fetch falls back to that copy on its own.
    let copy = hash
        .as_ref()
        .and_then(|h| ctx.db().sticker_copy_by_file_sha256(h));
    let (media, source) = if let Some(m) = build(action) {
        (Some(m), "mutation fields")
    } else {
        (copy.clone(), "chat copy")
    };
    match media {
        Some(mut media) => {
            if let Some(copy) = &copy {
                // StickerAction carries only the download fields. Keep the rest when this PC has
                // seen the same file in a chat; never replace a mutation value with an older one.
                if media.url.is_empty() {
                    media.url = copy.url.clone()
                }
                if media.sticker_sent_ts == 0 {
                    media.sticker_sent_ts = copy.sticker_sent_ts
                }
                if media.emojis.is_empty() {
                    media.emojis = copy.emojis.clone()
                }
                if media.accessibility_label.is_empty() {
                    media.accessibility_label = copy.accessibility_label.clone();
                }
                media.animated |= copy.animated;
                media.is_lottie |= copy.is_lottie;
                media.is_avatar |= copy.is_avatar;
                media.is_ai_sticker |= copy.is_ai_sticker;
                if media.premium == 0 {
                    media.premium = copy.premium
                }
            }
            media.media_key_timestamp = media_ts;
            let sound = hash
                .as_ref()
                .and_then(|h| ctx.db().sticker_audio_copy_by_file_sha256(h));
            let audio_healed = {
                let db = ctx.db();
                db.set_favorite(key, &media, star_ts);
                sound
                    .as_ref()
                    .map(|track| db.heal_favorite_audio_from_copy(&media, track))
                    .unwrap_or_default()
            };
            if !media.direct_path.is_empty() {
                // Fetched now, while its link is good: the panel is usually opened days later, and
                // an app-state link that has expired is one the phone can't be asked to upload
                // again (there's no message behind it).
                let _ = ctx.media.send(media::Request { chat_id: store::FAVORITES.into(), message_id: key.to_string(), force: false });
            }
            for healed in audio_healed {
                let _ = ctx.media.send(media::Request {
                    chat_id: store::FAVORITES.into(),
                    message_id: store::sound_key(&healed),
                    force: false,
                });
            }
            info!(
                "favourite sticker added (full sync: {}, from {source})",
                update.from_full_sync
            );
        }
        None => {
            // Starred on the phone, but no copy of the file here: list it anyway (the panel shows
            // it without an image) and ask for a full app-state sync — the full-sync mutation
            // carries the media fields a live one omits, and the fetch then gets the file.
            // Full-sync events themselves never retrigger this, so a phone that omits the fields
            // everywhere cannot loop us.
            ctx.db().set_favorite(
                key,
                &extract::Media {
                    media_type: "sticker",
                    direct_path: String::new(),
                    media_key: Vec::new(),
                    file_sha256: hash.clone().unwrap_or_default(),
                    file_enc_sha256: Vec::new(),
                    file_length: action.file_length.unwrap_or(0),
                    mimetype: action
                        .mimetype
                        .clone()
                        .unwrap_or_else(|| "image/webp".into()),
                    width: action.width.unwrap_or(0),
                    height: action.height.unwrap_or(0),
                    seconds: 0,
                    waveform: Vec::new(),
                    url: action.url.clone().unwrap_or_default(),
                    media_key_timestamp: media_ts,
                    is_lottie: action.is_lottie == Some(true),
                    is_avatar: action.is_avatar_sticker == Some(true),
                    ..Default::default()
                },
                star_ts,
            );
            if !update.from_full_sync
                && !STICKER_RESYNC_PENDING.swap(true, std::sync::atomic::Ordering::SeqCst)
            {
                let client = Arc::clone(client);
                tokio::spawn(async move {
                    tokio::time::sleep(Duration::from_secs(8)).await;
                    STICKER_RESYNC_PENDING.store(false, std::sync::atomic::Ordering::SeqCst);
                    info!("favourite sticker had no copy here: re-syncing the app state for its media fields");
                    resync_app_state_collections(&client).await;
                });
            }
        }
    }
    ctx.send(Out::StickersChanged);
}

/// A sticker message whose file hash is a favourite's key re-files that favourite under the
/// message's media details (the star arrived before the message, or the file came back from
/// the phone's favourites tray) and fetches it now. Takes the caller's store guard: locking
/// ctx.db() again here would deadlock against the guard the message store already holds.
fn heal_favorites_from_copy(
    ctx: &Ctx,
    db: &Store,
    m: &extract::Media,
    sound: Option<&extract::Media>,
) {
    let healed = db.heal_favorite_from_copy(m);
    for key in &healed {
        info!("favourite sticker re-filed from a chat copy: {}", key.chars().take(12).collect::<String>());
        let _ = ctx.media.send(media::Request { chat_id: store::FAVORITES.into(), message_id: key.clone(), force: false });
    }
    let audio_healed = sound
        .map(|track| db.heal_favorite_audio_from_copy(m, track))
        .unwrap_or_default();
    for key in &audio_healed {
        let _ = ctx.media.send(media::Request {
            chat_id: store::FAVORITES.into(),
            message_id: store::sound_key(key),
            force: false,
        });
    }
    if !healed.is_empty() || !audio_healed.is_empty() {
        ctx.send(Out::StickersChanged);
    }
}

pub(crate) const STICKERS_SYNCED: &str = "favorite_stickers_synced_v9";

/// Favourite stickers were dropped before the library patch; pull the app state once more
/// so the ones starred earlier arrive too. Later changes come as they happen. v6: favourites
/// are ordered by the mutation's star time and heal from chat copies, and a fresh full sync
/// re-files the existing rows with both. v7: the same replay now prints every contact update
/// and removal, to date the entry of a contact whose name the phone's sync leaves out. v8: one
/// more replay, this time with the library's per-mutation app-state log at debug, so a contact
/// entry that is sent and dropped says so instead of looking like one that was never sent. v9:
/// schema 3 deliberately replaced unreleased sticker metadata, so favorites are replayed into it.
fn resync_stickers_once(ctx: &Ctx, client: &Arc<Client>) {
    const FLAG: &str = STICKERS_SYNCED;
    if ctx.db().flag(FLAG) {
        return;
    }
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move {
        // After the chat settings resync, which touches two of these.
        tokio::time::sleep(Duration::from_secs(20)).await;
        resync_app_state_collections(&client).await;
        let _ = ctx.db().set_flag(FLAG);
        info!("favourite stickers synced: {}", ctx.db().favorites().len());
        // The same replay is the only way the app-state contacts come back, and it has been seen
        // to start past the beginning of a collection, leaving the first stretch of it unapplied
        // for good. One line with the tally makes a short replay a number to read, not a hunch:
        // WhatsApp Web holds 314 of these for this account.
        let (names, lids) = ctx.db().named_contacts();
        info!("contacts after replay: {names} address-book names, {lids} of them under a LID");
    });
}

/// Force a full app-state replay at link and when the server asks for fresh contact state.
/// This covers favourite-sticker media fields and both contact collections (CriticalUnblockLow
/// for contact/lid_contact, RegularLow for out_contact).
async fn resync_app_state_collections(client: &Arc<Client>) {
    use whatsapp_rust::sync_task::MajorSyncTask;
    use whatsapp_rust::wacore::appstate::hash::HashState;
    use whatsapp_rust::wacore::appstate::patch_decode::WAPatchName;
    let backend = client.persistence_manager().backend();
    for name in [
        WAPatchName::CriticalBlock,
        WAPatchName::CriticalUnblockLow,
        WAPatchName::Regular,
        WAPatchName::RegularLow,
        WAPatchName::RegularHigh,
    ] {
        if let Err(e) = backend.set_version(name.as_str(), HashState::default()).await {
            warn!("could not reset {}: {e}", name.as_str());
        }
        let _ = backend.clear_mutation_macs(name.as_str()).await;
        client.process_sync_task(MajorSyncTask::AppStateSync { name, full_sync: true }).await;
    }
}

/// A server-requested contact replay has one running worker and a separate request bit. Every
/// caller sets both; the worker clears REQUESTED immediately before each await. Completion then
/// atomically either consumes a request that arrived during the await and runs again, or clears
/// RUNNING when none arrived. A later caller therefore starts a new worker instead of being lost.
const CONTACT_RESYNC_RUNNING: u32 = 1;
const CONTACT_RESYNC_REQUESTED: u32 = 2;
static CONTACT_RESYNC_STATE: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);

fn contact_resync_requested(state: u32) -> u32 {
    state | CONTACT_RESYNC_RUNNING | CONTACT_RESYNC_REQUESTED
}

fn contact_resync_begin(state: u32) -> u32 {
    state & !CONTACT_RESYNC_REQUESTED
}

fn contact_resync_finished(state: u32) -> u32 {
    if state & CONTACT_RESYNC_REQUESTED != 0 { CONTACT_RESYNC_RUNNING } else { 0 }
}

fn spawn_contact_resync(client: &Arc<Client>) {
    use std::sync::atomic::Ordering::SeqCst;
    let previous = CONTACT_RESYNC_STATE
        .try_update(SeqCst, SeqCst, |state| Some(contact_resync_requested(state)))
        .expect("the contact-resync request transition always has a next state");
    if previous & CONTACT_RESYNC_RUNNING != 0 {
        return;
    }
    let client = Arc::clone(client);
    tokio::spawn(async move {
        loop {
            CONTACT_RESYNC_STATE
                .try_update(SeqCst, SeqCst, |state| Some(contact_resync_begin(state)))
                .expect("the contact-resync begin transition always has a next state");
            resync_app_state_collections(&client).await;
            let previous = CONTACT_RESYNC_STATE
                .try_update(SeqCst, SeqCst, |state| Some(contact_resync_finished(state)))
                .expect("the contact-resync completion transition always has a next state");
            if previous & CONTACT_RESYNC_REQUESTED == 0 {
                break;
            }
        }
    });
}

/// Set while a no-copy star's resync is pending, so a burst of stars costs one sync.
static STICKER_RESYNC_PENDING: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

async fn set_pinned(ctx: &Ctx, client: &Arc<Client>, chat_id: String, pinned: bool) {
    let Ok(jid) = chat_id.parse::<Jid>() else { return };
    let actions = client.chat_actions();
    let result = if pinned { actions.pin_chat(&jid).await } else { actions.unpin_chat(&jid).await };
    match result {
        Ok(()) => {
            let db = ctx.db();
            db.setting_is_newest(&chat_id, "pin", store::unix_now());
            db.set_pinned(&chat_id, if pinned { store::unix_now() } else { 0 });
        }
        Err(e) => warn!("pin {chat_id} failed: {e}"),
    }
    // The stored state goes back either way (a failure puts the old one back).
    if let Some(chat) = ctx.db().chat(&chat_id) {
        ctx.send(Out::Chat { chat });
    }
}

/// Sends your reaction; the stored reactions go back to the UI either way
/// (so a failed send puts the old state back).
async fn react(ctx: &Ctx, client: &Arc<Client>, chat_id: String, message_id: String, emoji: String) {
    if channels::is_channel(&chat_id) {
        channels::react(ctx, client, chat_id, message_id, emoji);
        return;
    }
    let target = ctx.db().message(&chat_id, &message_id);
    let (Some(target), Ok(jid)) = (target, chat_id.parse::<Jid>()) else {
        send_reactions(ctx, chat_id, message_id);
        return;
    };
    let participant = if !chat_id.ends_with("@g.us") {
        None
    } else if target.from_me {
        let own = client.persistence_manager().get_device_snapshot();
        own.pn.as_ref().or(own.lid.as_ref()).map(|j| j.to_non_ad_string())
    } else {
        Some(target.sender.clone())
    };
    let key = {
        let mut key = wa::MessageKey::default();
        key.remote_jid = Some(chat_id.clone());
        key.from_me = Some(target.from_me);
        key.id = Some(message_id.clone());
        key.participant = participant;
        key
    };
    match client.send_reaction_raw(jid, key, &emoji).await {
        Ok(_) => ctx.db().set_reaction(&chat_id, &message_id, "me", &emoji, store::unix_now() * 1000),
        Err(e) => warn!("reaction in {chat_id} failed: {e}"),
    }
    send_reactions(ctx, chat_id, message_id);
}

fn send_reactions(ctx: &Ctx, chat_id: String, message_id: String) {
    let (reactions, my_reaction) = ctx.db().reactions(&chat_id, &message_id);
    ctx.send(Out::Reactions { chat_id, message_id, reactions, my_reaction });
}

/// Logged out: the local copy of chats, names and pictures goes too.
/// Settings › Storage: the room the saved attachments take, and what the stores themselves take.
fn storage_usage(ctx: &Ctx) {
    let (kinds, chats) = ctx.db().storage();
    let size = |name: &str| std::fs::metadata(ctx.data_dir.join(name)).map(|m| m.len()).unwrap_or(0);
    ctx.send(Out::Storage {
        database: size("wafluent.db") + size("wafluent.db-wal"),
        session: size("whatsapp.db") + size("whatsapp.db-wal"),
        avatars: dir_size(&ctx.data_dir.join("avatars")),
        kinds: kinds
            .into_iter()
            .map(|(kind, bytes, count)| protocol::StorageKind { kind, bytes, count })
            .collect(),
        chats: chats
            .into_iter()
            .map(|(chat_id, bytes, count)| protocol::StorageChat { chat_id, bytes, count })
            .collect(),
    });
}

fn dir_size(dir: &std::path::Path) -> u64 {
    let Ok(entries) = std::fs::read_dir(dir) else { return 0 };
    let mut total = 0;
    for entry in entries.flatten() {
        let Ok(meta) = entry.metadata() else { continue };
        total += if meta.is_dir() { dir_size(&entry.path()) } else { meta.len() };
    }
    total
}

/// Settings › Storage: delete the saved copies of a chat's attachments. They stay on your phone,
/// and the messages themselves stay: their thumbnails come back in their place.
fn delete_media(ctx: &Ctx, chat_id: &str, message_id: Option<&str>) {
    let (message_ids, freed) = ctx.db().clear_media(chat_id, message_id);
    info!("storage: deleted {} saved attachment(s), {freed} bytes freed", message_ids.len());
    ctx.send(Out::MediaDeleted { chat_id: chat_id.to_string(), message_ids, freed });
}

/// Settings › Download attachments: saves the file of a message that just arrived, when its kind is
/// set to be saved without asking. Only live messages reach here: history from the phone waits for
/// its chat however the settings read, so a new link never sets a year of pictures downloading.
fn auto_download(ctx: &Ctx, chat_id: &str, message_id: &str) {
    // Statuses and channels are read on their own screens, which ask for what they show.
    if chat_id == "status@broadcast" || channels::is_channel(chat_id) {
        return;
    }
    let Some((media, path)) = ctx.db().media(chat_id, message_id) else { return };
    if !path.is_empty() || !ctx.downloads().automatic(media.media_type, media.file_length) {
        return;
    }
    let _ = ctx.media.send(media::Request { chat_id: chat_id.into(), message_id: message_id.into(), force: false });
}

fn forget_everything(ctx: &Ctx) {
    retire_history(ctx, "the WhatsApp session was logged out");
    // Unlike a connection-scoped retirement, a full account reset also forgets completed media
    // windows. New work is already being torn down with the logged-out session.
    ctx.backfill.lock().unwrap_or_else(|p| p.into_inner()).clear();
    ctx.db().clear();
    ctx.db().remove_flag(FIRST_SYNC_FLAG);
    ctx.db().forget_setting_times();
    *ctx.sync() = FirstSync::default();
    avatars::clear_cache(ctx);
    media::clear_cache(ctx);
    ctx.send(Out::Chats { chats: Vec::new() });
    ctx.send(Out::Avatar { chat_id: avatars::SELF_ID.into(), path: None });
    ctx.status("loggedOut", None, None);
    ctx.quit.notify_one();
}

async fn on_event(ctx: &Ctx, client: &Arc<Client>, event: Arc<Event>, event_generation: u64) {
    match &*event {
        Event::Connected(_) => {
            if event_generation != client.connection_generation() {
                return;   // a delayed Connected must not relabel a newer connection
            }
            let (ab_count, timeout) = client.history_sync_on_demand_config().await;
            let _commit = ctx.connection_events.lock().await;
            if event_generation != client.connection_generation() {
                return;   // re-check after the await: an older Connected writes nothing
            }
            retire_connection_history(ctx, event_generation, false, "a newer connection replaced it");
            let policy = HistoryPolicy::from_ab(ab_count, timeout);
            *ctx.history_policy.lock().unwrap_or_else(|p| p.into_inner()) = policy;
            ctx.send(Out::HistoryConfig { count: policy.count, timeout_ms: policy.timeout_ms() });
            let own = client.persistence_manager().get_device_snapshot();
            ctx.db().set_me([&own.pn, &own.lid].into_iter().flatten().map(|j| j.to_non_ad_string()).collect());
            // A new link (each has its own device number): the one-time jobs below were marked done
            // for the last one, and logging out doesn't clear the marks. Above all the full resync
            // of the chat settings, without which pinned, archived and muted chats don't arrive.
            if let Some(device) = &own.pn {
                let link = format!("linked:{device}");
                let new_link = !ctx.db().flag(&link);
                if new_link {
                    ctx.db().reset_flags(FIRST_SYNC_FLAG);
                    let _ = ctx.db().set_flag(&link);
                    info!("a new link: its one-time syncs run again");
                }
            }
            let first = {
                let mut sync = ctx.sync();
                sync.connected = true;
                sync.active
            };
            // Just linked: the app stays on its loading screen until the recent chats are in.
            if first {
                ctx.status("syncing", Some("text.loadingYourChatsEllipsis"), None);
            } else {
                ctx.status("connected", None, None);
            }
            ctx.send(Out::Me { name: own.push_name.clone(), phone: own.pn.as_ref().map(|j| j.user.to_string()).unwrap_or_default() });
            ctx.chats_dirty.notify_one();
            resync_chat_settings_once(ctx, client);
            call_log::resync_once(ctx, client);
            call_log::request_history_once(ctx, client);
            favorites::resync_once(ctx, client);
            channels::load(ctx, client);   // the rail's count of channels with new posts
            for group in ctx.db().nameless_groups() {
                name_group(ctx, client, group);
            }
            ctx.calls_dirty.notify_one();   // the call list's pictures are asked for now that there's a connection
            resync_stickers_once(ctx, client);
            refresh_blocklist(ctx, client);
            avatars::queue_stale(ctx);
        }
        Event::PairSuccess(_) => {
            let _ = ctx.db().set_flag(FIRST_SYNC_FLAG);
            *ctx.sync() = FirstSync { active: true, started: Some(std::time::Instant::now()), ..Default::default() };
            ctx.status("syncing", Some("text.linkedLoadingYourChats"), None);
        }
        Event::Disconnected(_) => {
            let _commit = ctx.connection_events.lock().await;
            retire_connection_history(ctx, event_generation, true, "the connection was lost");
            if event_generation == client.connection_generation() {
                let mut sync = ctx.sync();
                sync.connected = false;
                sync.banner = false;
                drop(sync);
                ctx.status("connecting", None, None);
            }
        }
        Event::IncomingCall(call) => calls::signal(ctx, client, call).await,
        Event::MissedCall(missed) => calls::missed(ctx, client, &missed.from, &missed.call_id, missed.timestamp.as_secs()).await,
        Event::CallEndedElsewhere(ended) => calls::elsewhere(ctx, &ended.call_id),
        Event::LoggedOut(_) => forget_everything(ctx),
        // Something about your channels changed on another device (followed, left, muted): the lists are read again.
        Event::MexNotification(note) if note.op_name.contains("Newsletter") => {
            info!("channels: the phone says {}", note.op_name);
            channels::load(ctx, client);
        }
        Event::NewsletterLiveUpdate(update) => {
            let changes: Vec<(u64, Vec<(String, u64)>)> =
                update.messages.iter().map(|m| (m.server_id, m.reactions.iter().map(|r| (r.code.clone(), r.count)).collect())).collect();
            channels::counts(ctx, &update.newsletter_jid.to_string(), &changes);
        }
        Event::ChatPresence(update) => {
            use whatsapp_rust::wacore::types::presence::ChatActivity;
            // Your own typing (in "Message yourself", or echoed from your other devices) isn't shown.
            if update.source.is_from_me
                || ctx.db().is_me(&update.source.sender.to_non_ad_string())
                || ctx.db().is_me(&update.source.chat.to_non_ad_string())
            {
                return;
            }
            let (chat_id, who, sender, avatar) = {
                let db = ctx.db();
                let chat_id = db.canonical(&update.source.chat.to_non_ad_string());
                let who = if update.source.is_group { db.person_name(&update.source.sender.to_non_ad_string(), "") } else { String::new() };
                let sender = if update.source.is_group { db.canonical(&update.source.sender.to_non_ad_string()) } else { String::new() };
                let avatar = db.avatar(&sender).map(|(_, path, _)| path).filter(|p| !p.is_empty());
                (chat_id, who, sender, avatar)
            };
            let state = match update.state {
                ChatActivity::RecordingAudio => "recording",
                ChatActivity::Typing => "typing",
                _ => "paused",
            };
            // Their circle is asked for like the one beside a group's bubble: whoever the
            // conversation has seen before already has one, and the worker skips the rest.
            avatars::queue_senders(&ctx, &chat_id, [sender.clone()]);
            ctx.send(Out::Typing { chat_id, who, sender, avatar, state });
        }
        Event::Presence(update) => {
            let chat_id = ctx.db().canonical(&update.from.to_non_ad_string());
            ctx.send(Out::Presence { chat_id, online: update.status == whatsapp_rust::wacore::types::presence::PresenceStatus::Available, last_seen: update.last_seen.map(|t| t.as_secs()) });
        }
        Event::PictureUpdate(update) => {
            let jid = update.jid.to_non_ad();
            let own = client.persistence_manager().get_device_snapshot();
            let is_self = [&own.pn, &own.lid].into_iter().flatten().any(|me| me.user == jid.user && me.server == jid.server);
            let chat_id = if is_self { avatars::SELF_ID.to_string() } else { ctx.db().canonical(&jid.to_string()) };
            let _ = ctx.avatars.send(avatars::Request { chat_id, force: true });
        }
        Event::HistorySync(lazy) => {
            let lazy = (**lazy).clone();
            let db = Arc::clone(&ctx.db);
            let progress = lazy.progress();
            let on_demand = lazy.sync_type() == wa::history_sync::HistorySyncType::ON_DEMAND as i32;
            let session = lazy.peer_data_request_session_id().map(str::to_string);
            if on_demand {
                info!("on-demand history answer, session {session:?}");
            }
            let kind = lazy.sync_type();
            let result = tokio::task::spawn_blocking(move || ingest_history(&lazy, &db)).await;
            let _commit = ctx.connection_events.lock().await;
            if event_generation != client.connection_generation() {
                // The bytes are already decoded into the store, but a stale connection gets no
                // owned page, media update, progress, banner, or status side effect.
                return;
            }
            let mut decode_error = None;
            match result {
                Ok(Ok(Ingested {
                    response,
                    upgraded,
                    calls,
                    stickers_changed,
                })) => {
                    info!(
                        "history chunk: {} conversations, {} messages gained media details, {} calls listed ({} new) (progress {progress:?}, on-demand {on_demand}, kind {})",
                        response.conversations.len(),
                        upgraded.len(),
                        calls.0,
                        calls.1,
                        kind
                    );
                    for (chat_id, message_id) in &upgraded {
                        send_message_update(ctx, chat_id, message_id);
                    }
                    if stickers_changed {
                        ctx.send(Out::StickersChanged);
                    }
                    if on_demand {
                        answer_history_requests(ctx, Some(client), &response, session.as_deref());
                    } else {
                        avatars::queue_stale(ctx);   // new chats from the sync
                        ctx.calls_dirty.notify_one();   // and its calls
                    }
                }
                Ok(Err(e)) => {
                    error!("history sync decode failed: {e}");
                    let reason = format!("history decode failed: {e}");
                    fail_history_session(ctx, Some(client), session.as_deref(), reason.clone());
                    decode_error = Some(reason);
                }
                Err(e) => {
                    error!("history sync task failed: {e}");
                    let reason = format!("history decode task failed: {e}");
                    fail_history_session(ctx, Some(client), session.as_deref(), reason.clone());
                    decode_error = Some(reason);
                }
            }
            if !on_demand {
                if let Some(reason) = decode_error {
                    history_chunk_failed(ctx, kind, &reason);
                } else {
                    history_progress(ctx, kind, progress);
                }
            }
            ctx.chats_dirty.notify_one();
        }
        // Chat settings from the phone (app-state sync): pins, archive, mute.
        Event::PinUpdate(update) => {
            let pinned = update.action.pinned.unwrap_or(false);
            let at = update.timestamp.as_secs();
            let taken = chat_setting_at(ctx, client, &update.jid, "pin", at, |db, id| db.set_pinned(id, if pinned { at } else { 0 })).await;
            info!("a chat's pin from the phone: pinned {pinned}, dated {at}, {}", if taken { "taken" } else { "older than what's known: left" });
        }
        Event::ArchiveUpdate(update) => {
            let archived = update.action.archived.unwrap_or(false);
            chat_setting_at(ctx, client, &update.jid, "archive", update.timestamp.as_secs(), |db, id| db.set_archived(id, archived)).await;
        }
        Event::MuteUpdate(update) => {
            let end = match (update.action.muted.unwrap_or(false), update.action.mute_end_timestamp) {
                (false, _) => 0,
                (true, Some(t)) if t > 0 => t / if t > 100_000_000_000 { 1000 } else { 1 },
                (true, _) => -1,
            };
            chat_setting_at(ctx, client, &update.jid, "mute", update.timestamp.as_secs(), |db, id| db.set_mute_end(id, end)).await;
        }
        Event::StarUpdate(update) => {
            let id = chat_for(ctx, client, &update.chat_jid).await;
            let starred = update.action.starred.unwrap_or(false);
            if ctx.db().set_starred(&id, &update.message_id, starred) {
                send_message_update(ctx, &id, &update.message_id);
            }
        }
        // Favourite stickers, favourite chats and the call log: 0.9.0 dispatches these app-state
        // collections itself (the library patch handed them over before). All three are Set-only
        // upstream — WA Web writes every change as a Set — so no Remove handling is needed.
        Event::FavoriteStickerUpdate(update) => favorite_sticker(ctx, client, update),
        Event::RemoveRecentStickerUpdate(update) => {
            if ctx
                .db()
                .remove_recent_sticker(&update.filehash, update.action.last_sticker_sent_ts)
            {
                ctx.send(Out::StickersChanged);
            }
        }
        Event::FavoritesUpdate(update) => {
            let ids: Vec<String> = update.action.favorites.iter().filter_map(|f| f.id.clone()).collect();
            favorites::mutation(ctx, ids);
        }
        Event::CallLogSync(update) => call_log::synced(ctx, &update.record),
        // The same records out of a history chunk, on the native path (upserted by call id, so
        // the legacy HistorySync delivery of the same chunk cannot double-list them).
        Event::CallLogHistory(update) => call_log::synced(ctx, &update.record),
        Event::DeleteMessageForMeUpdate(update) => {
            let id = chat_for(ctx, client, &update.chat_jid).await;
            if ctx.db().delete_message(&id, &update.message_id) {
                ctx.send(Out::MessageRemoved { chat_id: id.clone(), message_id: update.message_id.clone() });
                send_chat(ctx, &id);
            }
        }
        Event::DeleteChatUpdate(update) => {
            let id = chat_for(ctx, client, &update.jid).await;
            ctx.db().delete_chat(&id);
            ctx.send(Out::ChatRemoved { chat_id: id });
        }
        Event::ClearChatUpdate(update) => {
            let id = chat_for(ctx, client, &update.jid).await;
            ctx.db().clear_messages(&id);
            ctx.send(Out::Messages { chat_id: id.clone(), messages: Vec::new() });
            send_chat(ctx, &id);
        }
        Event::MarkChatAsReadUpdate(update) => {
            let id = chat_for(ctx, client, &update.jid).await;
            if update.action.read.unwrap_or(true) { ctx.db().mark_read(&id) } else { mark_unread(ctx, &id) }
            send_chat(ctx, &id);
        }
        Event::GroupUpdate(update) => {
            use whatsapp_rust::wacore::stanza::groups::GroupNotificationAction;
            if let GroupNotificationAction::Subject { subject, .. } = &*update.action
                && !subject.is_empty()
            {
                let chat_id = ctx.db().canonical(&update.group_jid.to_non_ad_string());
                ctx.db().set_chat_name(&chat_id, subject);
                send_chat(ctx, &chat_id);
            }
            if let GroupNotificationAction::Ephemeral { expiration, .. } = *update.action {
                let chat_id = ctx.db().canonical(&update.group_jid.to_non_ad_string());
                let who = match &update.participant {
                    Some(p) if ctx.db().is_me(&p.to_non_ad_string()) => "You".to_string(),
                    Some(p) => ctx.db().person_label(&p.to_non_ad_string(), update.notify.as_deref().unwrap_or("")),
                    None => extract::SOMEONE.to_string(),
                };
                ephemeral_changed(ctx, &chat_id, expiration, &who, update.timestamp.as_secs());
            }
        }
        Event::Receipt(receipt) => {
            use whatsapp_rust::wacore::types::presence::ReceiptType;
            let status = match receipt.r#type {
                ReceiptType::Delivered => 2,
                ReceiptType::Read | ReceiptType::Played => 3,
                _ => return,
            };
            let chat_id = ctx.db().canonical(&receipt.source.chat.to_non_ad_string());
            let mut recorded = false;
            let (changed, chat) = {
                let db = ctx.db();
                // Per person, for Message info (in 1:1 chats the sender is the chat).
                // Groups: the person who read it (the receipt's participant); 1:1: the chat.
                // A status update: the person who looked at it.
                let several = chat_id.ends_with("@g.us") || chat_id == status::CHAT;
                let who = if several { db.canonical(&receipt.source.sender.to_non_ad_string()) } else { chat_id.clone() };
                if who == chat_id && several {
                    // No participant: nothing to say who.
                } else {
                for id in &receipt.message_ids {
                    db.set_receipt(&chat_id, id, &who, status, receipt.timestamp.as_secs());
                }
                recorded = true;
                }
                let ids: Vec<String> = receipt.message_ids.iter().map(|id| id.to_string()).collect();
                let changed = db.upgrade_status(&chat_id, &ids, status);
                let chat = if changed.is_empty() { None } else { db.chat(&chat_id) };
                (changed, chat)
            };
            if recorded && chat_id == status::CHAT {
                ctx.statuses_dirty.notify_one();   // one more view
            }
            if recorded {
                ctx.send(Out::ReceiptsChanged { chat_id: chat_id.clone(), message_ids: receipt.message_ids.iter().map(|id| id.to_string()).collect() });
            }
            if !changed.is_empty() {
                ctx.send(Out::Receipt { chat_id, message_ids: changed, status });
                if let Some(chat) = chat {
                    ctx.send(Out::Chat { chat });
                }
            }
        }
        Event::ContactSyncRequested(request) => {
            if event_generation != client.connection_generation() {
                return;   // a delayed request must not restart sync on a newer connection
            }
            info!(
                "contact sync requested: after={:?} at={}",
                request.after.map(|t| t.as_secs()),
                request.timestamp.as_secs(),
            );
            spawn_contact_resync(client);
        }
        Event::ContactUpdate(update) => {
            let primary = contact_jid(&update.jid.to_non_ad_string());
            let pn = update.action.pn_jid.as_deref().and_then(contact_jid);
            let lid = update.action.lid_jid.as_deref().and_then(contact_jid);
            // None means the mutation carried no name field. Some("") is an explicit clear and
            // must remain distinguishable from it.
            let name = contact_update_name(&update.action);
            let source = contact_update_source(update.action_timestamp, update.from_full_sync);
            let ts = contact_action_ts(update.action_timestamp, update.from_full_sync);
            // The phone's contact sync is the only place address-book names come from, and a
            // contact saved there sometimes shows up as its number alone. Written out in full so
            // the next replay says whether it arrived name-less, under another address, or not
            // at all.
            info!(
                "contact update: jid={} name={:?} full={:?} first={:?} pn={:?} lid={:?} save={:?} source={:?} action_ts={} full_sync={}",
                update.jid.to_non_ad_string(), name, update.action.full_name, update.action.first_name,
                update.action.pn_jid, update.action.lid_jid, update.action.save_on_primary_addressbook,
                source, ts, update.from_full_sync,
            );
            if primary.is_none() {
                warn!("contact update had no valid LID/PN primary address");
            }
            let db = ctx.db();
            if let (Some(primary), Some(pn)) = (&primary, &pn) {
                link_contact_pair(&db, primary, pn);
            }
            if let (Some(primary), Some(lid)) = (&primary, &lid) {
                link_contact_pair(&db, primary, lid);
            }
            if let (Some(pn), Some(lid)) = (&pn, &lid) {
                link_contact_pair(&db, pn, lid);
            }
            if let Some(name) = name {
                for address in [&primary, &pn, &lid].into_iter().flatten() {
                    db.set_full_name(address, name, source, ts);
                }
            }
            drop(db);
            ctx.chats_dirty.notify_one();
        }
        Event::ContactRemoved(update) => {
            let jid = normalize_jid(&update.jid.to_non_ad_string());
            // An untimed full replay stays at zero and cannot erase a newer timed name. Only an
            // incremental removal with no wire time uses receipt time, at the event boundary.
            let ts = contact_action_ts(update.action_timestamp, update.from_full_sync);
            info!(
                "contact removed: jid={} at={:?} fallback={} full_sync={}",
                jid,
                update.action_timestamp.map(|t| t.as_secs()),
                update.timestamp.as_secs(),
                update.from_full_sync,
            );
            let removed = ctx.db().remove_full_name(&jid, ts);
            info!("contact removal tombstoned {removed} alternate name rows");
            // Removal clears only the address-book name. Pushname remains as the person's own
            // fallback, and the same chat snapshot path updates Name/Saved/PushName in the UI.
            ctx.chats_dirty.notify_one();
        }
        Event::UndecryptableMessage(update) => {
            // A view-once message reaches a companion as a fanout with nothing inside: the phone
            // keeps the content and only a pointer crosses. WhatsApp's own desktop client still
            // shows a bubble for it, and so does this one. Every such stanza is named in the log,
            // so whether a message arrived this way is a fact and not a guess.
            let info = &update.info;
            info!(
                "undecryptable message: chat={} id={} unavailable={} type={:?} fail={:?}",
                info.source.chat.to_non_ad_string(),
                info.id,
                update.is_unavailable,
                update.unavailable_type,
                update.decrypt_fail_mode,
            );
            if update.unavailable_type == whatsapp_rust::wacore::types::events::UnavailableType::ViewOnce {
                viewonce_placeholder(ctx, info);
            }
        }
        Event::ClientOutdated(_) => ctx.status("error", Some("text.clientVersionOutdated"), None),
        Event::TemporaryBan(ban) => ctx.status("error", Some("text.temporarilyBanned"), Some(format!("{ban:?}"))),
        Event::ConnectFailure(fail) => {
            let _commit = ctx.connection_events.lock().await;
            retire_connection_history(ctx, event_generation, true, "the connection attempt failed");
            if event_generation == client.connection_generation() {
                ctx.sync().banner = false;
                ctx.status("error", Some("text.connectionFailed"), Some(format!("{fail:?}")));
            }
        }
        Event::StreamReplaced(_) => {
            let _commit = ctx.connection_events.lock().await;
            retire_connection_history(ctx, event_generation, true, "the session was replaced by another connection");
            if event_generation == client.connection_generation() {
                ctx.sync().banner = false;
                ctx.status("error", Some("text.loggedInSomewhereElse"), None);
            }
        }
        _ => {}
    }
}

fn is_hidden_chat(jid: &str) -> bool {
    // Status updates and channels are not chats.
    jid.ends_with("@broadcast") || jid.ends_with("@newsletter")
}

fn on_message(ctx: &Ctx, message: &wa::Message, info: &MessageInfo) {
    let source = &info.source;
    let raw_chat = source.chat.to_non_ad_string();
    if channels::is_channel(&raw_chat) {
        channels::live(ctx, &raw_chat);
        return;
    }
    if raw_chat == status::CHAT {
        status::on_message(ctx, message, info);
        return;
    }
    if is_hidden_chat(&raw_chat) {
        return;
    }
    if let Some(seconds) = extract::ephemeral_setting(message) {
        let chat_id = ctx.db().canonical(&raw_chat);
        let who = if source.is_from_me { "You".to_string() } else { ctx.db().person_label(&source.sender.to_non_ad_string(), &info.push_name) };
        ephemeral_changed(ctx, &chat_id, seconds, &who, info.timestamp.as_secs());
        return;
    }
    if let Some(mut control) = extract::control(message) {
        fill_pin_envelope(&mut control, source.is_group, &source.sender.to_non_ad_string(), info.timestamp.as_millis());
        let chat_id = ctx.db().canonical(&raw_chat);
        let who = if source.is_from_me { "You".to_string() } else { ctx.db().person_label(&source.sender.to_non_ad_string(), &info.push_name) };
        let event_key = extract::PinKey::new(
            source.chat.to_non_ad_string(),
            source.is_from_me,
            info.id.to_string(),
            if source.is_group { source.sender.to_non_ad_string() } else { String::new() },
        );
        apply_control(ctx, &chat_id, control, &who, event_key);
        return;
    }
    if let Some((target, emoji)) = extract::reaction(message) {
        let reactor = if source.is_from_me { "me".to_string() } else { source.sender.to_non_ad_string() };
        let chat_id = ctx.db().canonical(&raw_chat);
        ctx.db().set_reaction(&chat_id, &target, &reactor, &emoji, info.timestamp.as_millis());
        send_reactions(ctx, chat_id, target);
        return;
    }
    let Some(content) = extract::content(message) else {
        // A message this client has no shape for — a sticker that carries sound, a kind WhatsApp
        // added — leaves no row, and the log is the only place to see it arrived at all.
        info!("message with no content [{raw_chat} from_me={}]: {}", source.is_from_me, extract::shape(message));
        return;
    };
    let quote = extract::quote(message);
    let forwarded = extract::forwarding_score(message);
    let expiration = extract::expiration(message);

    let (chat_id, stored, (media, sound, thumb, extra)) = {
        let db = ctx.db();
        // A 1:1 chat can show up under its LID live while history stored it by
        // phone number (or the other way round); link the two.
        if !source.is_group {
            let alt = if source.is_from_me { &source.recipient_alt } else { &source.sender_alt };
            if let Some(alt) = alt {
                let alt = alt.to_non_ad_string();
                if db.canonical(&raw_chat) == raw_chat && db.chat(&raw_chat).is_none() && db.chat(&alt).is_some() {
                    db.add_alias(&raw_chat, &alt);
                }
            }
        }
        let chat_id = db.canonical(&raw_chat);
        let sender = if source.is_from_me { String::new() } else { source.sender.to_non_ad_string() };
        if !source.is_from_me && !info.push_name.is_empty() {
            // Recon: a live message's push name is the only name a contact the phone's contact
            // sync leaves out can get, so one line says whether the stanza still carries it.
            info!("push name from a live message: {} is {:?}", sender, info.push_name);
            db.set_push_name(&sender, &info.push_name, PushNameSource::Live, info.timestamp.as_millis());
        }
        if db.ensure_chat(&chat_id, source.is_group) {
            let _ = ctx.avatars.send(avatars::Request { chat_id: chat_id.clone(), force: false });
        }
        let stored = StoredMessage {
            id: info.id.to_string(),
            from_me: source.is_from_me,
            sender,
            push_name: info.push_name.to_string(),
            ts: info.timestamp.as_secs(),
            kind: content.kind.to_string(),
            text: content.text,
            file_name: content.file_name,
            status: if source.is_from_me { 1 } else { 0 },
        };
        (chat_id, stored, (content.media, content.audio, content.thumb, content.extra))
    };

    let (dto, chat, recent) = {
        let db = ctx.db();
        if !db.insert_message(&chat_id, &stored) {
            return; // duplicate delivery
        }
        if let Some(media) = &media {
            db.insert_media(&chat_id, &stored.id, media);
        }
        if let Some(sound) = &sound {
            db.insert_media(&chat_id, &store::sound_key(&stored.id), sound);
        }
        if let Some(media) = &media {
            heal_favorites_from_copy(ctx, &db, media, sound.as_ref());
        }
        db.insert_extra(&chat_id, &stored.id, &thumb, extra.as_ref());
        if extra.as_ref().is_some_and(|e| e.get("call").is_some()) {
            ctx.calls_dirty.notify_one();   // a call the phone just logged in this chat
        }
        if stored.kind == "poll" {
            if let Some(secret) = extract::message_secret(message) {
                db.set_poll(&chat_id, &stored.id, &secret, &source.sender.to_non_ad_string());
            }
        }
        if let Some(quote) = &quote {
            db.insert_quote(&chat_id, &stored.id, quote);
        }
        db.set_forwarded(&chat_id, &stored.id, forwarded);
        // A timer on the message (its sender's setting), else the chat's.
        let timer = if expiration > 0 { expiration } else { db.ephemeral(&chat_id) };
        db.set_expiry(&chat_id, &stored.id, stored.ts, timer);
        if !stored.from_me {
            db.increment_unread(&chat_id);
        }
        let recent = stored.from_me
            && stored.kind == "sticker"
            && db.record_recent_sticker(&chat_id, &stored.id, info.timestamp.as_millis());
        let chat = db.chat(&chat_id);
        (db.to_dto(&chat_id, stored), chat, recent)
    };

    let sender = dto.sender.clone();
    ctx.send(Out::Message {
        chat_id: chat_id.clone(),
        message: dto,
    });
    if recent {
        ctx.send(Out::StickersChanged);
    }
    if let Some(chat) = chat {
        ctx.send(Out::Chat { chat });
    }
    // Groups: the bubble says whose it is, with their picture; ask for it if we don't have it.
    avatars::queue_senders(ctx, &chat_id, [sender]);
}

/// A view-once message whose content only the phone holds: the chat gets the bubble that says
/// what it is, the way WhatsApp's own desktop client answers. Which kind of message it was stays
/// on the phone, so the bubble names no type — the app's word for "Message" is the honest one.
fn viewonce_placeholder(ctx: &Ctx, info: &MessageInfo) {
    let source = &info.source;
    let raw_chat = source.chat.to_non_ad_string();
    let (chat_id, stored) = {
        let db = ctx.db();
        if !source.is_group {
            let alt = if source.is_from_me { &source.recipient_alt } else { &source.sender_alt };
            if let Some(alt) = alt {
                let alt = alt.to_non_ad_string();
                if db.canonical(&raw_chat) == raw_chat && db.chat(&raw_chat).is_none() && db.chat(&alt).is_some() {
                    db.add_alias(&raw_chat, &alt);
                }
            }
        }
        let chat_id = db.canonical(&raw_chat);
        let sender = if source.is_from_me { String::new() } else { source.sender.to_non_ad_string() };
        if !source.is_from_me && !info.push_name.is_empty() {
            db.set_push_name(&sender, &info.push_name, PushNameSource::Live, info.timestamp.as_millis());
        }
        if db.ensure_chat(&chat_id, source.is_group) {
            let _ = ctx.avatars.send(avatars::Request { chat_id: chat_id.clone(), force: false });
        }
        let stored = StoredMessage {
            id: info.id.to_string(),
            from_me: source.is_from_me,
            sender,
            push_name: info.push_name.to_string(),
            ts: info.timestamp.as_secs(),
            kind: "viewonce".to_string(),
            text: "message".to_string(),
            file_name: String::new(),
            status: if source.is_from_me { 1 } else { 0 },
        };
        (chat_id, stored)
    };
    let (dto, chat) = {
        let db = ctx.db();
        if !db.insert_message(&chat_id, &stored) {
            return;   // already here: the phone sent the real thing first
        }
        let timer = db.ephemeral(&chat_id);
        db.set_expiry(&chat_id, &stored.id, stored.ts, timer);
        if !stored.from_me {
            db.increment_unread(&chat_id);
        }
        (db.to_dto(&chat_id, stored), db.chat(&chat_id))
    };
    let sender = dto.sender.clone();
    ctx.send(Out::Message { chat_id: chat_id.clone(), message: dto });
    if let Some(chat) = chat {
        ctx.send(Out::Chat { chat });
    }
    avatars::queue_senders(ctx, &chat_id, [sender]);
}

/// A group shows whose each bubble is, with their picture: asks for the pictures of whoever
/// spoke in the messages just served (the worker skips the ones it already has).
fn queue_sender_pictures(ctx: &Ctx, chat_id: &str, messages: &[crate::protocol::MessageDto]) {
    avatars::queue_senders(ctx, chat_id, messages.iter().filter(|m| !m.from_me).map(|m| m.sender.clone()));
}

/// A request id is generated by the view before it sends a command. The fallback is only for
/// callers outside the Windows view (tests and diagnostics); it has the same 32-hex shape.
fn request_id_or_new(request_id: String) -> String {
    if !request_id.is_empty() {
        return request_id;
    }
    format!("{:08x}{:08x}{:08x}{:08x}", rand_u32(), rand_u32(), rand_u32(), rand_u32())
}

/// The address family a request was made under. An alias learned later must not make an old
/// response, or an old end-of-history mark, valid for a new view.
fn address_generation(db: &Store, chat_id: &str) -> String {
    let canonical = db.canonical(chat_id);
    let mut addresses = db.chat_jids(&canonical);
    addresses.push(canonical.clone());
    addresses.sort();
    addresses.dedup();
    format!("{canonical}|{}", addresses.join(","))
}

fn anchor_from_stored(chat_id: &str, message: &StoredMessage) -> HistoryAnchor {
    HistoryAnchor {
        remote_jid: chat_id.to_string(),
        from_me: message.from_me,
        id: message.id.clone(),
        participant: if chat_id.ends_with("@g.us") && !message.from_me { message.sender.clone() } else { String::new() },
        ts: message.ts,
    }
}

/// Build the complete anchor from the stored row the view named and compare every supplied key
/// field. Substituting caller metadata for a missing row or collapsing JID namespaces is forbidden.
fn command_anchor(
    db: &Store,
    chat_id: &str,
    id: &str,
    ts: i64,
    from_me: Option<bool>,
    participant: Option<&str>,
) -> Option<HistoryAnchor> {
    if id.is_empty() {
        return None;
    }
    let Some(message) = db.message(chat_id, id) else {
        return None;
    };
    if ts != message.ts || from_me.is_some_and(|value| value != message.from_me) {
        return None;
    }
    if chat_id.ends_with("@g.us") && !message.from_me && !id.starts_with("notice-") {
        let participant = participant.filter(|value| !value.is_empty())?;
        if db.canonical(participant) != db.canonical(&message.sender) {
            return None;
        }
    }
    Some(anchor_from_stored(chat_id, &message))
}

fn same_anchor(db: &Store, left: &HistoryAnchor, right: &HistoryAnchor) -> bool {
    left.id == right.id
        && left.from_me == right.from_me
        && left.ts == right.ts
        && db.canonical(&left.remote_jid) == db.canonical(&right.remote_jid)
        && db.canonical(&left.participant) == db.canonical(&right.participant)
}

fn local_pending(
    ctx: &Ctx,
    chat_id: String,
    request_id: String,
    generation: u64,
    kind: HistoryKind,
    anchor: HistoryAnchor,
    count: u32,
) -> Pending {
    let address_generation = address_generation(&ctx.db(), &chat_id);
    Pending {
        request_id,
        session_id: None,
        chat_id: chat_id.clone(),
        address_generation,
        generation,
        connection_generation: 0,
        anchor,
        request_address: chat_id,
        count,
        timeout: Duration::from_secs(10),
        kind,
        insertion: kind.insertion(),
        view: match kind {
            HistoryKind::MediaBackfill => "media",
            HistoryKind::GroupBundle => "group",
            _ => "conversation",
        },
        state: "pending",
        other_tried: false,
        dedup_key: None,
    }
}

fn emit_history_page(
    ctx: &Ctx,
    pending: &Pending,
    messages: Vec<crate::protocol::MessageDto>,
    complete: bool,
    target_found: bool,
    state: &'static str,
    reason: Option<String>,
) {
    ctx.send(Out::HistoryPage {
        chat_id: pending.chat_id.clone(),
        request_id: pending.request_id.clone(),
        generation: pending.generation,
        kind: pending.kind.as_str(),
        insertion: pending.insertion.as_str(),
        view: pending.view,
        messages,
        complete,
        target_found,
        state,
        reason,
    });
}

fn failed_history_page(
    ctx: &Ctx,
    chat_id: String,
    request_id: String,
    generation: u64,
    kind: HistoryKind,
    reason: String,
) {
    let pending = local_pending(
        ctx,
        chat_id.clone(),
        request_id,
        generation,
        kind,
        HistoryAnchor::empty(&chat_id),
        0,
    );
    finish_local(ctx, pending, Vec::new(), false, false, "failed", Some(reason));
}

fn register_pending(ctx: &Ctx, pending: Pending) -> bool {
    let mut registry = ctx.history();
    if registry.pending.contains_key(&pending.request_id) {
        // The same id names the same logical request. Attach idempotently and let the original
        // owner produce the only outcome; emitting failure here would complete the UI's owner.
        warn!("history request {} was already active; the duplicate attached to its owner", pending.request_id);
        return false;
    }
    let duplicate_session = pending.session_id.is_some()
        && registry.pending.values().any(|current| current.session_id == pending.session_id);
    if registry.finished.contains(&pending.request_id) || duplicate_session {
        let pending = pending.clone();
        drop(registry);
        warn!("history request {} was finished or reused an active phone session; the duplicate was rejected", pending.request_id);
        emit_history_page(
            ctx,
            &pending,
            Vec::new(),
            false,
            false,
            "failed",
            Some("the history request id is finished or its phone session is owned by another request; retry with a fresh id".into()),
        );
        return false;
    }
    registry.pending.insert(pending.request_id.clone(), pending);
    true
}

/// Atomically take the one owner allowed to produce a terminal outcome. The connection check is
/// inside the same critical section as removal: a generation bump before the check retires the
/// owner, while a bump after it loses to an already-claimed response. The tombstone is written in
/// that same section, so a duplicate command cannot slip between removal and emission.
fn take_pending(
    ctx: &Ctx,
    client: Option<&Client>,
    request_id: &str,
    expected_session: Option<&str>,
) -> Option<Pending> {
    let mut registry = ctx.history();
    let matches = registry.pending.get(request_id).is_some_and(|pending| match expected_session {
        Some(session) => pending.session_id.as_deref() == Some(session),
        None => pending.session_id.is_none(),
    });
    if !matches {
        return None;
    }
    let pending = registry.pending.remove(request_id)?;
    let stale = pending.connection_generation != 0
        && client.is_none_or(|client| client.connection_generation() != pending.connection_generation);
    registry.finish(request_id.to_string());
    drop(registry);
    if stale {
        finish_taken(
            ctx,
            &pending,
            Vec::new(),
            false,
            false,
            "retired",
            Some("the connection generation changed before the outcome claimed the request".into()),
        );
        return None;
    }
    Some(pending)
}

fn release_backfill(ctx: &Ctx, key: &(String, String), request_id: &str) {
    let mut backfill = ctx.backfill.lock().unwrap_or_else(|p| p.into_inner());
    if backfill.get(key).is_some_and(|owner| owner == request_id) {
        backfill.remove(key);
    }
}

/// Emit for an owner already taken by `take_pending`. No ownership check belongs here: the caller
/// may perform the outcome's side effects after winning the take and before this emission.
fn finish_taken(
    ctx: &Ctx,
    pending: &Pending,
    messages: Vec<crate::protocol::MessageDto>,
    complete: bool,
    target_found: bool,
    state: &'static str,
    reason: Option<String>,
) {
    if let Some(key) = &pending.dedup_key
        && state != "succeeded"
    {
        release_backfill(ctx, key, &pending.request_id);
    }
    emit_history_page(ctx, pending, messages, complete, target_found, state, reason);
}

/// Remove and finish exactly one owned request. A timer or a late response carrying an older
/// session cannot finish the alternate-address retry that replaced it.
fn finish_pending(
    ctx: &Ctx,
    client: Option<&Client>,
    request_id: &str,
    expected_session: Option<&str>,
    messages: Vec<crate::protocol::MessageDto>,
    complete: bool,
    target_found: bool,
    state: &'static str,
    reason: Option<String>,
) -> bool {
    let Some(pending) = take_pending(ctx, client, request_id, expected_session) else { return false };
    finish_taken(ctx, &pending, messages, complete, target_found, state, reason);
    true
}

fn finish_local(
    ctx: &Ctx,
    pending: Pending,
    messages: Vec<crate::protocol::MessageDto>,
    complete: bool,
    target_found: bool,
    state: &'static str,
    reason: Option<String>,
) -> bool {
    if !register_pending(ctx, pending.clone()) {
        return false;
    }
    finish_pending(ctx, None, &pending.request_id, None, messages, complete, target_found, state, reason)
}

fn spawn_history_watchdog(ctx: &Ctx, client: Option<&Arc<Client>>, pending: &Pending) {
    let Some(session_id) = pending.session_id.clone() else { return };
    let (ctx, client, request_id, timeout) = (ctx.clone(), client.cloned(), pending.request_id.clone(), pending.timeout);
    tokio::spawn(async move {
        tokio::time::sleep(timeout).await;
        if finish_pending(
            &ctx,
            client.as_deref(),
            &request_id,
            Some(&session_id),
            Vec::new(),
            false,
            false,
            "timedOut",
            Some(format!("the phone did not answer within {} ms", timeout.as_millis())),
        ) {
            warn!("history request {request_id} timed out after {} ms", timeout.as_millis());
        }
    });
}

fn pending_is_current(ctx: &Ctx, client: &Client, pending: &Pending) -> bool {
    let registry = ctx.history();
    registry.pending.get(&pending.request_id).is_some_and(|current| {
        current.session_id == pending.session_id
            && (current.connection_generation == 0 || client.connection_generation() == current.connection_generation)
    })
}

/// Send an already-registered request. Registration happens before this function's first await,
/// so even an answer that arrives while the send is in flight has an owner. The send future is
/// bounded and detached from the command loop; timeout drops it instead of leaving a send stuck.
async fn send_owned_history(ctx: &Ctx, client: &Arc<Client>, pending: Pending) {
    let Some(session_id) = pending.session_id.clone() else {
        finish_pending(ctx, Some(client.as_ref()), &pending.request_id, None, Vec::new(), false, false, "failed", Some("no phone session was assigned".into()));
        return;
    };
    if !pending_is_current(ctx, client, &pending) {
        finish_pending(
            ctx,
            Some(client.as_ref()),
            &pending.request_id,
            Some(&session_id),
            Vec::new(),
            false,
            false,
            "retired",
            Some("the owner or connection generation changed before the send started".into()),
        );
        return;
    }
    let Ok(jid) = pending.request_address.parse::<Jid>() else {
        finish_pending(ctx, Some(client.as_ref()), &pending.request_id, Some(&session_id), Vec::new(), false, false, "failed", Some("invalid chat address".into()));
        return;
    };
    let Ok(message_id) = whatsapp_rust::MessageId::new(session_id.as_str()) else {
        finish_pending(ctx, Some(client.as_ref()), &pending.request_id, Some(&session_id), Vec::new(), false, false, "failed", Some("invalid history session id".into()));
        return;
    };
    let result = tokio::time::timeout(
        pending.timeout,
        client.fetch_message_history_with_id_and_timeout(
            &jid,
            &pending.anchor.id,
            pending.anchor.from_me,
            pending.anchor.ts.saturating_mul(1000),
            pending.count.min(i32::MAX as u32) as i32,
            &message_id,
            pending.timeout,
        ),
    )
    .await;
    match result {
        Ok(Ok(())) => info!(
            "history request {} for {}: sent session {} at {} (count {}, kind {})",
            pending.request_id,
            pending.chat_id,
            session_id,
            pending.anchor.id,
            pending.count,
            pending.kind.as_str()
        ),
        Ok(Err(error)) => {
            warn!("history request {} for {} failed: {error}", pending.request_id, pending.chat_id);
            let state = if client.connection_generation() == pending.connection_generation { "failed" } else { "retired" };
            finish_pending(
                ctx,
                Some(client.as_ref()),
                &pending.request_id,
                Some(&session_id),
                Vec::new(),
                false,
                false,
                state,
                Some(error.to_string()),
            );
        }
        Err(_) => {
            finish_pending(
                ctx,
                Some(client.as_ref()),
                &pending.request_id,
                Some(&session_id),
                Vec::new(),
                false,
                false,
                "timedOut",
                Some(format!("the phone send did not finish within {} ms", pending.timeout.as_millis())),
            );
        }
    }
}

/// The first page is a local snapshot owned by the view that asked for it. It never uses the
/// unowned `messages` event, which remains for channel snapshots and explicit chat clearing.
fn load_initial_page(ctx: &Ctx, chat_id: String, limit: u32, request_id: String, generation: u64) {
    let request_id = request_id_or_new(request_id);
    let chat_id = ctx.db().canonical(&chat_id);
    let messages = ctx.db().messages(&chat_id, limit);
    let pending = local_pending(
        ctx,
        chat_id.clone(),
        request_id,
        generation,
        HistoryKind::InitialPage,
        HistoryAnchor::empty(&chat_id),
        limit,
    );
    queue_sender_pictures(ctx, &chat_id, &messages);
    let state = if messages.is_empty() { "empty" } else { "succeeded" };
    finish_local(ctx, pending, messages, false, false, state, None);
}

/// Reveal is intentionally a local, owned around-window in this slice. Web's around collection
/// uses a different getContext path; turning an empty reveal into an ODHS scroll-back would
/// request the wrong thing. Reading on both sides of the target also covers a hole inside the
/// visible time span, which prepending rows older than the current oldest row cannot fix.
#[allow(clippy::too_many_arguments)]
fn load_around(
    ctx: &Ctx,
    chat_id: String,
    before_ts: i64,
    before_id: String,
    before_from_me: Option<bool>,
    before_participant: Option<String>,
    until_ts: i64,
    target_id: String,
    target_from_me: Option<bool>,
    target_participant: Option<String>,
    request_id: String,
    generation: u64,
) {
    const RADIUS: u32 = 40;
    let request_id = request_id_or_new(request_id);
    let chat_id = ctx.db().canonical(&chat_id);
    let (before, target) = {
        let db = ctx.db();
        (
            command_anchor(&db, &chat_id, &before_id, before_ts, before_from_me, before_participant.as_deref()),
            command_anchor(&db, &chat_id, &target_id, until_ts, target_from_me, target_participant.as_deref()),
        )
    };
    let (Some(before), Some(target)) = (before, target) else {
        failed_history_page(
            ctx,
            chat_id,
            request_id,
            generation,
            HistoryKind::Around,
            "the reveal anchor or target is missing its full message key".into(),
        );
        return;
    };
    let (messages, target_found) = {
        let db = ctx.db();
        if let Some(stored) = db.message(&chat_id, &target.id) {
            let older = db.messages_before(&chat_id, target.ts, &target.id, RADIUS);
            let newer = db.messages_after(&chat_id, target.ts, &target.id, RADIUS);
            let mut messages = older;
            messages.push(db.to_dto(&chat_id, stored));
            messages.extend(newer);
            (messages, true)
        } else {
            (Vec::new(), false)
        }
    };
    let count = messages.len() as u32;
    let pending = local_pending(
        ctx,
        chat_id.clone(),
        request_id,
        generation,
        HistoryKind::Around,
        before,
        count,
    );
    queue_sender_pictures(ctx, &chat_id, &messages);
    let state = if target_found { "succeeded" } else { "empty" };
    finish_local(
        ctx,
        pending,
        messages,
        false,
        target_found,
        state,
        (!target_found).then(|| "the target is not in this PC's local history".into()),
    );
}

/// Serve older messages from the store, or ask the phone at the exact anchor supplied by the
/// view. The response is correlated by request id, current phone session, chat/address generation
/// and the full local anchor; same-chat presence alone is never enough.
#[allow(clippy::too_many_arguments)]
fn load_older(
    ctx: &Ctx,
    client: Option<&Arc<Client>>,
    chat_id: String,
    before_ts: i64,
    before_id: String,
    before_from_me: Option<bool>,
    before_participant: Option<String>,
    limit: u32,
    request_id: String,
    generation: u64,
) {
    let request_id = request_id_or_new(request_id);
    let chat_id = ctx.db().canonical(&chat_id);
    let anchor = command_anchor(
        &ctx.db(),
        &chat_id,
        &before_id,
        before_ts,
        before_from_me,
        before_participant.as_deref(),
    );
    let Some(anchor) = anchor else {
        failed_history_page(
            ctx,
            chat_id,
            request_id,
            generation,
            HistoryKind::ScrollBack,
            "the scroll anchor is missing its full message key".into(),
        );
        return;
    };
    if anchor.id.starts_with("notice-") {
        failed_history_page(
            ctx,
            chat_id,
            request_id,
            generation,
            HistoryKind::ScrollBack,
            "a local notice is not a phone history anchor; ask from the oldest real message".into(),
        );
        return;
    }

    let local = ctx.db().messages_before(&chat_id, anchor.ts, &anchor.id, limit);
    if !local.is_empty() {
        let pending = local_pending(
            ctx,
            chat_id.clone(),
            request_id,
            generation,
            HistoryKind::ScrollBack,
            anchor,
            limit,
        );
        queue_sender_pictures(ctx, &chat_id, &local);
        finish_local(ctx, pending, local, false, false, "succeeded", None);
        return;
    }

    let generation_fingerprint = address_generation(&ctx.db(), &chat_id);
    if ctx.db().flag(&start_flag(&chat_id, &generation_fingerprint, &anchor)) {
        let pending = local_pending(
            ctx,
            chat_id.clone(),
            request_id,
            generation,
            HistoryKind::ScrollBack,
            anchor,
            limit,
        );
        finish_local(ctx, pending, Vec::new(), true, false, "empty", None);
        return;
    }
    // A full sync already in flight may bring the page without another phone request. This is an
    // explicit retryable outcome, not an empty page that completes somebody else's request.
    if ctx.sync().last_chunk.is_some_and(|t| t.elapsed() < Duration::from_secs(20)) {
        failed_history_page(
            ctx,
            chat_id,
            request_id,
            generation,
            HistoryKind::ScrollBack,
            "a full history sync is already arriving; retry after it settles".into(),
        );
        return;
    }

    let Some(client) = client else {
        failed_history_page(ctx, chat_id, request_id, generation, HistoryKind::ScrollBack, "no connected client is available for the phone request".into());
        return;
    };
    let Ok(jid) = chat_id.parse::<Jid>() else {
        failed_history_page(ctx, chat_id, request_id, generation, HistoryKind::ScrollBack, "invalid chat address".into());
        return;
    };
    let policy = ctx.history_policy();
    let pending = Pending {
        session_id: Some(request_id.clone()),
        request_id,
        chat_id: chat_id.clone(),
        address_generation: generation_fingerprint,
        generation,
        connection_generation: client.connection_generation(),
        anchor,
        request_address: jid.to_non_ad_string(),
        count: policy.count,
        timeout: policy.timeout,
        kind: HistoryKind::ScrollBack,
        insertion: Insertion::Prepend,
        view: "conversation",
        state: "pending",
        other_tried: false,
        dedup_key: None,
    };
    // The view's request id is the first phone session id, so logs can trace one owner end to end.
    if !register_pending(ctx, pending.clone()) {
        return;
    }
    spawn_history_watchdog(ctx, Some(client), &pending);
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move { send_owned_history(&ctx, &client, pending).await });
}

/// Media details are filled in place. The request still has an owner and a terminal state, but
/// its insertion is storeOnly: it cannot prepend, replace, reveal, or move a conversation view.
fn backfill_media(
    ctx: &Ctx,
    client: Option<&Arc<Client>>,
    chat_id: String,
    before_id: Option<String>,
    request_id: String,
    generation: u64,
) {
    let request_id = request_id_or_new(request_id);
    let chat_id = ctx.db().canonical(&chat_id);
    let anchor = {
        let db = ctx.db();
        let id = before_id.or_else(|| db.newest(&chat_id).map(|newest| newest.0));
        id.and_then(|id| db.message(&chat_id, &id).map(|message| anchor_from_stored(&chat_id, &message)))
    };
    let Some(anchor) = anchor else {
        failed_history_page(ctx, chat_id, request_id, generation, HistoryKind::MediaBackfill, "no full media anchor is stored".into());
        return;
    };
    if anchor.id.starts_with("notice-") {
        failed_history_page(ctx, chat_id, request_id, generation, HistoryKind::MediaBackfill, "a local notice is not a media history anchor".into());
        return;
    }
    let key = (chat_id.clone(), anchor.id.clone());
    let already_owned = {
        let mut backfill = ctx.backfill.lock().unwrap_or_else(|p| p.into_inner());
        if backfill.contains_key(&key) {
            true
        } else {
            backfill.insert(key.clone(), request_id.clone());
            false
        }
    };
    if already_owned {
        let pending = local_pending(ctx, chat_id, request_id, generation, HistoryKind::MediaBackfill, anchor, 0);
        finish_local(ctx, pending, Vec::new(), false, false, "empty", Some("this media window is already owned by another request".into()));
        return;
    }
    let Some(client) = client else {
        release_backfill(ctx, &key, &request_id);
        failed_history_page(ctx, chat_id, request_id, generation, HistoryKind::MediaBackfill, "no connected client is available for media backfill".into());
        return;
    };
    let Ok(jid) = chat_id.parse::<Jid>() else {
        release_backfill(ctx, &key, &request_id);
        failed_history_page(ctx, chat_id, request_id, generation, HistoryKind::MediaBackfill, "invalid chat address".into());
        return;
    };
    let policy = ctx.history_policy();
    let pending = Pending {
        request_id: request_id.clone(),
        session_id: Some(request_id),
        chat_id: chat_id.clone(),
        address_generation: address_generation(&ctx.db(), &chat_id),
        generation,
        connection_generation: client.connection_generation(),
        anchor,
        request_address: jid.to_non_ad_string(),
        count: policy.count,
        timeout: policy.timeout,
        kind: HistoryKind::MediaBackfill,
        insertion: Insertion::StoreOnly,
        view: "media",
        state: "pending",
        other_tried: false,
        dedup_key: Some(key),
    };
    if !register_pending(ctx, pending.clone()) {
        if let Some(key) = &pending.dedup_key {
            release_backfill(ctx, key, &pending.request_id);
        }
        return;
    }
    spawn_history_watchdog(ctx, Some(client), &pending);
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move {
        // One media request at a time, 1.5 s apart; the command loop remains responsive.
        let _turn = ctx.backfill_gate.lock().await;
        send_owned_history(&ctx, &client, pending).await;
        tokio::time::sleep(Duration::from_millis(1500)).await;
    });
}

/// Set once the phone has nothing older than this message: the chat starts here. Hash the complete
/// anchor and address generation so equal ids with different senders, participants or timestamps
/// cannot share a marker, and an alias flip cannot reuse an earlier chat's marker.
fn start_flag(chat_id: &str, generation: &str, anchor: &HistoryAnchor) -> String {
    let mut hash = Sha256::new();
    for part in [chat_id, generation, &anchor.remote_jid, &anchor.id, &anchor.participant] {
        hash.update((part.len() as u64).to_le_bytes());
        hash.update(part.as_bytes());
    }
    hash.update([anchor.from_me as u8]);
    hash.update(anchor.ts.to_le_bytes());
    let digest = hash.finalize();
    let hex = digest.iter().map(|byte| format!("{byte:02x}")).collect::<String>();
    format!("history_begins:{hex}")
}

/// Trust boundary: the app issued a unique vendor session id for an exact wire anchor and the
/// phone echoes that id, but vendor completion matches only connection scope and request id — not
/// chat, cursor, count, timestamp, or a second full anchor. Here we independently validate the
/// stored local key, canonical chat, and every response key's range/conflict before accepting it.
fn response_anchor_valid(
    db: &Store,
    pending: &Pending,
    anchors: &HashMap<String, Vec<HistoryAnchor>>,
) -> bool {
    let Some(stored) = db.message(&pending.chat_id, &pending.anchor.id) else { return false };
    if !same_anchor(db, &pending.anchor, &anchor_from_stored(&pending.chat_id, &stored)) {
        return false;
    }
    let Some(anchor_order) = db.message_order(&pending.chat_id, &pending.anchor.id) else { return false };
    if anchors.keys().any(|chat| db.canonical(chat) != db.canonical(&pending.chat_id)) {
        return false;
    }
    let Some(rows) = anchors.get(&pending.chat_id).filter(|rows| !rows.is_empty()) else { return false };
    rows.iter().all(|row| {
        if row.id.is_empty()
            || row.ts <= 0
            || db.canonical(&row.remote_jid) != db.canonical(&pending.chat_id)
            || (pending.chat_id.ends_with("@g.us") && !row.from_me && row.participant.is_empty())
        {
            return false;
        }
        let Some(stored) = db.message(&pending.chat_id, &row.id) else { return false };
        if !same_anchor(db, row, &anchor_from_stored(&pending.chat_id, &stored)) {
            return false;
        }
        let Some(order) = db.message_order(&pending.chat_id, &row.id) else { return false };
        if row.id == pending.anchor.id {
            same_anchor(db, row, &pending.anchor) && order == anchor_order
        } else {
            // The page query uses (ts, rowid), not timestamp alone. A same-second row is accepted
            // only when its stored position proves it is older than the requested anchor.
            order < anchor_order
        }
    })
}

fn begin_alternate_retry(
    ctx: &Ctx,
    client: Option<&Client>,
    pending: &Pending,
    other: String,
    fresh_session: String,
) -> Option<Pending> {
    let previous_session = pending.session_id.clone()?;
    let mut registry = ctx.history();
    let stale = {
        let current = registry.pending.get(&pending.request_id)?;
        if current.session_id.as_deref() != Some(previous_session.as_str()) {
            return None;
        }
        current.connection_generation != 0
            && client.is_none_or(|client| client.connection_generation() != current.connection_generation)
    };
    if stale {
        let pending = registry.pending.remove(&pending.request_id)?;
        registry.finish(pending.request_id.clone());
        drop(registry);
        finish_taken(
            ctx,
            &pending,
            Vec::new(),
            false,
            false,
            "retired",
            Some("the connection generation changed before the alternate retry started".into()),
        );
        return None;
    }
    let current = registry.pending.get_mut(&pending.request_id)?;
    current.session_id = Some(fresh_session);
    current.request_address = other;
    current.state = "retrying";
    current.other_tried = true;
    let updated = current.clone();
    // The transition and its only retrying event are atomic with respect to cancellation,
    // retirement, the old watchdog, and a second response trying to claim the same owner.
    emit_history_page(
        ctx,
        &updated,
        Vec::new(),
        false,
        false,
        "retrying",
        Some("the first chat address had no older messages; trying its alias".into()),
    );
    Some(updated)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum AlternateRetry {
    Started,
    /// No other known address remains, so an anchor-proven answer can be authoritative.
    NoAlternate,
    /// An alias is known but cannot be requested; that is not evidence that history ends.
    Unavailable,
    /// Cancellation, retirement, a watchdog, or another response won the ownership race.
    Lost,
}

/// Retry an empty answer once under the chat's other address. The view request id stays stable,
/// but the phone session id is fresh, so the old answer and old watchdog become harmless late
/// events rather than completing the retry.
fn ask_under_other_address(ctx: &Ctx, db: &Store, client: &Arc<Client>, pending: &Pending) -> AlternateRetry {
    if pending.other_tried || !matches!(pending.kind, HistoryKind::ScrollBack | HistoryKind::MediaBackfill) {
        return AlternateRetry::NoAlternate;
    }
    let other = db.other_address(&pending.chat_id);
    let Some(other) = other.filter(|other| other != &pending.request_address) else {
        return AlternateRetry::NoAlternate;
    };
    if other.parse::<Jid>().is_err() {
        return AlternateRetry::Unavailable;
    }
    let fresh_session = request_id_or_new(String::new());
    let Some(updated) = begin_alternate_retry(ctx, Some(client.as_ref()), pending, other, fresh_session) else {
        return AlternateRetry::Lost;
    };
    info!(
        "history request {} for {}: empty under the first address; retrying under {} with a fresh session",
        updated.request_id, updated.chat_id, updated.request_address
    );
    spawn_history_watchdog(ctx, Some(client), &updated);
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move {
        if updated.kind == HistoryKind::MediaBackfill {
            let _turn = ctx.backfill_gate.lock().await;
            send_owned_history(&ctx, &client, updated).await;
        } else {
            send_owned_history(&ctx, &client, updated).await;
        }
    });
    AlternateRetry::Started
}

fn fail_history_session(ctx: &Ctx, client: Option<&Arc<Client>>, session: Option<&str>, reason: String) {
    let Some(session) = session else { return };
    let request_ids: Vec<String> = {
        let registry = ctx.history();
        registry.pending.values()
            .filter(|pending| pending.session_id.as_deref() == Some(session))
            .map(|pending| pending.request_id.clone())
            .collect()
    };
    for request_id in request_ids {
        finish_pending(ctx, client.map(|client| client.as_ref()), &request_id, Some(session), Vec::new(), false, false, "failed", Some(reason.clone()));
    }
}

/// Apply only the response whose current vendor session owns a pending request. Unmatched
/// chunks have already been ingested into the store; they never complete a request, set a start
/// flag, or emit a page for a view. Only one visible, valid conversation with positive anchor
/// proof can own a view page. Each request keeps one DB snapshot from validation through claim.
fn answer_history_requests(
    ctx: &Ctx,
    client: Option<&Arc<Client>>,
    response: &HistoryResponse,
    session: Option<&str>,
) {
    let Some(session) = session else { return };
    let connection = client.map(|client| client.as_ref());
    let waiting: Vec<Pending> = {
        let registry = ctx.history();
        registry.pending.values()
            .filter(|pending| pending.session_id.as_deref() == Some(session))
            .cloned()
            .collect()
    };
    for pending in waiting {
        let db = ctx.db();
        if address_generation(&db, &pending.chat_id) != pending.address_generation {
            drop(db);
            finish_pending(ctx, connection, &pending.request_id, Some(session), Vec::new(), false, false, "failed", Some("the chat address generation changed while the answer was ingested".into()));
            continue;
        }
        let conversation = match response.conversations.as_slice() {
            [] => {
                drop(db);
                finish_pending(ctx, connection, &pending.request_id, Some(session), Vec::new(), false, false, "failed", Some("the answer contained no conversations".into()));
                continue;
            }
            [one] => one,
            _ => {
                drop(db);
                finish_pending(ctx, connection, &pending.request_id, Some(session), Vec::new(), false, false, "failed", Some("the answer contained multiple conversations; it was stored without applying a page".into()));
                continue;
            }
        };
        if conversation.hidden || !conversation.valid {
            drop(db);
            finish_pending(ctx, connection, &pending.request_id, Some(session), Vec::new(), false, false, "failed", Some("the answer's conversation was hidden or failed key validation".into()));
            continue;
        }
        if conversation.chat_id != pending.chat_id {
            drop(db);
            finish_pending(ctx, connection, &pending.request_id, Some(session), Vec::new(), false, false, "failed", Some(format!("the answer session named {} instead of {}", conversation.wire_id, pending.chat_id)));
            continue;
        }
        if conversation.message_count == 0 {
            // An empty envelope proves no cursor, key, or range. It is retryable, never history end.
            drop(db);
            finish_pending(ctx, connection, &pending.request_id, Some(session), Vec::new(), false, false, "empty", Some("the empty answer carried no message-anchor proof; retry later".into()));
            continue;
        }
        if !response_anchor_valid(&db, &pending, &response.anchors) {
            drop(db);
            finish_pending(ctx, connection, &pending.request_id, Some(session), Vec::new(), false, false, "failed", Some("the answer did not preserve the request's full anchor and row order".into()));
            continue;
        }
        let rows = &response.anchors[&pending.chat_id];
        let messages = if pending.insertion == Insertion::StoreOnly {
            Vec::new()
        } else {
            db.messages_before(&pending.chat_id, pending.anchor.ts, &pending.anchor.id, pending.count)
        };
        // Only an answer carrying the exact anchor and no older bubble proves the boundary. An
        // empty envelope took the explicit incomplete path above and can never set this flag.
        let no_older = messages.is_empty() && rows.iter().all(|row| row.id == pending.anchor.id);
        let mut complete = false;
        if no_older && matches!(pending.kind, HistoryKind::ScrollBack | HistoryKind::MediaBackfill) {
            match client.map_or(AlternateRetry::NoAlternate, |client| ask_under_other_address(ctx, &db, client, &pending)) {
                AlternateRetry::Started | AlternateRetry::Lost => {
                    drop(db);
                    continue;
                }
                AlternateRetry::Unavailable => {
                    drop(db);
                    finish_pending(ctx, connection, &pending.request_id, Some(session), Vec::new(), false, false, "empty", Some("the other chat address is known but could not be asked; retry later".into()));
                    continue;
                }
                AlternateRetry::NoAlternate => complete = pending.kind == HistoryKind::ScrollBack,
            }
        }
        let state = if messages.is_empty() && pending.insertion != Insertion::StoreOnly { "empty" } else { "succeeded" };
        // The DB snapshot is still held while ownership and connection generation are claimed,
        // so no alias merge can move the anchor between validation and the start-flag write.
        let Some(claimed) = take_pending(ctx, connection, &pending.request_id, Some(session)) else {
            drop(db);
            continue;
        };
        if complete {
            let flag = start_flag(&claimed.chat_id, &claimed.address_generation, &claimed.anchor);
            if let Err(error) = db.set_flag(&flag) {
                drop(db);
                finish_taken(ctx, &claimed, Vec::new(), false, false, "failed", Some(format!("could not record the history boundary: {error}")));
                continue;
            }
        }
        info!(
            "history request {} for {}: session matched, chunk messages {}, page messages {}, complete {}",
            claimed.request_id,
            claimed.chat_id,
            conversation.message_count,
            messages.len(),
            complete
        );
        drop(db);
        finish_taken(ctx, &claimed, messages, complete, false, state, None);
    }
}

/// Stop waiting for one view request. The phone answer, if it later arrives, is still ingested
/// store-only because no pending entry with that session remains.
fn cancel_history(ctx: &Ctx, request_id: &str) {
    let pending = {
        let mut registry = ctx.history();
        let Some(pending) = registry.pending.remove(request_id) else { return };
        registry.finish(request_id.to_string());
        pending
    };
    finish_taken(ctx, &pending, Vec::new(), false, false, "cancelled", Some("the requesting view cancelled it".into()));
}

fn retire_history_where(ctx: &Ctx, reason: &str, matches: impl Fn(&Pending) -> bool) {
    let pending: Vec<Pending> = {
        let mut registry = ctx.history();
        let ids: Vec<String> = registry.pending.values()
            .filter(|pending| matches(pending))
            .map(|pending| pending.request_id.clone())
            .collect();
        let mut retired = Vec::with_capacity(ids.len());
        for id in ids {
            if let Some(pending) = registry.pending.remove(&id) {
                registry.finish(pending.request_id.clone());
                retired.push(pending);
            }
        }
        retired
    };
    for pending in pending {
        finish_taken(ctx, &pending, Vec::new(), false, false, "retired", Some(reason.to_string()));
    }
}

/// Logout and tests retire every owner, including local pages. Connection events use the scoped
/// variant below so a delayed old callback cannot drain a newer generation or local initial page.
fn retire_history(ctx: &Ctx, reason: &str) {
    retire_history_where(ctx, reason, |_| true);
    ctx.sync().banner = false;   // full logout/reset only; scoped retirement leaves newer banners alone
}

fn retire_connection_history(ctx: &Ctx, generation: u64, inclusive: bool, reason: &str) {
    retire_history_where(ctx, reason, |pending| {
        pending.connection_generation != 0
            && if inclusive {
                pending.connection_generation <= generation
            } else {
                pending.connection_generation < generation
            }
    });
}

#[derive(Clone, Debug)]
struct ConversationReceipt {
    /// The unfiltered identity on the wire, before aliases or hidden-chat filtering.
    wire_id: String,
    chat_id: String,
    hidden: bool,
    valid: bool,
    message_count: usize,
}

#[derive(Default)]
struct HistoryResponse {
    conversations: Vec<ConversationReceipt>,
    /// Full keys carried by real bubble payloads, keyed by their validated canonical chat.
    anchors: HashMap<String, Vec<HistoryAnchor>>,
}

struct Ingested {
    response: HistoryResponse,
    /// Messages already stored without download details that now have them.
    upgraded: Vec<(String, String)>,
    /// Calls the chunk listed (the phone's call history), and how many of them were new here.
    calls: (usize, usize),
    /// A newly inserted outgoing sticker changed the dedicated recent collection.
    stickers_changed: bool,
}

struct ConversationValidation {
    /// Aligned with `conv.messages`; invalid rows are never written.
    rows: Vec<bool>,
    anchors: Vec<HistoryAnchor>,
    valid: bool,
}

struct IngestedConversation {
    chat_id: String,
    validation: ConversationValidation,
    stickers_changed: bool,
}

#[allow(clippy::type_complexity)]
fn validated_history_key(
    s: &Store,
    chat_id: &str,
    key: &wa::MessageKey,
    participant_fallback: Option<&str>,
) -> Result<(String, String, bool, String), String> {
    let remote_jid = key.remote_jid.as_deref().filter(|id| !id.is_empty()).ok_or("history key has no remote JID")?;
    remote_jid.parse::<Jid>().map_err(|_| format!("history key has invalid remote JID {remote_jid}"))?;
    if s.canonical(remote_jid) != s.canonical(chat_id) {
        return Err(format!("history key remote JID {remote_jid} does not belong to {chat_id}"));
    }
    let id = key.id.as_deref().filter(|id| !id.is_empty()).ok_or("history key has no message id")?;
    let from_me = key.from_me.unwrap_or(false);
    let participant = if chat_id.ends_with("@g.us") && !from_me {
        key.participant.clone().or_else(|| participant_fallback.map(str::to_string)).unwrap_or_default()
    } else {
        String::new()
    };
    if !participant.is_empty() {
        participant.parse::<Jid>().map_err(|_| format!("history key has invalid participant {participant}"))?;
    }
    Ok((remote_jid.to_string(), id.to_string(), from_me, participant))
}

fn validate_nested_history_keys(
    s: &Store,
    chat_id: &str,
    wmi: &wa::WebMessageInfo,
    from_me: bool,
) -> Result<(), String> {
    let is_group = chat_id.ends_with("@g.us");
    for reaction in &wmi.reactions {
        let key = reaction.key.as_option().ok_or("history reaction has no key")?;
        let (_, id, reactor_from_me, participant) = validated_history_key(s, chat_id, key, None)?;
        if is_group && !reactor_from_me && participant.is_empty() {
            return Err(format!("history reaction {id} has no group reactor"));
        }
    }
    if let Some(pin) = wmi.pin_in_chat.as_option() {
        let key = pin.key.as_option().ok_or("history pin add-on has no event key")?;
        validated_history_key(s, chat_id, key, None)?;
    }
    if let Some(pin) = wmi.message.as_option().and_then(|message| message.pin_in_chat_message.as_option()) {
        let key = pin.key.as_option().ok_or("history pin control has no parent key")?;
        let (_, id, parent_from_me, participant) = validated_history_key(s, chat_id, key, None)?;
        if is_group && !parent_from_me && participant.is_empty() {
            return Err(format!("history pin parent {id} has no group author"));
        }
    }
    if from_me {
        for receipt in &wmi.user_receipt {
            if receipt.user_jid.is_empty() {
                return Err("history receipt has no user JID".into());
            }
            receipt.user_jid.parse::<Jid>().map_err(|_| format!("history receipt has invalid user JID {}", receipt.user_jid))?;
        }
    }
    for update in &wmi.poll_updates {
        let key = update.poll_update_message_key.as_option().ok_or("history poll update has no key")?;
        let (_, id, voter_from_me, participant) = validated_history_key(s, chat_id, key, None)?;
        if is_group && !voter_from_me && participant.is_empty() {
            return Err(format!("history poll update {id} has no group voter"));
        }
    }
    Ok(())
}

/// Validate the actual wire key before any row write. Control/add-on rows need a matching chat
/// and id but not a bubble timestamp/author; visible bubbles and system notices need both.
fn history_row_anchor(s: &Store, chat_id: &str, wmi: &wa::WebMessageInfo) -> Result<Option<HistoryAnchor>, String> {
    let key = wmi.key.as_option().ok_or("history row has no message key")?;
    let (remote_jid, id, from_me, participant) = validated_history_key(s, chat_id, key, wmi.participant.as_deref())?;
    validate_nested_history_keys(s, chat_id, wmi, from_me)?;
    let is_group = chat_id.ends_with("@g.us");
    let ts = wmi.message_timestamp.unwrap_or(0) as i64;
    let message = wmi.message.as_option();
    let content = message.and_then(extract::content);
    let sender = if from_me {
        ""
    } else if is_group {
        participant.as_str()
    } else {
        chat_id
    };
    // Pin/reaction/add-on operations are not visible bubbles and may carry an operation time.
    // Actual content and visible system notices must have a complete display key and timestamp.
    let visible_system = content.is_none() && system_notice(s, wmi, from_me, sender).is_some();
    if content.is_none() && !visible_system {
        return Ok(None);
    }
    if ts <= 0 {
        return Err(format!("visible history row {id} has no timestamp"));
    }
    if is_group && !from_me && participant.is_empty() {
        return Err(format!("visible history group row {id} has no participant"));
    }
    Ok(Some(HistoryAnchor {
        remote_jid,
        from_me,
        id,
        participant,
        ts,
    }))
}

fn validate_conversation(s: &Store, chat_id: &str, conv: &wa::Conversation) -> ConversationValidation {
    let mut validation = ConversationValidation { rows: Vec::with_capacity(conv.messages.len()), anchors: Vec::new(), valid: true };
    let mut seen: HashMap<String, (usize, HistoryAnchor)> = HashMap::new();
    let mut conflicted = HashSet::new();
    for (index, row) in conv.messages.iter().enumerate() {
        let Some(wmi) = row.message.as_option() else {
            validation.rows.push(true);
            continue;
        };
        match history_row_anchor(s, chat_id, wmi) {
            Ok(Some(anchor)) => {
                if conflicted.contains(&anchor.id) {
                    validation.rows.push(false);
                    validation.valid = false;
                    continue;
                }
                let stored_conflict = s.message(chat_id, &anchor.id)
                    .is_some_and(|stored| !same_anchor(s, &anchor, &anchor_from_stored(chat_id, &stored)));
                let previous_conflict = seen.get(&anchor.id)
                    .filter(|(_, previous)| !same_anchor(s, &anchor, previous))
                    .map(|(previous_index, _)| *previous_index);
                if stored_conflict || previous_conflict.is_some() {
                    if let Some(previous_index) = previous_conflict {
                        validation.rows[previous_index] = false;
                    }
                    conflicted.insert(anchor.id.clone());
                    validation.rows.push(false);
                    validation.valid = false;
                    warn!("rejecting conflicting history message id {} in {chat_id}", anchor.id);
                    continue;
                }
                seen.insert(anchor.id.clone(), (index, anchor.clone()));
                validation.rows.push(true);
                validation.anchors.push(anchor);
            }
            Ok(None) => validation.rows.push(true),
            Err(reason) => {
                warn!("rejecting invalid history row in {chat_id}: {reason}");
                validation.rows.push(false);
                validation.valid = false;
            }
        }
    }
    validation
}

/// Validate a JID after applying the same namespace normalization as the identity store. The
/// original string remains available for wire anchors; only this comparison is normalized.
fn has_jid_namespace(value: &str, namespace: &str) -> bool {
    value.parse::<Jid>().is_ok() && normalize_jid(value).ends_with(namespace)
}

/// History uses an empty field and `-` for an absent pushname, not an explicit clear. wacore
/// documents the sentinel in its own-pushname decoder; the raw remainder reaches the app unfiltered.
fn history_push_name(name: &str) -> Option<&str> {
    (!name.is_empty() && name != "-").then_some(name)
}

/// Decodes one history-sync chunk into the store.
fn ingest_history(
    lazy: &whatsapp_rust::wacore::types::events::LazyHistorySync,
    db: &Mutex<Store>,
) -> Result<Ingested, String> {
    let mut stream = lazy.stream();
    let store = db.lock().unwrap_or_else(|p| p.into_inner());
    store.batch(|s| {
        let mut response = HistoryResponse::default();
        let mut upgraded = Vec::new();
        let mut stickers_changed = false;
        while let Some(conv) = stream.next_conversation().map_err(|e| e.to_string())? {
            let wire_id = conv.id.clone();
            let message_count = conv.messages.len();
            match ingest_conversation(s, &conv, &mut upgraded)? {
                Some(ingested) => {
                    stickers_changed |= ingested.stickers_changed;
                    let chat_id = ingested.chat_id;
                    response.conversations.push(ConversationReceipt {
                        wire_id,
                        chat_id: chat_id.clone(),
                        hidden: false,
                        valid: ingested.validation.valid,
                        message_count,
                    });
                    if !ingested.validation.anchors.is_empty() {
                        response.anchors.entry(chat_id).or_insert_with(Vec::new).extend(ingested.validation.anchors);
                    }
                }
                None => response.conversations.push(ConversationReceipt {
                    chat_id: wire_id.clone(),
                    wire_id,
                    hidden: true,
                    valid: false,
                    message_count,
                }),
            }
        }
        let rest = stream.remainder().map_err(|e| e.to_string())?;
        let calls = (rest.call_log_records.len(), call_log::ingest(s, &rest.call_log_records));
        for p in &rest.pushnames {
            if let (Some(id), Some(name)) = (&p.id, &p.pushname)
                && let Some(name) = history_push_name(name)
            {
                // Top-level history pushname rows carry no timestamp. They can fill an unseen
                // identity, but time 0 cannot overwrite timed live or message evidence.
                s.set_push_name(id, name, PushNameSource::History, 0);
            }
        }
        for m in &rest.phone_number_to_lid_mappings {
            if let (Some(pn), Some(lid)) = (&m.pn_jid, &m.lid_jid) {
                if !has_jid_namespace(pn, "@s.whatsapp.net")
                    || !has_jid_namespace(lid, "@lid")
                    || normalize_jid(pn) == normalize_jid(lid)
                {
                    return Err(format!("invalid phone-number/LID mapping {pn} <-> {lid}"));
                }
                // This remainder is independent mapping evidence, unlike a lone conversation
                // alias field. Point whichever form has no chat at the one that does.
                if s.chat(lid).is_some() { s.add_alias(pn, lid) } else { s.add_alias(lid, pn) }
            }
        }
        Ok(Ingested {
            response,
            upgraded,
            calls,
            stickers_changed,
        })
    })
}

fn ingest_conversation(
    s: &Store,
    conv: &wa::Conversation,
    upgraded: &mut Vec<(String, String)>,
) -> Result<Option<IngestedConversation>, String> {
    if is_hidden_chat(&conv.id) {
        return Ok(None);
    }
    if conv.id.parse::<Jid>().is_err() {
        return Err(format!("history conversation has invalid id {}", conv.id));
    }
    for (alt, namespace) in [(&conv.pn_jid, "@s.whatsapp.net"), (&conv.lid_jid, "@lid")] {
        if let Some(alt) = alt {
            if !has_jid_namespace(alt, namespace) {
                return Err(format!("history conversation has invalid alias {alt}"));
            }
        }
    }
    let normalized_conv_id = normalize_jid(&conv.id);
    if !conv.id.ends_with("@g.us")
        && let (Some(pn), Some(lid)) = (&conv.pn_jid, &conv.lid_jid)
    {
        let normalized_pn = normalize_jid(pn);
        let normalized_lid = normalize_jid(lid);
        if normalized_conv_id != normalized_pn && normalized_conv_id != normalized_lid {
            let canonical = s.canonical(&conv.id);
            if canonical != s.canonical(pn) && canonical != s.canonical(lid) {
                return Err(format!("history conversation {} does not match its PN/LID envelope", conv.id));
            }
        }
    }
    let complete_pair = !conv.id.ends_with("@g.us") && conv.pn_jid.is_some() && conv.lid_jid.is_some();
    let mut chat_id = s.canonical(&conv.id);
    for alt in [&conv.pn_jid, &conv.lid_jid].into_iter().flatten() {
        let alt_canonical = s.canonical(alt);
        let distinct = chat_id != alt_canonical;
        let normalized_alt = normalize_jid(alt);
        let same_namespace = ["@s.whatsapp.net", "@lid", "@g.us"]
            .into_iter()
            .any(|namespace| {
                normalized_conv_id.ends_with(namespace) && normalized_alt.ends_with(namespace)
            });
        if distinct && same_namespace && normalized_alt != normalized_conv_id {
            return Err(format!("history conversation {} has same-namespace alias {alt}", conv.id));
        }
        if distinct && !complete_pair && s.chat(&chat_id).is_some() && s.chat(&alt_canonical).is_some() {
            return Err(format!("history conversation {} has an unverified alias {alt} that would merge two chats", conv.id));
        }
        s.add_alias(alt, &chat_id);
        // Each insertion can choose a different existing survivor; never pass a stale target to
        // the next alias or validate rows against the pre-alias envelope.
        chat_id = s.canonical(&conv.id);
    }
    let is_group = chat_id.ends_with("@g.us");
    let validation = validate_conversation(s, &chat_id, conv);

    let name = conv.name.as_deref().or(conv.display_name.as_deref()).unwrap_or("");
    let unread = conv.unread_count.unwrap_or(0);
    s.upsert_chat(&ChatMeta {
        id: &chat_id,
        name,
        is_group,
        unread,
        pinned: conv.pinned.unwrap_or(0) as i64,
        archived: conv.archived.unwrap_or(false),
        mute_end: conv.mute_end_time.map(|t| t as i64).unwrap_or(0),
    });
    for alt in [&conv.pn_jid, &conv.lid_jid].into_iter().flatten() {
        s.adopt_settings(&s.canonical(alt), &chat_id);
        s.adopt_settings(alt, &chat_id);
    }
    if conv.marked_as_unread == Some(true) && unread == 0 {
        s.set_marked_unread(&chat_id, true);
    }
    if let Some(seconds) = conv.ephemeral_expiration {
        s.set_ephemeral(&chat_id, seconds);
    }

    let mut stickers_changed = false;
    for (index, hm) in conv.messages.iter().enumerate() {
        if !validation.rows[index] {
            continue;
        }
        let Some(wmi) = hm.message.as_option() else { continue };
        let Some(key) = wmi.key.as_option() else { continue };
        for r in &wmi.reactions {
            let (Some(rkey), Some(id)) = (r.key.as_option(), key.id.as_deref()) else { continue };
            let reactor = match (rkey.from_me.unwrap_or(false), is_group) {
                (true, _) => "me".to_string(),
                (false, true) => rkey.participant.clone().unwrap_or_default(),
                (false, false) => chat_id.clone(),
            };
            s.set_reaction(&chat_id, id, &reactor, r.text.as_deref().unwrap_or(""), r.sender_timestamp_ms.unwrap_or(0));
        }
        let msg = wmi.message.as_option();
        // History add-on rows name the parent in the outer key and the operation in the nested
        // key. This is deliberately different from a live PinInChatMessage, whose nested key is
        // the parent and whose outer envelope names the operation.
        if let Some(pin) = wmi.pin_in_chat.as_option()
            && let Some(event_key) = pin.key.as_option().map(extract::PinKey::from_wa)
        {
            use wa::pin_in_chat::Type as PinType;
            let pinned = match pin.r#type {
                Some(PinType::PIN_FOR_ALL) => Some(true),
                Some(PinType::UNPIN_FOR_ALL) => Some(false),
                _ => None,
            };
            if let Some(pinned) = pinned {
                let mut control = extract::PinControl {
                    parent: {
                        let mut parent = extract::PinKey::from_wa(key);
                        if is_group && parent.participant.is_empty() {
                            parent.participant = wmi.participant.clone().unwrap_or_default();
                        }
                        parent
                    },
                    pinned,
                    duration: if pinned {
                        pin.message_add_on_context_info.as_option().and_then(|c| c.message_add_on_duration_in_secs)
                    } else {
                        None
                    },
                    sender_timestamp_ms: pin.sender_timestamp_ms.unwrap_or(0),
                    server_timestamp_ms: pin.server_timestamp_ms.unwrap_or(0),
                };
                if control.server_timestamp_ms <= 0 {
                    control.server_timestamp_ms = (wmi.message_timestamp.unwrap_or(0) as i64).saturating_mul(1000);
                }
                s.apply_pin(&chat_id, &control.with_event(event_key));
            }
        }
        if wmi.pin_in_chat.as_option().is_none()
            && let Some(extract::Control::Pin(mut control)) = msg.and_then(extract::control)
        {
            if control.server_timestamp_ms <= 0 {
                control.server_timestamp_ms = (wmi.message_timestamp.unwrap_or(0) as i64).saturating_mul(1000);
            }
            let event = control.with_event(extract::PinKey::from_wa(key));
            s.apply_pin(&chat_id, &event);
        }
        let from_me = key.from_me.unwrap_or(false);
        // Who got and read your older messages, and when (Message info).
        if from_me && let Some(id) = key.id.as_deref() {
            for r in &wmi.user_receipt {
                let who = if is_group { s.canonical(&r.user_jid) } else { chat_id.clone() };
                if let Some(ts) = r.receipt_timestamp.filter(|t| *t > 0) {
                    s.set_receipt(&chat_id, id, &who, 2, ts);
                }
                if let Some(ts) = r.read_timestamp.or(r.played_timestamp).filter(|t| *t > 0) {
                    s.set_receipt(&chat_id, id, &who, 3, ts);
                }
            }
        }
        let sender = match (from_me, is_group) {
            (true, _) => String::new(),
            (false, true) => key.participant.clone().or_else(|| wmi.participant.clone()).unwrap_or_default(),
            (false, false) => chat_id.clone(),
        };
        let Some(content) = msg.and_then(extract::content).or_else(|| system_notice(s, wmi, from_me, &sender)) else { continue };
        let push_name = wmi.push_name.as_deref().and_then(history_push_name);
        if !from_me && !sender.is_empty()
            && let Some(name) = push_name
        {
            let ts = i64::try_from(wmi.message_timestamp.unwrap_or(0))
                .unwrap_or(i64::MAX)
                .saturating_mul(1000);
            s.set_push_name(&sender, name, PushNameSource::History, ts);
        }
        let id = key.id.clone().unwrap_or_default();
        let new_media = content.media.as_ref().is_some_and(|media| s.insert_media(&chat_id, &id, media));
        if let Some(sound) = &content.audio {
            s.insert_media(&chat_id, &store::sound_key(&id), sound);
        }
        if let Some(sticker) = &content.media {
            stickers_changed |= !s.heal_favorite_from_copy(sticker).is_empty();
            if let Some(sound) = &content.audio {
                stickers_changed |= !s.heal_favorite_audio_from_copy(sticker, sound).is_empty();
            }
        }
        let new_extra = s.insert_extra(&chat_id, &id, &content.thumb, content.extra.as_ref());
        let mut new_votes = false;
        if content.kind == "poll" {
            if let Some(secret) = msg.and_then(extract::message_secret) {
                let creator = if from_me { "me".to_string() } else { sender.clone() };
                s.set_poll(&chat_id, &id, &secret, &creator);
            }
            // History hands over the votes already decrypted.
            let options = s.poll_options(&chat_id, &id);
            for update in &wmi.poll_updates {
                let (Some(vkey), Some(vote)) = (update.poll_update_message_key.as_option(), update.vote.as_option()) else { continue };
                let voter = match (vkey.from_me.unwrap_or(false), is_group) {
                    (true, _) => "me".to_string(),
                    (false, true) => vkey.participant.clone().unwrap_or_default(),
                    (false, false) => chat_id.clone(),
                };
                let chosen = option_names(&options, &vote.selected_options);
                new_votes |= s.set_vote(&chat_id, &id, &voter, &chosen, update.sender_timestamp_ms.unwrap_or(0));
            }
        }
        if let Some(quote) = msg.and_then(extract::quote) {
            s.insert_quote(&chat_id, &id, &quote);
        }
        let forwarded = msg.map_or(0, extract::forwarding_score);
        // Disappearing: when it was sent and for how long (from the phone), else its own timer.
        let (eph_start, eph_secs) = match (wmi.ephemeral_start_timestamp, wmi.ephemeral_duration) {
            (Some(start), Some(secs)) if secs > 0 => (start as i64, secs),
            _ => (wmi.message_timestamp.unwrap_or(0) as i64, msg.map_or(0, extract::expiration)),
        };
        let inserted = s.insert_message(
            &chat_id,
            &StoredMessage {
                id: id.clone(),
                from_me,
                sender,
                push_name: push_name.unwrap_or("").to_string(),
                ts: wmi.message_timestamp.unwrap_or(0) as i64,
                kind: content.kind.to_string(),
                text: content.text,
                file_name: content.file_name,
                status: if from_me { delivery(wmi) } else { 0 },
            },
        );
        s.set_forwarded(&chat_id, &id, forwarded);
        s.set_expiry(&chat_id, &id, eph_start, eph_secs);
        // Schema v3 kept old message rows while replacing their media. History supplies the first
        // media row for those messages, but its arrival order is not the sends' order.
        if (inserted || new_media) && from_me && content.kind == "sticker" {
            let ts_ms = i64::try_from(wmi.message_timestamp.unwrap_or(0))
                .unwrap_or(i64::MAX)
                .saturating_mul(1000);
            stickers_changed |= s.record_history_sticker(&chat_id, &id, ts_ms);
        }
        if (new_media || new_extra || new_votes) && !inserted {
            upgraded.push((chat_id.clone(), id));
        }
    }
    Ok(Some(IngestedConversation {
        chat_id,
        validation,
        stickers_changed,
    }))
}

/// History carries WhatsApp's own notices as stubs: missed calls, group changes... The app has the
/// words for every one of them, so each is an id and the names (or the timer) it names.
fn system_notice(s: &Store, wmi: &wa::WebMessageInfo, from_me: bool, actor: &str) -> Option<extract::Content> {
    use wa::web_message_info::StubType as T;
    let params = &wmi.message_stub_parameters;
    let who = if from_me || actor.is_empty() { json!(extract::SELF) } else { named(s, actor) };
    let names = Value::Array(params.iter().map(|p| named(s, p)).collect());
    let first = params.first().cloned().unwrap_or_default();
    let (key, args) = match wmi.message_stub_type? {
        T::CALL_MISSED_VOICE | T::CALL_MISSED_GROUP_VOICE => ("notice.missedVoiceCall", json!({})),
        T::CALL_MISSED_VIDEO | T::CALL_MISSED_GROUP_VIDEO => ("notice.missedVideoCall", json!({})),
        T::GROUP_CREATE => ("notice.groupCreated", json!({ "who": who, "name": first })),
        T::GROUP_CHANGE_SUBJECT => ("notice.groupRenamed", json!({ "who": who, "name": first })),
        T::GROUP_CHANGE_ICON => ("notice.groupIcon", json!({ "who": who })),
        T::GROUP_CHANGE_DESCRIPTION => ("notice.groupDescription", json!({ "who": who })),
        T::GROUP_PARTICIPANT_ADD => ("notice.membersAdded", json!({ "who": who, "names": names })),
        T::GROUP_PARTICIPANT_REMOVE => ("notice.membersRemoved", json!({ "who": who, "names": names })),
        T::GROUP_PARTICIPANT_LEAVE => ("notice.membersLeft", json!({ "names": names })),
        T::GROUP_PARTICIPANT_PROMOTE => ("notice.memberPromoted", json!({ "who": who, "names": names })),
        T::GROUP_PARTICIPANT_INVITE | T::GROUP_PARTICIPANT_LINKED_GROUP_JOIN | T::GROUP_PARTICIPANT_ADD_REQUEST_JOIN => {
            ("notice.membersJoined", json!({ "names": names }))
        }
        T::CHANGE_EPHEMERAL_SETTING => match first.parse::<u32>() {
            Ok(seconds) => (extract::ephemeral_key(seconds, 0), json!({ "who": who, "when": seconds })),
            Err(_) => ("notice.timerChanged", json!({ "who": who })),
        },
        T::BLOCK_CONTACT => if first == "true" {
            ("notice.blocked", json!({}))
        } else {
            ("notice.unblocked", json!({}))
        },
        _ => return None,
    };
    Some(extract::system(extract::notice(key, args)))
}

/// WebMessageInfo.Status -> 1 sent, 2 delivered, 3 read.
/// Who a notice names, as the app words it: the sentinel where it is you, their name otherwise.
fn named(s: &Store, jid: &str) -> Value {
    if s.is_me(jid) { json!(extract::SELF) } else { json!(s.person_name(jid, "")) }
}

/// A name already in hand (not an address) as a notice's argument: the sentinel where it is you.
fn who_arg(name: &str) -> Value {
    if name == "You" { json!(extract::SELF) } else { json!(name) }
}

fn delivery(wmi: &wa::WebMessageInfo) -> u8 {
    use wa::web_message_info::Status;
    match wmi.status {
        Some(Status::READ | Status::PLAYED) => 3,
        Some(Status::DELIVERY_ACK) => 2,
        _ => 1,
    }
}

// â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ Polls â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

/// Option hashes (what a vote carries) back to option names.
fn option_names(options: &[String], hashes: &[Vec<u8>]) -> Vec<String> {
    options
        .iter()
        .filter(|o| hashes.iter().any(|h| h.as_slice() == whatsapp_rust::wacore::poll::compute_option_hash(o).as_slice()))
        .cloned()
        .collect()
}

/// "me" (a poll you made on your phone, from history) in the chat's address family.
fn poll_creator(client: &Client, chat_id: &str, creator: &str) -> Option<Jid> {
    if creator == "me" {
        let own = if chat_id.ends_with("@lid") { client.lid().or_else(|| client.pn()) } else { client.pn() };
        return own.map(|j| j.to_non_ad());
    }
    creator.parse().ok()
}

/// A vote arrived (someone's, or yours from the phone): decrypt it with the poll's secret.
async fn poll_vote(ctx: &Ctx, client: &Arc<Client>, info: &MessageInfo, vote: extract::PollVote) {
    let chat_id = ctx.db().canonical(&info.source.chat.to_non_ad_string());
    let Some((secret, creator, options)) = poll_meta(ctx, &chat_id, &vote.poll_id) else {
        warn!("vote for unknown poll {chat_id}/{}", vote.poll_id);
        return;
    };
    let late = whatsapp_rust::wacore::time::now_millis() - if vote.ts > 0 { vote.ts } else { info.timestamp.as_millis() };
    info!("vote on {chat_id}/{} from {} (from me: {}), arrived {late} ms after it was cast", vote.poll_id, info.source.sender, info.source.is_from_me);
    let Some(creator) = poll_creator(client, &chat_id, &creator) else { return };
    let voter = info.source.sender.to_non_ad();
    let ciphertext = whatsapp_rust::features::PollVoteCiphertext { enc_payload: &vote.payload, enc_iv: &vote.iv };
    match client.polls().decrypt_vote_raw(ciphertext, &secret, &vote.poll_id, &creator, &voter).await {
        Ok(hashes) => {
            let who = if info.source.is_from_me { "me".to_string() } else { voter.to_string() };
            let ts = if vote.ts > 0 { vote.ts } else { info.timestamp.as_millis() };
            if ctx.db().set_vote(&chat_id, &vote.poll_id, &who, &option_names(&options, &hashes), ts) {
                send_message_update(ctx, &chat_id, &vote.poll_id);
            }
        }
        Err(e) => warn!("couldn't decrypt a vote on {chat_id}/{}: {e}", vote.poll_id),
    }
}

/// Your vote: stored, echoed so the bubble rebuilds once (bars sliding), then sent (encrypted
/// with the poll's secret).
async fn vote_poll(ctx: &Ctx, client: &Arc<Client>, chat_id: String, poll_id: String, options: Vec<String>) {
    // The same canonical form every ingress path keys chats by: an alias form here would miss the
    // polls row, store the vote under a key poll_results never reads, and look the message up
    // under an id send_message_update cannot find — each failing silently.
    let chat_id = ctx.db().canonical(&chat_id);
    info!("voting {options:?} on {chat_id}/{poll_id}");
    let Some((secret, creator, _)) = poll_meta(ctx, &chat_id, &poll_id) else {
        warn!("no key for poll {chat_id}/{poll_id}");
        toast(ctx, false, "toast.pollKeyMissing", &[]);
        return;
    };
    let Some(creator) = poll_creator(client, &chat_id, &creator) else { return };
    // Echo on every tap, not only when set_vote reports a change: the app rebuilds the bubble
    // from the echo, so a gated echo leaves the vote invisible until "View votes" reads the model.
    ctx.db().set_vote(&chat_id, &poll_id, "me", &options, whatsapp_rust::wacore::time::now_millis());
    send_message_update(ctx, &chat_id, &poll_id);
    match send_vote(ctx, client, &chat_id, &poll_id, &creator, &secret, &options).await {
        Ok(()) => info!("vote on {chat_id}/{poll_id} sent"),
        Err(e) => {
            warn!("vote on {chat_id}/{poll_id} failed: {e}");
            toast(ctx, false, "toast.voteCouldNotBeSent", &[]);
        }
    }
}

/// A poll's key, creator and options: ours, or (polls from before WAFluent kept keys) the
/// key the WhatsApp library stored from history, remembered for next time.
fn poll_meta(ctx: &Ctx, chat_id: &str, poll_id: &str) -> Option<(Vec<u8>, String, Vec<String>)> {
    if let Some(meta) = ctx.db().poll(chat_id, poll_id) {
        // History stored your own polls as "me"; the library knows which address made them.
        if meta.1 == "me" {
            if let Some((_, sender)) = library_secret(&ctx.data_dir, poll_id) {
                return Some((meta.0, sender, meta.2));
            }
        }
        return Some(meta);
    }
    let (secret, sender) = library_secret(&ctx.data_dir, poll_id)?;
    let db = ctx.db();
    db.set_poll(chat_id, poll_id, &secret, &sender);
    Some((secret, sender, db.poll_options(chat_id, poll_id)))
}

/// (secret, sender) from whatsapp-rust's own message-secret table.
fn library_secret(data_dir: &std::path::Path, msg_id: &str) -> Option<(Vec<u8>, String)> {
    let db = rusqlite::Connection::open_with_flags(data_dir.join("whatsapp.db"), rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY).ok()?;
    db.query_row("SELECT secret, sender FROM msg_secrets WHERE msg_id = ?1 AND length(secret) = 32 LIMIT 1", [msg_id], |r| {
        Ok((r.get::<_, Vec<u8>>(0)?, r.get::<_, String>(1)?))
    })
    .ok()
    .map(|(secret, sender)| (secret, sender.split(':').next().unwrap_or(&sender).to_string()))
}

/// The vote message, like WhatsApp builds it. Not `client.polls().vote()`: for polls you
/// made under your LID it compares your phone number with the LID, marks the poll as
/// someone else's (`from_me: false`), and your phone can't match the vote to the poll.
async fn send_vote(
    ctx: &Ctx,
    client: &Arc<Client>,
    chat_id: &str,
    poll_id: &str,
    creator: &Jid,
    secret: &[u8],
    options: &[String],
) -> Result<(), String> {
    use whatsapp_rust::wacore::poll;
    let (pn, lid) = (client.pn().map(|j| j.to_non_ad()), client.lid().map(|j| j.to_non_ad()));
    let mine = |j: &Jid| [&pn, &lid].into_iter().flatten().any(|m| m.user == j.user);
    let from_me = mine(creator);
    // Vote under the same address family the poll was made in.
    let voter = if creator.server == Server::Lid { lid.clone().or(pn.clone()) } else { pn.clone().or(lid.clone()) }.ok_or("not logged in")?;

    // 1:1: the chat in the poll's address family (their LID for a LID poll).
    let group = chat_id.ends_with("@g.us");
    let chat_jid: Jid = if group {
        chat_id.parse().map_err(|e| format!("{e}"))?
    } else if !from_me {
        creator.clone()
    } else {
        let family = if creator.server == Server::Lid { "@lid" } else { "@s.whatsapp.net" };
        let jids = ctx.db().chat_jids(chat_id);
        jids.iter().find(|j| j.ends_with(family)).unwrap_or(&jids[0]).parse().map_err(|e| format!("{e}"))?
    };

    let hashes: Vec<Vec<u8>> = options.iter().map(|o| poll::compute_option_hash(o).to_vec()).collect();
    let (payload, iv) = poll::encrypt_poll_vote_with_secret(&hashes, secret, poll_id, &creator.to_non_ad_string(), &voter.to_string())
        .map_err(|e| e.to_string())?;
    let update = {
        let mut update = wa::message::PollUpdateMessage::default();
        update.poll_creation_message_key = MessageField::some({
            let mut key = wa::MessageKey::default();
            key.remote_jid = Some(chat_jid.to_string());
            key.from_me = Some(from_me);
            key.id = Some(poll_id.to_string());
            key.participant = group.then(|| creator.to_string());
            key
        });
        update.vote = MessageField::some({
            let mut vote = wa::message::PollEncValue::default();
            vote.enc_payload = Some(payload);
            vote.enc_iv = Some(iv.to_vec());
            vote
        });
        update.sender_timestamp_ms = Some(whatsapp_rust::wacore::time::now_millis());
        update
    };
    let message = {
        let mut message = wa::Message::default();
        message.poll_update_message = MessageField::some(update);
        message
    };
    info!("vote key: chat {chat_jid}, creator {creator}, voter {voter}, from me {from_me}");
    client.send_message(chat_jid, message).await.map(|_| ()).map_err(|e| e.to_string())
}

// â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€ New chats â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

/// Opens the chat with a phone number, creating it if you've never messaged them.
async fn open_number(ctx: &Ctx, client: &Arc<Client>, phone: &str) {
    if let Some(chat_id) = resolve_number(ctx, client, phone).await {
        ctx.send(Out::Opened { chat_id });
    }
}

/// The 1:1 chat for a phone number, made if the number is on WhatsApp and there isn't one
/// yet. None (after a notice) when it isn't a number, isn't on WhatsApp, or can't be checked.
async fn resolve_number(ctx: &Ctx, client: &Arc<Client>, phone: &str) -> Option<String> {
    let digits: String = phone.chars().filter(char::is_ascii_digit).collect();
    if digits.len() < 6 {
        toast(ctx, false, "toast.notAPhoneNumber", &[("phone", &phone)]);
        return None;
    }
    let pn = format!("{digits}@s.whatsapp.net");
    let existing = ctx.db().canonical(&pn);
    if ctx.db().chat(&existing).is_some() {
        // A chat with no messages isn't in the app's list yet: it gets it before it's told to open it.
        send_chat(ctx, &existing);
        return Some(existing);
    }
    let jid = pn.parse::<Jid>().ok()?;
    let found = match client.contacts().is_on_whatsapp(std::slice::from_ref(&jid)).await {
        Ok(results) => results.into_iter().find(|r| r.is_registered),
        Err(e) => {
            warn!("is_on_whatsapp {digits} failed: {e}");
            toast(ctx, false, "toast.numberCheckFailed", &[]);
            return None;
        }
    };
    let Some(found) = found else {
        toast(ctx, false, "toast.notOnWhatsApp", &[("phone", &phone)]);
        return None;
    };
    let chat_id = {
        let db = ctx.db();
        // Known by their LID already (a group, say)? Use that chat.
        let lid_chat = found.lid.as_ref().map(|l| db.canonical(&l.to_non_ad_string())).filter(|id| db.chat(id).is_some());
        let chat_id = lid_chat.unwrap_or(pn.clone());
        if let Some(lid) = &found.lid {
            db.add_alias(&lid.to_non_ad_string(), &chat_id);
        }
        db.ensure_chat(&chat_id, false);
        chat_id
    };
    let _ = ctx.avatars.send(avatars::Request { chat_id: chat_id.clone(), force: false });
    send_chat(ctx, &chat_id);
    Some(chat_id)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn contact_resync_transitions_preserve_requests_without_an_extra_initial_run() {
        let initial = contact_resync_requested(0);
        assert_eq!(initial, CONTACT_RESYNC_RUNNING | CONTACT_RESYNC_REQUESTED);
        let running = contact_resync_begin(initial);
        assert_eq!(running, CONTACT_RESYNC_RUNNING);
        assert_eq!(running & CONTACT_RESYNC_REQUESTED, 0);
        assert_eq!(contact_resync_finished(running), 0, "the initial request causes one run");

        let during_await = contact_resync_requested(running);
        assert_eq!(contact_resync_finished(during_await), CONTACT_RESYNC_RUNNING);
        assert_ne!(during_await & CONTACT_RESYNC_REQUESTED, 0, "the worker must run again");
        let next_run = contact_resync_begin(CONTACT_RESYNC_RUNNING);
        assert_eq!(contact_resync_finished(next_run), 0);

        let previous = 0;
        let after_exit = contact_resync_requested(previous);
        assert_eq!(after_exit, CONTACT_RESYNC_RUNNING | CONTACT_RESYNC_REQUESTED);
        assert_eq!(previous & CONTACT_RESYNC_RUNNING, 0, "a request after exit starts a new worker");
    }

    #[test]
    fn history_absent_pushnames_are_not_name_states() {
        assert_eq!(history_push_name(""), None);
        assert_eq!(history_push_name("-"), None);
        assert_eq!(history_push_name("Maya"), Some("Maya"));
    }

    #[test]
    fn history_namespace_validation_normalizes_c_us() {
        assert!(has_jid_namespace("5511999990120@c.us", "@s.whatsapp.net"));
        assert!(has_jid_namespace("5511999990120@s.whatsapp.net", "@s.whatsapp.net"));
        assert!(!has_jid_namespace("100000000000120@lid", "@s.whatsapp.net"));
        assert!(!has_jid_namespace("not a JID", "@s.whatsapp.net"));
    }

    fn policy(photos: DownloadWhen, videos: DownloadWhen, metered: bool) -> Downloads {
        Downloads { photos, videos, audio: DownloadWhen::Open, documents: DownloadWhen::Open, metered }
    }

    #[test]
    fn automatic_follows_each_kind() {
        let p = policy(DownloadWhen::Always, DownloadWhen::Open, false);
        assert!(p.automatic("image", 1_000));
        assert!(p.automatic("sticker", 1_000));
        assert!(!p.automatic("video", 1_000));
        assert!(!p.automatic("document", 1_000));
    }

    #[test]
    fn automatic_pauses_on_a_metered_connection() {
        let p = policy(DownloadWhen::Always, DownloadWhen::Always, true);
        assert!(!p.automatic("image", 1_000));
        assert!(!p.automatic("video", 1_000));
    }

    #[test]
    fn automatic_stops_at_the_size_limit() {
        let p = policy(DownloadWhen::Always, DownloadWhen::Always, false);
        assert!(p.automatic("video", AUTOMATIC_LIMIT));
        assert!(!p.automatic("video", AUTOMATIC_LIMIT + 1));
    }

    fn test_key(chat_id: &str, id: &str, from_me: bool) -> wa::MessageKey {
        let mut key = wa::MessageKey::default();
        key.remote_jid = Some(chat_id.to_string());
        key.from_me = Some(from_me);
        key.id = Some(id.to_string());
        key
    }

    fn live_pin_message(chat_id: &str, parent_id: &str, sender_timestamp_ms: Option<i64>) -> wa::Message {
        let mut pin = wa::message::PinInChatMessage::default();
        pin.r#type = Some(wa::message::pin_in_chat_message::Type::PIN_FOR_ALL);
        pin.key = MessageField::some(test_key(chat_id, parent_id, false));
        pin.sender_timestamp_ms = sender_timestamp_ms;
        let mut message = wa::Message::default();
        message.pin_in_chat_message = MessageField::some(pin);
        message.message_context_info = MessageField::some({
            let mut context = wa::MessageContextInfo::default();
            context.message_add_on_duration_in_secs = Some(604_800);
            context
        });
        message
    }

    fn history_live_pin(chat_id: &str, parent_id: &str, event_id: &str, at_ms: i64) -> wa::Conversation {
        let mut wmi = wa::WebMessageInfo::default();
        wmi.key = MessageField::some(test_key(chat_id, event_id, true));
        wmi.message = MessageField::some(live_pin_message(chat_id, parent_id, Some(at_ms)));
        wmi.message_timestamp = Some((at_ms / 1000).max(0) as u64);
        let mut history = wa::HistorySyncMsg::default();
        history.message = MessageField::some(wmi);
        let mut conversation = wa::Conversation::default();
        conversation.id = chat_id.to_string();
        conversation.messages = vec![history];
        conversation
    }

    fn parent_message(id: &str, sender: &str, ts: i64) -> StoredMessage {
        StoredMessage {
            id: id.to_string(),
            from_me: false,
            sender: sender.to_string(),
            push_name: String::new(),
            ts,
            kind: "text".into(),
            text: "the parent".into(),
            file_name: String::new(),
            status: 0,
        }
    }

    fn history_pin(chat_id: &str, parent_id: &str, event_id: &str, at_ms: i64) -> wa::Conversation {
        let key = |id: &str, from_me: bool| {
            let mut key = wa::MessageKey::default();
            key.remote_jid = Some(chat_id.to_string());
            key.from_me = Some(from_me);
            key.id = Some(id.to_string());
            key
        };
        let mut pin = wa::PinInChat::default();
        pin.r#type = Some(wa::pin_in_chat::Type::PIN_FOR_ALL);
        pin.key = MessageField::some(key(event_id, true));
        pin.sender_timestamp_ms = Some(at_ms);
        pin.message_add_on_context_info = MessageField::some({
            let mut context = wa::MessageAddOnContextInfo::default();
            context.message_add_on_duration_in_secs = Some(604_800);
            context
        });
        let mut wmi = wa::WebMessageInfo::default();
        wmi.key = MessageField::some(key(parent_id, false));
        wmi.pin_in_chat = MessageField::some(pin);
        let mut history = wa::HistorySyncMsg::default();
        history.message = MessageField::some(wmi);
        let mut conversation = wa::Conversation::default();
        conversation.id = chat_id.to_string();
        conversation.messages = vec![history];
        conversation
    }

    fn history_text(envelope_id: &str, key_remote_id: &str, id: &str, ts: i64) -> wa::Conversation {
        let mut wmi = wa::WebMessageInfo::default();
        wmi.key = MessageField::some(test_key(key_remote_id, id, false));
        wmi.message_timestamp = Some(ts.max(0) as u64);
        let mut message = wa::Message::default();
        message.conversation = Some("hello".into());
        wmi.message = MessageField::some(message);
        let mut history = wa::HistorySyncMsg::default();
        history.message = MessageField::some(wmi);
        let mut conversation = wa::Conversation::default();
        conversation.id = envelope_id.to_string();
        conversation.messages = vec![history];
        conversation
    }

    fn history_sticker(chat_id: &str, id: &str, from_me: bool, ts: i64) -> wa::Conversation {
        let mut sticker = wa::message::StickerMessage::default();
        sticker.direct_path = Some(format!("/cdn/{id}").into());
        sticker.media_key = Some(vec![9; 32]);
        sticker.file_sha256 = Some(vec![7; 32]);
        sticker.file_enc_sha256 = Some(vec![8; 32]);
        sticker.file_length = Some(123);
        sticker.mimetype = Some("image/webp".into());
        sticker.width = Some(512);
        sticker.height = Some(512);
        sticker.is_animated = Some(true);
        sticker.sticker_sent_ts = Some(ts.saturating_mul(1000) + 500);
        sticker.emojis = Some("😀".into());
        let mut message = wa::Message::default();
        message.sticker_message = MessageField::some(sticker);
        let mut wmi = wa::WebMessageInfo::default();
        wmi.key = MessageField::some(test_key(chat_id, id, from_me));
        wmi.message_timestamp = Some(ts.max(0) as u64);
        wmi.message = MessageField::some(message);
        let mut history = wa::HistorySyncMsg::default();
        history.message = MessageField::some(wmi);
        let mut conversation = wa::Conversation::default();
        conversation.id = chat_id.to_string();
        conversation.messages = vec![history];
        conversation
    }

    #[test]
    fn history_own_stickers_update_recents_only_when_the_row_is_new() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat_id = "5511999990120@s.whatsapp.net";
        let mut upgraded = Vec::new();
        let own = history_sticker(chat_id, "OWN-1", true, 100);
        let first = ingest_conversation(&db, &own, &mut upgraded)
            .expect("valid own sticker")
            .expect("visible conversation");
        assert!(first.stickers_changed);
        let recents = db.recent_stickers(32);
        assert_eq!(recents.len(), 1);
        assert_eq!(recents[0].message_id, "OWN-1");
        assert_eq!(
            recents[0].ts, 100_500,
            "stickerSentTs wins over the envelope timestamp"
        );
        assert_eq!(recents[0].weight, Some(1.0));
        assert!(recents[0].animated);
        assert_eq!(recents[0].emojis, ["😀"]);

        let replay = ingest_conversation(&db, &own, &mut upgraded)
            .expect("valid replay")
            .expect("visible conversation");
        assert!(
            !replay.stickers_changed,
            "a duplicate history row has no recent side effect"
        );
        assert_eq!(db.recent_stickers(32)[0].weight, Some(1.0));

        let theirs = history_sticker(chat_id, "THEIRS", false, 200);
        let other = ingest_conversation(&db, &theirs, &mut upgraded)
            .expect("valid incoming sticker")
            .expect("visible conversation");
        assert!(!other.stickers_changed);
        assert_eq!(db.recent_stickers(32).len(), 1);

        let reuse = history_sticker(chat_id, "OWN-2", true, 300);
        let reused = ingest_conversation(&db, &reuse, &mut upgraded)
            .expect("valid reused sticker")
            .expect("visible conversation");
        assert!(reused.stickers_changed);
        let recents = db.recent_stickers(32);
        assert_eq!(recents.len(), 1);
        assert_eq!(recents[0].message_id, "OWN-1");
        assert_eq!(recents[0].ts, 300_500);
        assert_eq!(recents[0].weight, Some(2.0));

        let older = history_sticker(chat_id, "OWN-0", true, 50);
        let _ = ingest_conversation(&db, &older, &mut upgraded)
            .expect("valid older discovery")
            .expect("visible conversation");
        let recents = db.recent_stickers(32);
        assert_eq!(recents.len(), 1);
        assert_eq!(recents[0].message_id, "OWN-1");
        assert_eq!(recents[0].ts, 300_500, "an older arrival is not a newer reuse");
        assert_eq!(recents[0].weight, Some(2.0), "catch-up never inflates weight in arrival order");
    }

    #[test]
    fn history_recents_survive_a_kept_message_whose_media_arrives_later() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat_id = "5511999990121@s.whatsapp.net";
        db.ensure_chat(chat_id, false);
        let mut old = parent_message("OLD", chat_id, 50);
        old.from_me = true;
        old.kind = "sticker".into();
        db.insert_message(chat_id, &old); // schema v3 kept the message but dropped its media

        let mut upgraded = Vec::new();
        let newer = history_sticker(chat_id, "NEW", true, 100);
        let first = ingest_conversation(&db, &newer, &mut upgraded)
            .expect("valid newer sticker")
            .expect("visible conversation");
        assert!(
            first.stickers_changed,
            "one media-less old row must not abort the whole backfill"
        );
        let recents = db.recent_stickers(32);
        assert_eq!(recents.len(), 1);
        assert_eq!(recents[0].message_id, "NEW");
        assert_eq!(recents[0].weight, Some(1.0));

        let mut late = history_sticker(chat_id, "OLD", true, 50);
        let envelope = late.messages[0]
            .message
            .as_option_mut()
            .expect("the late history row");
        let sticker = envelope
            .message
            .as_option_mut()
            .and_then(|message| message.sticker_message.as_option_mut())
            .expect("the late sticker");
        sticker.file_sha256 = Some(vec![8; 32]);
        sticker.file_enc_sha256 = Some(vec![10; 32]);
        let healed = ingest_conversation(&db, &late, &mut upgraded)
            .expect("valid late media")
            .expect("visible conversation");
        assert!(
            healed.stickers_changed,
            "the first media row for a kept message is a recent send"
        );
        let recents = db.recent_stickers(32);
        assert_eq!(recents.len(), 2);
        assert!(
            recents
                .iter()
                .any(|sticker| sticker.message_id == "OLD" && sticker.weight == Some(1.0))
        );
        assert!(
            recents
                .iter()
                .any(|sticker| sticker.message_id == "NEW" && sticker.weight == Some(1.0)),
            "late history must not decay a newer entry in arrival order"
        );
        assert_eq!(recents[0].message_id, "NEW", "equal catch-up weights leave timestamp order");

        let replay = ingest_conversation(&db, &late, &mut upgraded)
            .expect("valid replay")
            .expect("visible conversation");
        assert!(!replay.stickers_changed);
        assert_eq!(
            db.recent_stickers(32)
                .iter()
                .find(|sticker| sticker.message_id == "OLD")
                .unwrap()
                .weight,
            Some(1.0)
        );
    }

    #[test]
    fn history_sentinel_pushname_is_not_cached_as_a_name() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat_id = "5511999990119@s.whatsapp.net";
        let mut conversation = history_text(chat_id, chat_id, "M1", 100);
        conversation.messages[0]
            .message
            .as_option_mut()
            .expect("the history row")
            .push_name = Some("-".into());
        let mut upgraded = Vec::new();

        ingest_conversation(&db, &conversation, &mut upgraded).expect("valid history conversation");

        let stored = db.message(chat_id, "M1").expect("the stored history row");
        assert_eq!(stored.push_name, "", "the absent sentinel is not a cached fallback");
        assert_ne!(db.person_name(chat_id, &stored.push_name), "-");
    }

    #[test]
    fn history_accepts_c_us_envelope_and_aliases() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let pn = "5511999990120@c.us";
        let lid = "100000000000120@lid";
        let mut conversation = history_text(pn, pn, "M1", 100);
        conversation.pn_jid = Some(pn.into());
        conversation.lid_jid = Some(lid.into());
        let mut upgraded = Vec::new();

        ingest_conversation(&db, &conversation, &mut upgraded).expect("valid normalized history aliases");

        let canonical = db.canonical(pn);
        assert_eq!(db.canonical(lid), canonical);
        assert!(db.message(&canonical, "M1").is_some());
    }

    #[test]
    fn history_rejects_distinct_phone_aliases_across_c_us_and_standard_form() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat_pn = "5511999990121@c.us";
        let other_pn = "5511999990122@s.whatsapp.net";
        let lid = "100000000000121@lid";
        db.add_alias(lid, chat_pn);
        let mut conversation = history_text(chat_pn, chat_pn, "M1", 100);
        conversation.pn_jid = Some(other_pn.into());
        conversation.lid_jid = Some(lid.into());
        let mut upgraded = Vec::new();

        let error = match ingest_conversation(&db, &conversation, &mut upgraded) {
            Ok(_) => panic!("two different phone identities cannot be aliases"),
            Err(error) => error,
        };
        assert!(error.contains("same-namespace alias"), "{error}");
    }

    fn history_system_notice(chat_id: &str, id: &str, ts: i64) -> wa::Conversation {
        let mut wmi = wa::WebMessageInfo::default();
        wmi.key = MessageField::some(test_key(chat_id, id, false));
        wmi.message_timestamp = Some(ts.max(0) as u64);
        wmi.message_stub_type = Some(wa::web_message_info::StubType::GROUP_CHANGE_SUBJECT);
        wmi.message_stub_parameters = vec!["New name".into()];
        let mut history = wa::HistorySyncMsg::default();
        history.message = MessageField::some(wmi);
        let mut conversation = wa::Conversation::default();
        conversation.id = chat_id.to_string();
        conversation.messages = vec![history];
        conversation
    }

    #[test]
    fn history_pin_resolves_the_outer_parent_not_the_nested_event() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat_id = "5511999990001@s.whatsapp.net";
        let parent_id = "PARENT_MESSAGE";
        let event_id = "PIN_EVENT";
        db.ensure_chat(chat_id, false);
        db.insert_message(
            chat_id,
            &StoredMessage {
                id: parent_id.to_string(),
                from_me: false,
                sender: chat_id.to_string(),
                push_name: String::new(),
                ts: 1_700_000_000,
                kind: "text".into(),
                text: "the parent".into(),
                file_name: String::new(),
                status: 0,
            },
        );
        let mut upgraded = Vec::new();
        let _ = ingest_conversation(
            &db,
            &history_pin(chat_id, parent_id, event_id, store::unix_now() * 1000),
            &mut upgraded,
        ).expect("valid history conversation");

        let pins = db.pins(chat_id);
        assert_eq!(pins.len(), 1);
        assert_eq!(pins[0].id, parent_id, "the pin must point at the parent, not its event");
        assert_eq!(pins[0].ts, 1_700_000_000);
        assert_eq!(pins[0].preview.text, "the parent");
    }

    #[test]
    fn live_pin_control_keeps_its_target_key() {
        let mut pin = wa::message::PinInChatMessage::default();
        pin.r#type = Some(wa::message::pin_in_chat_message::Type::PIN_FOR_ALL);
        pin.key = MessageField::some({
            let mut key = wa::MessageKey::default();
            key.remote_jid = Some("5511999990001@s.whatsapp.net".into());
            key.from_me = Some(false);
            key.id = Some("PARENT_MESSAGE".into());
            key
        });
        pin.sender_timestamp_ms = Some(1_700_000_000_000);
        let mut message = wa::Message::default();
        message.pin_in_chat_message = MessageField::some(pin);
        message.message_context_info = MessageField::some({
            let mut context = wa::MessageContextInfo::default();
            context.message_add_on_duration_in_secs = Some(604_800);
            context
        });

        let Some(extract::Control::Pin(control)) = extract::control(&message) else {
            panic!("a live pin must remain a pin control");
        };
        assert_eq!(control.parent.id, "PARENT_MESSAGE");
        assert!(control.pinned);
        assert_eq!(control.duration, Some(604_800));
        assert_eq!(control.sender_timestamp_ms, 1_700_000_000_000);
    }

    #[test]
    fn live_envelope_supplies_missing_timestamp_and_group_author() {
        let message = live_pin_message("120363000000000001@g.us", "PARENT_MESSAGE", None);
        let mut control = extract::control(&message).expect("a live pin control");
        fill_pin_envelope(&mut control, true, "100000000000001@lid", 1_700_000_000_123);
        let extract::Control::Pin(pin) = control else { panic!("the control remains a pin") };
        assert_eq!(pin.sender_timestamp_ms, 0);
        assert_eq!(pin.server_timestamp_ms, 1_700_000_000_123);
        assert_eq!(pin.parent.participant, "100000000000001@lid");
    }

    #[test]
    fn history_live_pin_uses_nested_parent_and_outer_event() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat_id = "5511999990002@s.whatsapp.net";
        db.ensure_chat(chat_id, false);
        db.insert_message(chat_id, &parent_message("PARENT_MESSAGE", chat_id, 123));
        let mut upgraded = Vec::new();
        let _ = ingest_conversation(
            &db,
            &history_live_pin(chat_id, "PARENT_MESSAGE", "PIN_EVENT", store::unix_now() * 1000),
            &mut upgraded,
        ).expect("valid history conversation");
        let pins = db.pins(chat_id);
        assert_eq!(pins.len(), 1);
        assert_eq!(pins[0].id, "PARENT_MESSAGE");
    }

    #[test]
    fn dual_history_pin_fields_do_not_apply_opposite_key_roles() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat_id = "5511999990003@s.whatsapp.net";
        db.ensure_chat(chat_id, false);
        db.insert_message(chat_id, &parent_message("PARENT_MESSAGE", chat_id, 123));
        db.insert_message(chat_id, &parent_message("OTHER_PARENT", chat_id, 124));
        let mut conversation = history_pin(chat_id, "PARENT_MESSAGE", "PIN_EVENT", store::unix_now() * 1000);
        conversation.messages[0]
            .message
            .as_option_mut()
            .expect("the history row")
            .message = MessageField::some(live_pin_message(chat_id, "OTHER_PARENT", Some(store::unix_now() * 1000)));
        let mut upgraded = Vec::new();
        let _ = ingest_conversation(&db, &conversation, &mut upgraded).expect("valid history conversation");
        let pins = db.pins(chat_id);
        assert_eq!(pins.len(), 1, "the live-shaped field must not add a second parent");
        assert_eq!(pins[0].id, "PARENT_MESSAGE");
    }

    #[test]
    fn history_addon_uses_the_outer_participant_for_a_group_parent() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let group = "120363000000000002@g.us";
        let author = "100000000000002@lid";
        db.ensure_chat(group, true);
        db.insert_message(group, &parent_message("PARENT_MESSAGE", author, 123));
        let mut conversation = history_pin(group, "PARENT_MESSAGE", "PIN_EVENT", store::unix_now() * 1000);
        conversation.messages[0]
            .message
            .as_option_mut()
            .expect("the history row")
            .participant = Some(author.to_string());
        let mut upgraded = Vec::new();
        let _ = ingest_conversation(&db, &conversation, &mut upgraded).expect("valid history conversation");
        let pins = db.pins(group);
        assert_eq!(pins.len(), 1);
        assert_eq!(pins[0].id, "PARENT_MESSAGE");
    }

    #[test]
    fn history_addon_falls_back_to_the_row_timestamp() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat_id = "5511999990004@s.whatsapp.net";
        db.ensure_chat(chat_id, false);
        db.insert_message(chat_id, &parent_message("PARENT_MESSAGE", chat_id, 123));
        let now = store::unix_now();
        let mut conversation = history_pin(chat_id, "PARENT_MESSAGE", "PIN_EVENT", now * 1000);
        {
            let wmi = conversation.messages[0].message.as_option_mut().expect("the history row");
            wmi.message_timestamp = Some((now - 10) as u64);
            let pin = wmi.pin_in_chat.as_option_mut().expect("the history pin");
            pin.sender_timestamp_ms = None;
            pin.server_timestamp_ms = None;
            pin.message_add_on_context_info
                .as_option_mut()
                .expect("the pin duration")
                .message_add_on_duration_in_secs = Some(1);
        }
        let mut upgraded = Vec::new();
        let _ = ingest_conversation(&db, &conversation, &mut upgraded).expect("valid history conversation");

        assert!(db.pins(chat_id).is_empty(), "the row time must make this one-second pin expire");
        assert!(db.expire_pins(now).contains(&chat_id.to_string()));
    }

    fn history_context() -> (Ctx, mpsc::UnboundedReceiver<Out>) {
        let (tx, rx) = mpsc::unbounded_channel();
        let (avatar_tx, _avatar_rx) = mpsc::unbounded_channel();
        let (media_tx, _media_rx) = mpsc::unbounded_channel();
        let store = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        (
            Ctx {
                tx,
                db: Arc::new(Mutex::new(store)),
                data_dir: PathBuf::from("."),
                chats_dirty: Arc::new(Notify::new()),
                history_requests: Arc::default(),
                history_policy: Arc::default(),
        connection_events: Arc::default(),
                avatars: avatar_tx,
                media: media_tx,
                backfill: Arc::default(),
                backfill_gate: Arc::default(),
                calls: Arc::default(),
                calls_dirty: Arc::new(Notify::new()),
                statuses_dirty: Arc::new(Notify::new()),
                sync: Arc::new(Mutex::new(FirstSync::default())),
                downloads: Arc::default(),
                quit: Arc::new(Notify::new()),
            },
            rx,
        )
    }

    fn owned_request(
        ctx: &Ctx,
        request_id: &str,
        session_id: &str,
        chat_id: &str,
        anchor_id: &str,
        ts: i64,
        kind: HistoryKind,
    ) -> Pending {
        let is_group = chat_id.ends_with("@g.us");
        ctx.db().ensure_chat(chat_id, is_group);
        let sender = if is_group { "100000000000009@lid" } else { chat_id };
        ctx.db().insert_message(chat_id, &parent_message(anchor_id, sender, ts));
        let anchor = anchor_from_stored(chat_id, &ctx.db().message(chat_id, anchor_id).expect("the anchor"));
        let mut pending = local_pending(
            ctx,
            chat_id.to_string(),
            request_id.to_string(),
            7,
            kind,
            anchor,
            50,
        );
        pending.session_id = Some(session_id.to_string());
        pending.timeout = Duration::from_secs(60);
        pending
    }

    fn conversation(chat_id: &str, message_count: usize) -> ConversationReceipt {
        ConversationReceipt {
            wire_id: chat_id.to_string(),
            chat_id: chat_id.to_string(),
            hidden: false,
            valid: true,
            message_count,
        }
    }

    fn response(chat_id: &str, message_count: usize) -> HistoryResponse {
        HistoryResponse { conversations: vec![conversation(chat_id, message_count)], anchors: HashMap::new() }
    }

    fn anchor_response(pending: &Pending, message_count: usize) -> HistoryResponse {
        let mut response = response(&pending.chat_id, message_count);
        response.anchors.insert(pending.chat_id.clone(), vec![pending.anchor.clone()]);
        response
    }

    fn next_page(rx: &mut mpsc::UnboundedReceiver<Out>) -> Out {
        rx.try_recv().expect("one owned history page")
    }

    fn flag_for(pending: &Pending) -> String {
        start_flag(&pending.chat_id, &pending.address_generation, &pending.anchor)
    }

    #[test]
    fn unrelated_same_chat_chunk_does_not_complete_or_set_start() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990010@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-a", "session-a", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));

        answer_history_requests(&ctx, None, &response(chat, 1), Some("another-session"));

        assert!(ctx.history().pending.contains_key("request-a"));
        assert!(rx.try_recv().is_err(), "an unrelated chunk emitted no owned page");
        assert!(!ctx.db().flag(&flag_for(&pending)));
    }

    #[test]
    fn matching_session_with_wrong_chat_fails_without_setting_start() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990011@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-b", "session-b", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));

        answer_history_requests(&ctx, None, &response("5511999990099@s.whatsapp.net", 1), Some("session-b"));

        let Out::HistoryPage { request_id, state, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(request_id, "request-b");
        assert_eq!(state, "failed");
        assert!(!ctx.history().pending.contains_key("request-b"));
        assert!(!ctx.db().flag(&flag_for(&pending)));
    }

    #[test]
    fn alias_learned_during_ingest_invalidates_the_old_address_generation() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990012@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-c", "session-c", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));
        ctx.db().add_alias("100000000000012@lid", chat);

        answer_history_requests(&ctx, None, &response(chat, 1), Some("session-c"));

        let Out::HistoryPage { state, reason, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "failed");
        assert!(reason.is_some_and(|reason| reason.contains("generation")));
        assert!(!ctx.db().flag(&flag_for(&pending)));
    }

    #[test]
    fn conflicting_response_anchor_fails_closed() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990013@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-d", "session-d", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));
        let mut answer = response(chat, 1);
        answer.anchors.insert(chat.to_string(), vec![HistoryAnchor {
            remote_jid: chat.to_string(),
            from_me: false,
            id: "NEWER-ANCHOR".into(),
            participant: String::new(),
            ts: 101,
        }]);

        answer_history_requests(&ctx, None, &answer, Some("session-d"));

        let Out::HistoryPage { state, reason, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "failed");
        assert!(reason.is_some_and(|reason| reason.contains("anchor")));
        assert!(!ctx.db().flag(&flag_for(&pending)));
    }

    #[test]
    fn request_ids_do_not_overwrite_each_other() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990014@s.whatsapp.net";
        let first = owned_request(&ctx, "request-e1", "session-e1", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        let second = owned_request(&ctx, "request-e2", "session-e2", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, first.clone()));
        assert!(register_pending(&ctx, second));

        answer_history_requests(&ctx, None, &anchor_response(&first, 1), Some("session-e1"));

        let Out::HistoryPage { request_id, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(request_id, "request-e1");
        let registry = ctx.history();
        assert!(!registry.pending.contains_key("request-e1"));
        assert!(registry.pending.contains_key("request-e2"), "the other view's request remains owned");
    }

    #[test]
    fn media_answer_is_store_only() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990015@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-f", "session-f", chat, "ANCHOR", 100, HistoryKind::MediaBackfill);
        assert!(register_pending(&ctx, pending.clone()));

        answer_history_requests(&ctx, None, &anchor_response(&pending, 1), Some("session-f"));

        let Out::HistoryPage { insertion, messages, state, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(insertion, "storeOnly");
        assert!(messages.is_empty());
        assert_eq!(state, "succeeded");
    }

    #[test]
    fn empty_bundle_is_retryable_and_never_sets_start() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990021@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-empty", "session-empty", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));

        answer_history_requests(&ctx, None, &HistoryResponse::default(), Some("session-empty"));

        let Out::HistoryPage { state, complete, messages, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "failed");
        assert!(!complete);
        assert!(messages.is_empty());
        assert!(!ctx.db().flag(&flag_for(&pending)));
    }

    #[test]
    fn multi_chat_bundle_is_store_only_even_when_it_contains_the_requested_chat() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990022@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-bundle", "session-bundle", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));
        let answer = HistoryResponse {
            conversations: vec![conversation(chat, 1), conversation("5511999990099@s.whatsapp.net", 1)],
            anchors: HashMap::new(),
        };

        answer_history_requests(&ctx, None, &answer, Some("session-bundle"));

        let Out::HistoryPage { state, complete, messages, reason, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "failed");
        assert!(!complete);
        assert!(messages.is_empty());
        assert!(reason.is_some_and(|reason| reason.contains("multiple conversations")));
        assert!(!ctx.db().flag(&flag_for(&pending)));
    }

    #[test]
    fn hidden_or_invalid_single_conversation_fails_closed() {
        for (request_id, hidden) in [("request-hidden", true), ("request-invalid", false)] {
            let (ctx, mut rx) = history_context();
            let chat = "5511999990023@s.whatsapp.net";
            let pending = owned_request(&ctx, request_id, "session-shared", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
            assert!(register_pending(&ctx, pending.clone()));
            let mut received = conversation(chat, 1);
            received.hidden = hidden;
            received.valid = false;
            let answer = HistoryResponse { conversations: vec![received], anchors: HashMap::new() };

            answer_history_requests(&ctx, None, &answer, Some("session-shared"));

            let Out::HistoryPage { state, complete, .. } = next_page(&mut rx) else { panic!("a history page") };
            assert_eq!(state, "failed");
            assert!(!complete);
            assert!(!ctx.db().flag(&flag_for(&pending)));
        }
    }

    #[test]
    fn anchor_only_answer_completes_only_its_full_anchor() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990024@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-valid-empty", "session-valid-empty", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));

        answer_history_requests(&ctx, None, &anchor_response(&pending, 1), Some("session-valid-empty"));

        let Out::HistoryPage { state, complete, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "empty");
        assert!(complete);
        assert!(ctx.db().flag(&flag_for(&pending)));
        assert!(!finish_pending(&ctx, None, "request-valid-empty", Some("session-valid-empty"), Vec::new(), false, false, "empty", None));
        assert!(rx.try_recv().is_err(), "a late duplicate cannot emit a second terminal page");
    }

    #[test]
    fn failed_boundary_write_is_not_reported_as_completion() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990049@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-flag-failure", "session-flag-failure", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));
        ctx.db().make_flags_read_only_for_test();

        answer_history_requests(&ctx, None, &anchor_response(&pending, 1), Some("session-flag-failure"));

        let Out::HistoryPage { state, complete, reason, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "failed");
        assert!(!complete);
        assert!(reason.is_some_and(|reason| reason.contains("could not record the history boundary")));
        assert!(!ctx.db().flag(&flag_for(&pending)));
    }

    #[test]
    fn zero_message_answer_is_incomplete_without_anchor_proof() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990032@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-no-proof", "session-no-proof", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));

        answer_history_requests(&ctx, None, &response(chat, 0), Some("session-no-proof"));

        let Out::HistoryPage { state, complete, reason, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "empty");
        assert!(!complete);
        assert!(reason.is_some_and(|reason| reason.contains("no message-anchor proof")));
        assert!(!ctx.db().flag(&flag_for(&pending)));
    }

    #[test]
    fn stale_connection_claim_retires_without_setting_start() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990033@s.whatsapp.net";
        let mut pending = owned_request(&ctx, "request-stale", "session-stale", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        pending.connection_generation = 99;
        assert!(register_pending(&ctx, pending.clone()));

        answer_history_requests(&ctx, None, &anchor_response(&pending, 1), Some("session-stale"));

        let Out::HistoryPage { state, complete, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "retired");
        assert!(!complete);
        assert!(!ctx.db().flag(&flag_for(&pending)));
        assert!(!ctx.history().pending.contains_key("request-stale"));
    }

    #[test]
    fn same_second_response_rows_use_stored_rowid_order() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990034@s.whatsapp.net";
        ctx.db().ensure_chat(chat, false);
        ctx.db().insert_message(chat, &parent_message("OLD", chat, 100));
        ctx.db().insert_message(chat, &parent_message("ANCHOR", chat, 100));
        let pending = owned_request(&ctx, "request-rowid-old", "session-rowid-old", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));
        let mut answer = anchor_response(&pending, 2);
        answer.anchors.get_mut(chat).unwrap().push(HistoryAnchor {
            remote_jid: chat.to_string(),
            from_me: false,
            id: "OLD".into(),
            participant: String::new(),
            ts: 100,
        });
        answer_history_requests(&ctx, None, &answer, Some("session-rowid-old"));
        let Out::HistoryPage { state, messages, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "succeeded");
        assert_eq!(messages.iter().map(|message| message.id.as_str()).collect::<Vec<_>>(), ["OLD"]);

        let (ctx, mut rx) = history_context();
        let chat = "5511999990035@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-rowid-new", "session-rowid-new", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        ctx.db().insert_message(chat, &parent_message("LATER", chat, 100));
        assert!(register_pending(&ctx, pending.clone()));
        let mut answer = anchor_response(&pending, 2);
        answer.anchors.get_mut(chat).unwrap().push(HistoryAnchor {
            remote_jid: chat.to_string(),
            from_me: false,
            id: "LATER".into(),
            participant: String::new(),
            ts: 100,
        });
        answer_history_requests(&ctx, None, &answer, Some("session-rowid-new"));
        let Out::HistoryPage { state, complete, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "failed");
        assert!(!complete);
        assert!(!ctx.db().flag(&flag_for(&pending)));
    }

    #[test]
    fn active_duplicate_attaches_and_the_original_emits_only_one_outcome() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990036@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-duplicate", "session-duplicate", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));

        assert!(!register_pending(&ctx, pending.clone()));
        assert!(rx.try_recv().is_err(), "an active duplicate is idempotent, not terminal");
        assert!(ctx.history().pending.contains_key("request-duplicate"));

        assert!(finish_pending(&ctx, None, "request-duplicate", Some("session-duplicate"), Vec::new(), false, false, "succeeded", None));
        let Out::HistoryPage { state, .. } = next_page(&mut rx) else { panic!("the original outcome") };
        assert_eq!(state, "succeeded");
        assert!(rx.try_recv().is_err());
    }

    #[test]
    fn stored_local_notice_cannot_complete_phone_history() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990037@s.whatsapp.net";
        ctx.db().ensure_chat(chat, false);
        ctx.db().insert_message(chat, &parent_message("REAL-OLDER", chat, 50));
        ctx.db().insert_message(chat, &StoredMessage {
            id: "notice-100-local".into(),
            from_me: false,
            sender: String::new(),
            push_name: String::new(),
            ts: 100,
            kind: "system".into(),
            text: String::new(),
            file_name: String::new(),
            status: 0,
        });

        load_older(&ctx, None, chat.to_string(), 100, "notice-100-local".into(), Some(false), None, 50, "request-notice".into(), 1);

        let Out::HistoryPage { state, complete, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "failed");
        assert!(!complete);
    }

    #[test]
    fn start_marker_hashes_the_complete_anchor() {
        let (ctx, _) = history_context();
        let chat = "5511999990025@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-hash", "session-hash", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        let original = flag_for(&pending);
        let mut changed = pending.anchor.clone();
        changed.from_me = true;
        assert_ne!(original, start_flag(chat, &pending.address_generation, &changed));
        changed = pending.anchor.clone();
        changed.ts += 1;
        assert_ne!(original, start_flag(chat, &pending.address_generation, &changed));
        changed = pending.anchor.clone();
        changed.participant = "100000000000025@lid".into();
        assert_ne!(original, start_flag(chat, &pending.address_generation, &changed));
    }

    #[test]
    fn alternate_retry_rejects_the_old_session() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990016@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-g", "session-old", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));
        let retry = begin_alternate_retry(&ctx, None, &pending, "100000000000010@lid".into(), "session-new".into())
            .expect("the alternate retry");
        assert_eq!(retry.request_id, "request-g");
        assert_eq!(retry.session_id.as_deref(), Some("session-new"));
        assert!(retry.other_tried);
        let Out::HistoryPage { state, .. } = next_page(&mut rx) else { panic!("the retrying page") };
        assert_eq!(state, "retrying");

        assert!(!finish_pending(&ctx, None, "request-g", Some("session-old"), Vec::new(), false, false, "empty", None));
        assert!(rx.try_recv().is_err(), "the old session cannot emit a terminal page");
        assert!(finish_pending(&ctx, None, "request-g", Some("session-new"), Vec::new(), true, false, "empty", None));
        let Out::HistoryPage { request_id, state, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(request_id, "request-g");
        assert_eq!(state, "empty");
    }

    #[test]
    fn cancellation_wins_the_race_and_a_finished_id_cannot_be_registered_again() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990026@s.whatsapp.net";
        let pending = owned_request(&ctx, "request-cancel-race", "session-cancel-race", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, pending.clone()));
        cancel_history(&ctx, "request-cancel-race");
        let Out::HistoryPage { state, .. } = next_page(&mut rx) else { panic!("the cancellation") };
        assert_eq!(state, "cancelled");

        answer_history_requests(&ctx, None, &response(chat, 0), Some("session-cancel-race"));

        assert!(rx.try_recv().is_err(), "the late answer has no owner and emits nothing");
        assert!(!ctx.db().flag(&flag_for(&pending)));
        assert!(!register_pending(&ctx, pending), "a terminal request id is rejected as a duplicate");
        let Out::HistoryPage { state, .. } = next_page(&mut rx) else { panic!("the duplicate rejection") };
        assert_eq!(state, "failed");
        assert!(rx.try_recv().is_err());
    }

    #[test]
    fn connection_retirement_keeps_newer_generations_and_local_pages() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990043@s.whatsapp.net";
        let mut old = owned_request(&ctx, "request-old", "session-old", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        old.connection_generation = 1;
        let mut new = owned_request(&ctx, "request-new", "session-new", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        new.connection_generation = 2;
        let mut local = owned_request(&ctx, "request-local", "", chat, "ANCHOR", 100, HistoryKind::InitialPage);
        local.session_id = None;
        assert!(register_pending(&ctx, old.clone()));
        assert!(register_pending(&ctx, new.clone()));
        assert!(register_pending(&ctx, local.clone()));
        ctx.sync().banner = true;

        retire_connection_history(&ctx, 2, false, "new connection");
        let Out::HistoryPage { request_id, state, .. } = next_page(&mut rx) else { panic!("the old outcome") };
        assert_eq!((request_id.as_str(), state), ("request-old", "retired"));
        assert!(ctx.history().pending.contains_key("request-new"));
        assert!(ctx.history().pending.contains_key("request-local"));
        assert!(ctx.sync().banner, "scoped retirement cannot clear a newer banner");

        retire_connection_history(&ctx, 2, true, "disconnect");
        let Out::HistoryPage { request_id, state, .. } = next_page(&mut rx) else { panic!("the new outcome") };
        assert_eq!((request_id.as_str(), state), ("request-new", "retired"));
        assert!(ctx.history().pending.contains_key("request-local"));
        assert!(ctx.sync().banner);
        assert!(rx.try_recv().is_err());
    }

    #[test]
    fn an_old_media_outcome_cannot_release_a_new_owner() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990044@s.whatsapp.net";
        let key = (chat.to_string(), "ANCHOR".to_string());
        let mut old = local_pending(&ctx, chat.to_string(), "media-old".into(), 1, HistoryKind::MediaBackfill, HistoryAnchor::empty(chat), 0);
        old.dedup_key = Some(key.clone());
        ctx.backfill.lock().unwrap().insert(key.clone(), "media-new".to_string());
        ctx.sync().banner = true;

        finish_taken(&ctx, &old, Vec::new(), false, false, "retired", Some("old connection".into()));

        assert_eq!(ctx.backfill.lock().unwrap().get(&key).map(String::as_str), Some("media-new"));
        assert!(ctx.sync().banner, "an old outcome cannot clear a newer banner");
        let Out::HistoryPage { request_id, state, .. } = next_page(&mut rx) else { panic!("the old outcome") };
        assert_eq!((request_id.as_str(), state), ("media-old", "retired"));
    }

    #[test]
    fn newest_local_notice_is_not_a_media_anchor() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990045@s.whatsapp.net";
        ctx.db().ensure_chat(chat, false);
        ctx.db().insert_message(chat, &StoredMessage {
            id: "notice-100-newest".into(),
            from_me: false,
            sender: String::new(),
            push_name: String::new(),
            ts: 100,
            kind: "system".into(),
            text: String::new(),
            file_name: String::new(),
            status: 0,
        });

        backfill_media(&ctx, None, chat.to_string(), None, "request-media-notice".into(), 1);

        let Out::HistoryPage { state, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(state, "failed");
        assert!(ctx.backfill.lock().unwrap().is_empty());
    }

    #[test]
    fn one_alias_field_cannot_merge_two_existing_chats() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let pn = "5511999990046@s.whatsapp.net";
        let other_pn = "5511999990047@s.whatsapp.net";
        let lid = "100000000000046@lid";
        for chat in [pn, other_pn, lid] {
            db.ensure_chat(chat, false);
        }
        let mut same_namespace = history_text(pn, other_pn, "SAME", 100);
        same_namespace.pn_jid = Some(other_pn.to_string());
        let mut upgraded = Vec::new();
        assert!(ingest_conversation(&db, &same_namespace, &mut upgraded).is_err());

        let mut unverified_pair = history_text(pn, lid, "CROSS", 100);
        unverified_pair.lid_jid = Some(lid.to_string());
        assert!(ingest_conversation(&db, &unverified_pair, &mut upgraded).is_err());

        assert_eq!(db.canonical(pn), pn);
        assert_eq!(db.canonical(other_pn), other_pn);
        assert_eq!(db.canonical(lid), lid);
        assert!(db.message(pn, "SAME").is_none());
        assert!(db.message(pn, "CROSS").is_none());
        assert!(db.message(lid, "CROSS").is_none());
    }

    #[test]
    fn a_conflicting_phone_session_fails_only_the_new_request() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990048@s.whatsapp.net";
        let first = owned_request(&ctx, "request-first", "session-shared", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        let second = owned_request(&ctx, "request-second", "session-shared", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, first));

        assert!(!register_pending(&ctx, second));

        let Out::HistoryPage { request_id, state, .. } = next_page(&mut rx) else { panic!("the conflicting outcome") };
        assert_eq!((request_id.as_str(), state), ("request-second", "failed"));
        assert!(ctx.history().pending.contains_key("request-first"));
        assert!(!ctx.history().pending.contains_key("request-second"));
    }

    #[test]
    fn command_anchor_requires_the_stored_full_key() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat = "5511999990027@s.whatsapp.net";
        db.ensure_chat(chat, false);
        db.insert_message(chat, &parent_message("ANCHOR", chat, 100));

        assert!(command_anchor(&db, chat, "ANCHOR", 100, Some(false), None).is_some());
        assert!(command_anchor(&db, chat, "ANCHOR", 101, Some(false), None).is_none(), "the supplied timestamp must match");
        assert!(command_anchor(&db, chat, "ANCHOR", 100, Some(true), None).is_none(), "the supplied sender must match");
        assert!(command_anchor(&db, chat, "MISSING", 100, Some(false), None).is_none(), "metadata cannot substitute for a missing row");
        assert!(command_anchor(&db, chat, "notice-missing", 100, Some(false), None).is_none(), "a local notice prefix cannot synthesize an anchor");
    }

    #[test]
    fn command_anchor_does_not_collapse_jid_namespaces() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let group = "120363000000000027@g.us";
        let author = "100000000000027@lid";
        db.ensure_chat(group, true);
        db.insert_message(group, &parent_message("ANCHOR", author, 100));

        assert!(command_anchor(&db, group, "ANCHOR", 100, Some(false), Some(author)).is_some());
        assert!(command_anchor(&db, group, "ANCHOR", 100, Some(false), None).is_none());
        assert!(command_anchor(&db, group, "ANCHOR", 100, Some(false), Some("100000000000027@s.whatsapp.net")).is_none());
    }

    #[test]
    fn invalid_history_keys_are_not_written_and_valid_rows_survive() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat = "5511999990028@s.whatsapp.net";
        db.ensure_chat(chat, false);
        let mut conversation = history_text(chat, chat, "GOOD", 100);
        conversation.messages.extend(history_text(chat, "5511999990099@s.whatsapp.net", "CROSS-CHAT", 101).messages);
        let mut upgraded = Vec::new();

        let ingested = ingest_conversation(&db, &conversation, &mut upgraded)
            .expect("row validation is explicit")
            .expect("a visible conversation");

        assert!(!ingested.validation.valid);
        assert_eq!(ingested.validation.rows, [true, false]);
        assert!(db.message(chat, "GOOD").is_some());
        assert!(db.message(chat, "CROSS-CHAT").is_none());
    }

    #[test]
    fn real_history_bubbles_require_timestamp_and_group_author() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat = "5511999990029@s.whatsapp.net";
        let group = "120363000000000029@g.us";
        db.ensure_chat(chat, false);
        db.ensure_chat(group, true);
        let mut upgraded = Vec::new();

        let no_time = ingest_conversation(&db, &history_text(chat, chat, "NO-TIME", 0), &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");
        let no_author = ingest_conversation(&db, &history_text(group, group, "NO-AUTHOR", 100), &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");

        assert!(!no_time.validation.valid);
        assert!(!no_author.validation.valid);
        assert!(db.message(chat, "NO-TIME").is_none());
        assert!(db.message(group, "NO-AUTHOR").is_none());
    }

    #[test]
    fn visible_system_notices_require_timestamp_and_group_author() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat = "5511999990038@s.whatsapp.net";
        let group = "120363000000000038@g.us";
        let author = "100000000000038@lid";
        db.ensure_chat(chat, false);
        db.ensure_chat(group, true);
        let mut upgraded = Vec::new();

        let no_time = ingest_conversation(&db, &history_system_notice(chat, "NO-TIME", 0), &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");
        let no_author = ingest_conversation(&db, &history_system_notice(group, "NO-AUTHOR", 100), &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");
        assert!(!no_time.validation.valid);
        assert!(!no_author.validation.valid);
        assert!(db.message(chat, "NO-TIME").is_none());
        assert!(db.message(group, "NO-AUTHOR").is_none());

        let mut valid = history_system_notice(group, "NOTICE", 100);
        {
            let wmi = valid.messages[0].message.as_option_mut().expect("the notice");
            wmi.key.as_option_mut().expect("the key").participant = Some(author.to_string());
            wmi.participant = Some(author.to_string());
        }
        let valid = ingest_conversation(&db, &valid, &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");
        assert!(valid.validation.valid);
        assert_eq!(db.message(group, "NOTICE").map(|message| message.sender), Some(author.to_string()));
    }

    #[test]
    fn nested_cross_chat_reaction_prevents_the_whole_row_write() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat = "5511999990039@s.whatsapp.net";
        db.ensure_chat(chat, false);
        let mut conversation = history_text(chat, chat, "REACTION", 100);
        let mut reaction = wa::Reaction::default();
        reaction.key = MessageField::some(test_key("5511999990099@s.whatsapp.net", "REACTION", false));
        reaction.text = Some("x".into());
        conversation.messages[0].message.as_option_mut().expect("the row").reactions.push(reaction);
        let mut upgraded = Vec::new();

        let ingested = ingest_conversation(&db, &conversation, &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");

        assert!(!ingested.validation.valid);
        assert!(db.message(chat, "REACTION").is_none());
        assert!(db.reactions(chat, "REACTION").0.is_empty());
    }

    #[test]
    fn conflicting_duplicate_ids_never_apply_side_effects() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat = "5511999990040@s.whatsapp.net";
        db.ensure_chat(chat, false);
        let mut conversation = history_text(chat, chat, "DUP", 100);
        conversation.messages.extend(history_text(chat, chat, "DUP", 101).messages);
        let mut upgraded = Vec::new();

        let ingested = ingest_conversation(&db, &conversation, &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");
        assert!(!ingested.validation.valid);
        assert_eq!(ingested.validation.rows, [false, false]);
        assert!(db.message(chat, "DUP").is_none());

        db.insert_message(chat, &parent_message("STORED", chat, 100));
        let ingested = ingest_conversation(&db, &history_text(chat, chat, "STORED", 101), &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");
        assert!(!ingested.validation.valid);
        assert_eq!(db.message(chat, "STORED").map(|message| message.ts), Some(100));
    }

    #[test]
    fn identical_duplicate_key_remains_valid_for_a_resend() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat = "5511999990042@s.whatsapp.net";
        db.ensure_chat(chat, false);
        let mut conversation = history_text(chat, chat, "SAME", 100);
        conversation.messages.extend(history_text(chat, chat, "SAME", 100).messages);
        let mut upgraded = Vec::new();

        let ingested = ingest_conversation(&db, &conversation, &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");

        assert!(ingested.validation.valid);
        assert_eq!(ingested.validation.rows, [true, true]);
        assert!(db.message(chat, "SAME").is_some());
    }

    #[test]
    fn malformed_envelope_is_rejected_before_alias_write() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let alias = "100000000000041@lid";
        let mut conversation = history_text("not-a-jid", "5511999990041@s.whatsapp.net", "BAD", 100);
        conversation.lid_jid = Some(alias.to_string());
        let mut upgraded = Vec::new();

        assert!(ingest_conversation(&db, &conversation, &mut upgraded).is_err());
        assert_eq!(db.canonical(alias), alias, "the rejected envelope wrote no alias");
    }

    #[test]
    fn history_anchor_preserves_a_verified_wire_alias() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let chat = "5511999990030@s.whatsapp.net";
        let alias = "100000000000030@lid";
        db.ensure_chat(chat, false);
        db.add_alias(alias, chat);
        let mut upgraded = Vec::new();

        let ingested = ingest_conversation(&db, &history_text(chat, alias, "ALIASED", 100), &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");

        assert!(ingested.validation.valid);
        assert_eq!(ingested.validation.anchors.len(), 1);
        assert_eq!(ingested.validation.anchors[0].remote_jid, alias);
        assert!(db.message(chat, "ALIASED").is_some());
    }

    #[test]
    fn alias_ingested_before_upsert_uses_the_existing_chat_as_survivor() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let pn = "5511999990031@s.whatsapp.net";
        let lid = "100000000000031@lid";
        db.ensure_chat(lid, false);
        let mut conversation = history_text(pn, pn, "NEW", 100);
        conversation.lid_jid = Some(lid.to_string());
        let mut upgraded = Vec::new();

        let ingested = ingest_conversation(&db, &conversation, &mut upgraded)
            .expect("row validation is explicit").expect("a visible conversation");

        assert_eq!(ingested.chat_id, lid);
        assert_eq!(db.canonical(pn), lid);
        assert!(db.chat(pn).is_none(), "the alias must not leave a second chat under the envelope id");
        assert!(db.message(lid, "NEW").is_some());
    }

    #[tokio::test]
    async fn watchdog_has_an_explicit_terminal_state() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990017@s.whatsapp.net";
        let mut pending = owned_request(&ctx, "request-h", "session-h", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        pending.timeout = Duration::from_millis(5);
        assert!(register_pending(&ctx, pending.clone()));
        spawn_history_watchdog(&ctx, None, &pending);
        tokio::time::sleep(Duration::from_millis(50)).await;

        let Out::HistoryPage { request_id, state, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!(request_id, "request-h");
        assert_eq!(state, "timedOut");
        assert!(!ctx.history().pending.contains_key("request-h"));
    }

    #[test]
    fn cancellation_and_retirement_are_terminal_and_owned() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990018@s.whatsapp.net";
        let first = owned_request(&ctx, "request-i1", "session-i1", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        let second = owned_request(&ctx, "request-i2", "session-i2", chat, "ANCHOR", 100, HistoryKind::ScrollBack);
        assert!(register_pending(&ctx, first));
        assert!(register_pending(&ctx, second));

        cancel_history(&ctx, "request-i1");
        let Out::HistoryPage { request_id, state, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!((request_id.as_str(), state), ("request-i1", "cancelled"));
        ctx.sync().banner = true;
        retire_history(&ctx, "test connection retired");
        let Out::HistoryPage { request_id, state, .. } = next_page(&mut rx) else { panic!("a history page") };
        assert_eq!((request_id.as_str(), state), ("request-i2", "retired"));
        assert!(ctx.history().pending.is_empty());
        assert!(!ctx.sync().banner);
    }

    #[test]
    fn failed_full_chunk_clears_the_old_percentage() {
        let (ctx, mut rx) = history_context();
        {
            let mut sync = ctx.sync();
            sync.banner = true;
            sync.connected = true;
            sync.last_chunk = Some(std::time::Instant::now());
        }

        history_chunk_failed(&ctx, wa::history_sync::HistorySyncType::FULL as i32, "bad fixture chunk");

        assert!(!ctx.sync().banner);
        let Out::Status { state, .. } = next_page(&mut rx) else { panic!("a status event") };
        assert_eq!(state, "connected");
    }

    #[test]
    fn failed_chunk_also_ends_the_first_sync() {
        let (ctx, mut rx) = history_context();
        let _ = ctx.db().set_flag(FIRST_SYNC_FLAG);
        {
            let mut sync = ctx.sync();
            sync.active = true;
            sync.started = Some(std::time::Instant::now());
            sync.banner = true;
        }

        history_chunk_failed(&ctx, wa::history_sync::HistorySyncType::RECENT as i32, "bad fixture chunk");

        assert!(!ctx.sync().active);
        assert!(!ctx.sync().banner);
        assert!(!ctx.db().flag(FIRST_SYNC_FLAG));
        let Out::Status { state, .. } = next_page(&mut rx) else { panic!("a status event") };
        assert_eq!(state, "connecting");
    }

    #[test]
    fn around_window_contains_a_target_inside_the_visible_time_span() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990019@s.whatsapp.net";
        ctx.db().ensure_chat(chat, false);
        for (id, ts) in [("A", 100), ("B", 200), ("C", 300)] {
            ctx.db().insert_message(chat, &parent_message(id, chat, ts));
        }

        load_around(
            &ctx,
            chat.to_string(),
            300,
            "C".into(),
            Some(false),
            Some(chat.to_string()),
            200,
            "B".into(),
            Some(false),
            Some(chat.to_string()),
            "request-around".into(),
            9,
        );

        let Out::HistoryPage { kind, insertion, messages, target_found, state, .. } = next_page(&mut rx)
        else {
            panic!("a history page")
        };
        assert_eq!(kind, "around");
        assert_eq!(insertion, "reveal");
        assert!(target_found);
        assert_eq!(state, "succeeded");
        assert_eq!(messages.iter().map(|message| message.id.as_str()).collect::<Vec<_>>(), ["A", "B", "C"]);
    }

    #[test]
    fn missing_around_target_is_an_explicit_failed_result() {
        let (ctx, mut rx) = history_context();
        let chat = "5511999990020@s.whatsapp.net";
        ctx.db().ensure_chat(chat, false);
        ctx.db().insert_message(chat, &parent_message("C", chat, 300));

        load_around(
            &ctx,
            chat.to_string(),
            300,
            "C".into(),
            Some(false),
            Some(chat.to_string()),
            200,
            "MISSING".into(),
            Some(false),
            Some(chat.to_string()),
            "request-missing-around".into(),
            9,
        );

        let Out::HistoryPage { messages, target_found, state, reason, .. } = next_page(&mut rx)
        else {
            panic!("a history page")
        };
        assert!(messages.is_empty());
        assert!(!target_found);
        assert_eq!(state, "failed");
        assert!(reason.is_some());
    }

    #[test]
    fn contact_update_distinguishes_an_absent_name_from_an_empty_clear() {
        let mut action = wa::sync_action_value::ContactAction::default();
        assert_eq!(contact_update_name(&action), None);
        action.first_name = Some(String::new());
        assert_eq!(contact_update_name(&action), Some(""));
        action.first_name = Some("First".into());
        action.full_name = Some("Full".into());
        assert_eq!(contact_update_name(&action), Some("Full"));
        action.full_name = Some(String::new());
        assert_eq!(contact_update_name(&action), Some(""), "fullName wins even when it clears");
    }

    #[test]
    fn contact_time_and_address_validation_keep_replay_from_looking_new() {
        assert_eq!(
            contact_jid("5511999990107@c.us").as_deref(),
            Some("5511999990107@s.whatsapp.net")
        );
        assert!(contact_jid("120363000000000@g.us").is_none());
        let timed = whatsapp_rust::wacore::time::from_millis(123).expect("a valid timestamp");
        assert_eq!(contact_update_source(Some(timed), true), FullNameSource::AppState);
        assert_eq!(contact_action_ts(Some(timed), true), 123);
        assert_eq!(contact_update_source(None, true), FullNameSource::AppState);
        assert_eq!(contact_action_ts(None, true), 0);
        assert_eq!(contact_update_source(None, false), FullNameSource::AppStateLive);
        assert!(contact_action_ts(None, false) > 0, "only incremental unknown time uses receipt time");
    }

    #[test]
    fn ab_page_count_has_a_bounded_fallback() {
        assert_eq!(history_page_count(50, 100), 50);
        assert_eq!(history_page_count(0, 100), 100);
        assert_eq!(history_page_count(-1, 0), 1);
        assert_eq!(history_page_count(i32::MAX, DEFAULT_HISTORY_PAGE), MAX_HISTORY_PAGE);
    }
}
