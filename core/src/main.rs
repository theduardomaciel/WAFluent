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
mod extract;
mod favorites;
mod protocol;
mod status;
mod store;

use std::collections::{HashMap, HashSet};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use log::{error, info, warn};
use serde_json::{Value, json};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::sync::{Notify, mpsc};
use whatsapp_rust::prelude::*;

use protocol::{Command, DownloadWhen, Event as Out};
use store::{ChatMeta, Store, StoredMessage, format_phone};

type Tx = mpsc::UnboundedSender<Out>;
type Db = Arc<Mutex<Store>>;

/// An on-demand history request: its anchor, and the request id the answer will carry.
#[derive(Clone)]
struct Pending {
    ts: i64,
    id: String,
    request: Option<String>,
    /// The phone had nothing under the chat's address here, and was asked under its other one.
    other_tried: bool,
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
    /// Chats waiting for an on-demand history reply from the phone -> anchor (ts, message id).
    pending_history: Arc<Mutex<HashMap<String, Pending>>>,
    /// Profile-picture fetch queue (see avatars.rs).
    pub(crate) avatars: mpsc::UnboundedSender<avatars::Request>,
    /// Attachment download queue (see media.rs).
    media: mpsc::UnboundedSender<media::Request>,
    /// (chat, anchor message) pairs already re-requested from the phone to fill in media details.
    backfill: Arc<Mutex<HashSet<(String, String)>>>,
    /// Spaces those requests out so a long chat doesn't flood the phone.
    backfill_gate: Arc<tokio::sync::Mutex<()>>,
    /// When a media refill was last asked for, per chat: its answer isn't "nothing older".
    backfill_sent: Arc<Mutex<HashMap<String, std::time::Instant>>>,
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
            "info,whatsapp_rust=warn,whatsapp_rust::message::receive=info,wacore=warn,whatsapp_rust::handlers::call=debug",
        ),
    );
    // Recon: the library tags its app-state and contact logs with targets of their own ("Client/
    // AppState"), and a target with a slash cannot be named in the spec string — env_logger reads
    // it as a regex and drops the whole spec. Set here, matching is a plain prefix, and the batches
    // say whether a collection was read to the end.
    for module in ["Client/AppState", "Client/Contacts", "Client/AccountSync"] {
        logger.filter_module(module, log::LevelFilter::Debug);
    }
    logger.target(env_logger::Target::Stderr).init();

    let data_dir = data_dir();
    if let Err(e) = std::fs::create_dir_all(&data_dir) {
        eprintln!("cannot create {}: {e}", data_dir.display());
        std::process::exit(1);
    }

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
        pending_history: Arc::default(),
        avatars: avatar_tx,
        media: media_tx,
        backfill: Arc::default(),
        backfill_gate: Arc::default(),
        backfill_sent: Arc::default(),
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
                async move { on_event(&ctx, &client, event).await }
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

/// The first sync mustn't hold the loading screen for good: a phone that goes quiet for half a
/// minute (or never starts) ends it, and what's missing is asked for chat by chat as before.
/// The same for "Syncing older messages…" when the last of the older history never says it's done.
fn spawn_first_sync_watch(ctx: Ctx) {
    tokio::spawn(async move {
        loop {
            tokio::time::sleep(Duration::from_secs(2)).await;
            let (stalled, banner_over) = {
                let mut sync = ctx.sync();
                let quiet = sync.last_chunk.map(|t| t.elapsed());
                let limit = if sync.last_chunk.is_some() { 300 } else { 90 };
                let stalled = sync.active
                    && (quiet.is_some_and(|q| q > Duration::from_secs(30))
                        || sync.started.is_some_and(|t| t.elapsed() > Duration::from_secs(limit)));
                let banner_over = !sync.active && sync.banner && quiet.is_none_or(|q| q > Duration::from_secs(45));
                if banner_over {
                    sync.banner = false;
                }
                (stalled, banner_over && sync.connected)
            };
            if stalled {
                first_sync_end(&ctx, "the phone went quiet");
            } else if banner_over {
                ctx.status("connected", None, None);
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
    let (first, done, connected) = {
        let mut sync = ctx.sync();
        sync.last_chunk = Some(std::time::Instant::now());
        let first = sync.active;
        if first && recent {
            sync.progress = sync.progress.max(progress.unwrap_or(0).min(100));
        } else if first && kind == Kind::INITIAL_BOOTSTRAP as i32 {
            sync.progress = sync.progress.max(3);
        }
        let done = first && ((recent && progress.is_some_and(|p| p >= 100)) || older);
        (first, done, sync.connected)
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
        _ => {
            ctx.sync().banner = false;
            if connected {
                ctx.status("connected", None, None);
            }
        }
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
        Command::LoadMessages { chat_id, limit } => {
            let messages = ctx.db().messages(&chat_id, limit.unwrap_or(300));
            if channels::is_channel(&chat_id) {
                // What's kept at once (when there is any), then the channel's newest posts from WhatsApp.
                if !messages.is_empty() {
                    queue_sender_pictures(ctx, &chat_id, &messages);
                    ctx.send(Out::Messages { chat_id: chat_id.clone(), messages });
                }
                channels::posts(ctx, client, chat_id, false);
                return;
            }
            queue_sender_pictures(ctx, &chat_id, &messages);
            ctx.send(Out::Messages { chat_id, messages });
        }
        Command::LoadOlderUntil { chat_id, before_ts, before_id, until_ts } => {
            let messages = {
                let db = ctx.db();
                let count = db.count_between(&chat_id, before_ts, &before_id, until_ts);
                db.messages_before(&chat_id, before_ts, &before_id, (count + 15).min(5000))
            };
            queue_sender_pictures(ctx, &chat_id, &messages);
            ctx.send(Out::OlderMessages { chat_id, messages, complete: false });
        }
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
        Command::LoadOlder { chat_id, before_ts, before_id, limit } => {
            load_older(ctx, client, chat_id, before_ts, before_id, limit.unwrap_or(100)).await;
        }
        Command::VotePoll { chat_id, message_id, options } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { vote_poll(&ctx, &client, chat_id, message_id, options).await });
        }
        Command::OpenNumber { phone } => open_number(ctx, client, &phone).await,
        Command::LoadStickers => {
            let (favorites, stickers) = {
                let db = ctx.db();
                (db.favorites(), db.recent_stickers(120))
            };
            ctx.send(Out::Stickers { favorites, stickers });
        }
        Command::SendMedia { chat_id, path, kind, caption, mime, width, height, seconds, thumb, temp_id, waveform } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            let media = actions::Outgoing { path, kind, caption, mime, width, height, seconds, thumb, waveform };
            let id = temp_id.clone();
            let task = tokio::spawn(async move {
                actions::send_media(&ctx, &client, chat_id, media, temp_id.clone()).await;
                actions::uploads().remove(&temp_id);
            });
            actions::uploads().insert(id, task.abort_handle());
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
        Command::SendGif { to, path, width, height, thumb } => {
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move { actions::send_gif(&ctx, &client, to, path, width, height, thumb).await });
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
        Command::BackfillMedia { chat_id, before_id } => {
            let anchor = {
                let db = ctx.db();
                match before_id {
                    Some(id) => db.message(&chat_id, &id).map(|m| (m.id, m.from_me, m.ts)),
                    None => db.newest(&chat_id),
                }
            };
            let (Some((id, from_me, ts)), Ok(jid)) = (anchor, chat_id.parse::<Jid>()) else { return };
            let key = (chat_id.clone(), id.clone());
            if !ctx.backfill.lock().unwrap_or_else(|p| p.into_inner()).insert(key.clone()) {
                return; // already asked this session
            }
            // One request at a time, 1.5 s apart; keep reading commands meanwhile.
            let (ctx, client) = (ctx.clone(), Arc::clone(client));
            tokio::spawn(async move {
                let _turn = ctx.backfill_gate.lock().await;
                ctx.backfill_sent.lock().unwrap_or_else(|p| p.into_inner()).insert(chat_id.clone(), std::time::Instant::now());
                if let Err(e) = client.fetch_message_history(&jid, &id, from_me, ts * 1000, 50).await {
                    warn!("media backfill request failed for {chat_id}: {e}");
                    ctx.backfill.lock().unwrap_or_else(|p| p.into_inner()).remove(&key);
                }
                tokio::time::sleep(Duration::from_millis(1500)).await;
            });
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
    if let Some(message) = dto {
        ctx.send(Out::MessageUpdated { chat_id: chat_id.to_string(), message });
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
                ctx.db().set_flag(&flag);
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
        ctx.db().set_flag(FLAG);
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
    // and re-triggers every failed download on each FavoritesChanged. Collapse the burst to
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
    let star_ts = update.action_timestamp.map(|t| t.as_secs()).unwrap_or_else(|| update.timestamp.as_secs());
    if action.is_favorite == Some(false) {
        // Un-starred on the phone (WA Web writes every change as a Set, so this is the remove).
        ctx.db().remove_favorite(key);
        info!("favourite sticker removed (full sync: {})", update.from_full_sync);
        ctx.send(Out::FavoritesChanged);
        return;
    }
    // The key is the base64 plaintext SHA-256 of the sticker file; kept on the row, it lets the
    // download pass validation and lets a chat copy be found by hash when the mutation omits the
    // CDN fields (a live star omits them).
    use base64::Engine as _;
    let hash = base64::engine::general_purpose::STANDARD
        .decode(key)
        .or_else(|_| base64::engine::general_purpose::URL_SAFE.decode(key))
        .ok()
        .filter(|h| h.len() == 32);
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
        })
    };
    // Added. A full-sync mutation carries the CDN fields; a live one carries only the filehash —
    // the base64 plaintext SHA-256 of the file — because the phone assumes you already have the
    // sticker. The copy that came in a chat carried the same hash on its message, so its media
    // details are filed under the favourite and the fetch falls back to that copy on its own.
    let (media, source) = if let Some(m) = build(action) {
        (Some(m), "mutation fields")
    } else {
        (
            hash.as_ref().and_then(|h| ctx.db().sticker_copy_by_file_sha256(h)),
            "chat copy",
        )
    };
    match media {
        Some(media) => {
            ctx.db().set_favorite(key, &media, star_ts);
            if !media.direct_path.is_empty() {
                // Fetched now, while its link is good: the panel is usually opened days later, and
                // an app-state link that has expired is one the phone can't be asked to upload
                // again (there's no message behind it).
                let _ = ctx.media.send(media::Request { chat_id: store::FAVORITES.into(), message_id: key.to_string(), force: false });
            }
            info!("favourite sticker added (full sync: {}, from {source})", update.from_full_sync);
        }
        None => {
            // Starred on the phone, but no copy of the file here: list it anyway (the panel shows
            // it without an image) and ask for a full app-state sync — the full-sync mutation
            // carries the media fields a live one omits, and the fetch then gets the file.
            // Full-sync events themselves never retrigger this, so a phone that omits the fields
            // everywhere cannot loop us.
            ctx.db().set_favorite(key, &extract::Media {
                media_type: "sticker",
                direct_path: String::new(),
                media_key: Vec::new(),
                file_sha256: hash.clone().unwrap_or_default(),
                file_enc_sha256: Vec::new(),
                file_length: action.file_length.unwrap_or(0),
                mimetype: action.mimetype.clone().unwrap_or_else(|| "image/webp".into()),
                width: action.width.unwrap_or(0),
                height: action.height.unwrap_or(0),
                seconds: 0,
                waveform: Vec::new(),
            }, star_ts);
            if !update.from_full_sync
                && !STICKER_RESYNC_PENDING.swap(true, std::sync::atomic::Ordering::SeqCst)
            {
                let client = Arc::clone(client);
                tokio::spawn(async move {
                    tokio::time::sleep(Duration::from_secs(8)).await;
                    STICKER_RESYNC_PENDING.store(false, std::sync::atomic::Ordering::SeqCst);
                    info!("favourite sticker had no copy here: re-syncing the app state for its media fields");
                    resync_sticker_collections(&client).await;
                });
            }
        }
    }
    ctx.send(Out::FavoritesChanged);
}

/// A sticker message whose file hash is a favourite's key re-files that favourite under the
/// message's media details (the star arrived before the message, or the file came back from
/// the phone's favourites tray) and fetches it now. Takes the caller's store guard: locking
/// ctx.db() again here would deadlock against the guard the message store already holds.
fn heal_favorites_from_copy(ctx: &Ctx, db: &Store, m: &extract::Media) {
    let healed = db.heal_favorite_from_copy(m);
    for key in &healed {
        info!("favourite sticker re-filed from a chat copy: {}", key.chars().take(12).collect::<String>());
        let _ = ctx.media.send(media::Request { chat_id: store::FAVORITES.into(), message_id: key.clone(), force: false });
    }
    if !healed.is_empty() {
        ctx.send(Out::FavoritesChanged);
    }
}

pub(crate) const STICKERS_SYNCED: &str = "favorite_stickers_synced_v8";

/// Favourite stickers were dropped before the library patch; pull the app state once more
/// so the ones starred earlier arrive too. Later changes come as they happen. v6: favourites
/// are ordered by the mutation's star time and heal from chat copies, and a fresh full sync
/// re-files the existing rows with both. v7: the same replay now prints every contact update
/// and removal, to date the entry of a contact whose name the phone's sync leaves out. v8: one
/// more replay, this time with the library's per-mutation app-state log at debug, so a contact
/// entry that is sent and dropped says so instead of looking like one that was never sent.
fn resync_stickers_once(ctx: &Ctx, client: &Arc<Client>) {
    const FLAG: &str = STICKERS_SYNCED;
    if ctx.db().flag(FLAG) {
        return;
    }
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move {
        // After the chat settings resync, which touches two of these.
        tokio::time::sleep(Duration::from_secs(20)).await;
        resync_sticker_collections(&client).await;
        ctx.db().set_flag(FLAG);
        info!("favourite stickers synced: {}", ctx.db().favorites().len());
        // The same replay is the only way the app-state contacts come back, and it has been seen
        // to start past the beginning of a collection, leaving the first stretch of it unapplied
        // for good. One line with the tally makes a short replay a number to read, not a hunch:
        // WhatsApp Web holds 314 of these for this account.
        let (names, lids) = ctx.db().named_contacts();
        info!("contacts after replay: {names} address-book names, {lids} of them under a LID");
    });
}

/// Forces a full sync of every app-state collection, so the phone re-sends its mutations in
/// full — favourite stickers among them, this time with their media fields.
async fn resync_sticker_collections(client: &Arc<Client>) {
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

async fn on_event(ctx: &Ctx, client: &Arc<Client>, event: Arc<Event>) {
    match &*event {
        Event::Connected(_) => {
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
                    ctx.db().set_flag(&link);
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
            ctx.db().set_flag(FIRST_SYNC_FLAG);
            *ctx.sync() = FirstSync { active: true, started: Some(std::time::Instant::now()), ..Default::default() };
            ctx.status("syncing", Some("text.linkedLoadingYourChats"), None);
        }
        Event::Disconnected(_) => {
            ctx.sync().connected = false;
            ctx.status("connecting", None, None);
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
            match result {
                Ok(Ok(Ingested { chats, upgraded, calls })) => {
                    info!(
                        "history chunk: {} conversations, {} messages gained media details, {} calls listed ({} new) (progress {progress:?}, on-demand {on_demand}, kind {})",
                        chats.len(),
                        upgraded.len(),
                        calls.0,
                        calls.1,
                        kind
                    );
                    for (chat_id, message_id) in &upgraded {
                        send_message_update(ctx, chat_id, message_id);
                    }
                    if on_demand {
                        answer_pending_history(ctx, client, &chats, session.as_deref());
                    } else {
                        avatars::queue_stale(ctx);   // new chats from the sync
                        ctx.calls_dirty.notify_one();   // and its calls
                    }
                }
                Ok(Err(e)) => error!("history sync decode failed: {e}"),
                Err(e) => error!("history sync task failed: {e}"),
            }
            if !on_demand {
                history_progress(ctx, kind, progress);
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
        Event::ContactUpdate(update) => {
            let name = update.action.full_name.as_deref().or(update.action.first_name.as_deref()).unwrap_or("");
            // The phone's contact sync is the only place address-book names come from, and a
            // contact saved there sometimes shows up as its number alone. Written out in full so
            // the next replay says whether it arrived name-less, under another address, or not
            // at all.
            info!(
                "contact update: jid={} name={:?} full={:?} first={:?} pn={:?} lid={:?} save={:?}",
                update.jid.to_non_ad_string(), name, update.action.full_name, update.action.first_name,
                update.action.pn_jid, update.action.lid_jid, update.action.save_on_primary_addressbook,
            );
            let db = ctx.db();
            db.set_full_name(&update.jid.to_non_ad_string(), name);
            for alt in [&update.action.pn_jid, &update.action.lid_jid].into_iter().flatten() {
                db.set_full_name(alt, name);
            }
            drop(db);
            ctx.chats_dirty.notify_one();
        }
        Event::ContactRemoved(update) => {
            // A removal is the other half of the contact sync, and it says nothing about who: it
            // is logged with the mutation's own instant so a name that went missing can be dated.
            info!(
                "contact removed: jid={} at={:?} fallback={} full_sync={}",
                update.jid.to_non_ad_string(),
                update.action_timestamp.map(|t| t.as_secs()),
                update.timestamp.as_secs(),
                update.from_full_sync,
            );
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
        Event::ConnectFailure(fail) => ctx.status("error", Some("text.connectionFailed"), Some(format!("{fail:?}"))),
        Event::StreamReplaced(_) => ctx.status("error", Some("text.loggedInSomewhereElse"), None),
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
        if !source.is_from_me {
            // Recon: a live message's push name is the only name a contact the phone's contact
            // sync leaves out can get, so one line says whether the stanza still carries it.
            if !info.push_name.is_empty() {
                info!("push name from a live message: {} is {:?}", sender, info.push_name);
            }
            db.set_push_name(&sender, &info.push_name);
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

    let (dto, chat) = {
        let db = ctx.db();
        if !db.insert_message(&chat_id, &stored) {
            return; // duplicate delivery
        }
        if let Some(media) = &media {
            db.insert_media(&chat_id, &stored.id, media);
            heal_favorites_from_copy(ctx, &db, media);
        }
        if let Some(sound) = &sound {
            db.insert_media(&chat_id, &store::sound_key(&stored.id), sound);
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
        let chat = db.chat(&chat_id);
        (db.to_dto(&chat_id, stored), chat)
    };

    let sender = dto.sender.clone();
    ctx.send(Out::Message { chat_id: chat_id.clone(), message: dto });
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
        if !source.is_from_me {
            db.set_push_name(&sender, &info.push_name);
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

/// Serves older messages from the store, or asks the phone for them when the
/// store has nothing older (the reply arrives later as an ON_DEMAND history sync).
async fn load_older(ctx: &Ctx, client: &Arc<Client>, chat_id: String, before_ts: i64, before_id: String, limit: u32) {
    let local = ctx.db().messages_before(&chat_id, before_ts, &before_id, limit);
    if !local.is_empty() {
        queue_sender_pictures(ctx, &chat_id, &local);
        ctx.send(Out::OlderMessages { chat_id, messages: local, complete: false });
        return;
    }

    // History is still arriving by itself: the phone isn't asked for this chat's on top of it
    // (the app asks again shortly, and by then it's usually here).
    if ctx.sync().last_chunk.is_some_and(|t| t.elapsed() < Duration::from_secs(20)) {
        ctx.send(Out::OlderMessages { chat_id, messages: Vec::new(), complete: false });
        return;
    }

    // The phone already said this is where the chat begins.
    let oldest = ctx.db().oldest(&chat_id);
    let start_known = ctx.db().flag(&start_flag(&chat_id, oldest.as_ref().map_or("", |o| o.0.as_str())));
    let (Some((oldest_id, from_me, ts)), Ok(jid), false) = (oldest, chat_id.parse::<Jid>(), start_known) else {
        ctx.send(Out::OlderMessages { chat_id, messages: Vec::new(), complete: true });
        return;
    };
    // The chat begins with a notice written here (a group you just made): that's its start,
    // and the phone couldn't answer for a message it has never seen.
    if oldest_id.starts_with("notice-") {
        ctx.send(Out::OlderMessages { chat_id, messages: Vec::new(), complete: true });
        return;
    }

    let pending = Pending { ts, id: oldest_id.clone(), request: None, other_tried: false };
    ctx.pending_history.lock().unwrap_or_else(|p| p.into_inner()).insert(chat_id.clone(), pending);
    match client.fetch_message_history(&jid, &oldest_id, from_me, ts * 1000, 50).await {
        Ok(request) => {
            info!("older messages for {chat_id}: asked the phone (request {request}, before a message of {ts})");
            if let Some(p) = ctx.pending_history.lock().unwrap_or_else(|p| p.into_inner()).get_mut(&chat_id) {
                p.request = Some(request);
            }
            // A phone that never answers (offline, or it doesn't know the message) mustn't
            // leave "Loading older messages…" up for good: after 25 s the wait is over.
            let (ctx, waiting, asked_for) = (ctx.clone(), chat_id.clone(), oldest_id.clone());
            tokio::spawn(async move {
                tokio::time::sleep(Duration::from_secs(25)).await;
                let still = {
                    let mut pending = ctx.pending_history.lock().unwrap_or_else(|p| p.into_inner());
                    let same = pending.get(&waiting).is_some_and(|p| p.id == asked_for);
                    if same {
                        pending.remove(&waiting);
                    }
                    same
                };
                if still {
                    warn!("older messages for {waiting}: the phone didn't answer in 25 s");
                    ctx.send(Out::OlderMessages { chat_id: waiting, messages: Vec::new(), complete: false });
                }
            });
        }
        Err(e) => {
            warn!("on-demand history request failed for {chat_id}: {e}");
            ctx.pending_history.lock().unwrap_or_else(|p| p.into_inner()).remove(&chat_id);
            // Not `complete`: the phone may just be offline; the UI can retry later.
            ctx.send(Out::OlderMessages { chat_id, messages: Vec::new(), complete: false });
        }
    }
}

/// Set once the phone has nothing older than this message: the chat starts here.
/// (`history_start:` flags were set after asking under one address only; they're not read any more.)
fn start_flag(chat_id: &str, oldest_id: &str) -> String {
    format!("history_begins:{chat_id}:{oldest_id}")
}

/// The phone keeps a 1:1 chat under the person's number or their LID, and answers a request
/// made under the other with nothing. Before taking "nothing older" as the chat's start, the
/// same request goes out once more under the chat's other address. True when it was sent.
fn ask_under_other_address(ctx: &Ctx, client: &Arc<Client>, chat_id: &str, p: &Pending) -> bool {
    if p.other_tried {
        return false;
    }
    let (other, from_me) = {
        let db = ctx.db();
        (db.other_address(chat_id), db.message(chat_id, &p.id).map(|m| m.from_me))
    };
    let (Some(other), Some(from_me)) = (other, from_me) else { return false };
    let Ok(jid) = other.parse::<Jid>() else { return false };
    if let Some(waiting) = ctx.pending_history.lock().unwrap_or_else(|p| p.into_inner()).get_mut(chat_id) {
        waiting.other_tried = true;
        waiting.request = None;
    }
    let (ctx, client, chat_id, p) = (ctx.clone(), Arc::clone(client), chat_id.to_string(), p.clone());
    tokio::spawn(async move {
        match client.fetch_message_history(&jid, &p.id, from_me, p.ts * 1000, 50).await {
            Ok(request) => {
                info!("older messages for {chat_id}: nothing under that address; asked under its other one (request {request})");
                if let Some(waiting) = ctx.pending_history.lock().unwrap_or_else(|p| p.into_inner()).get_mut(&chat_id) {
                    waiting.request = Some(request);
                }
            }
            Err(e) => {
                warn!("on-demand history request (other address) failed for {chat_id}: {e}");
                ctx.pending_history.lock().unwrap_or_else(|p| p.into_inner()).remove(&chat_id);
                ctx.send(Out::OlderMessages { chat_id, messages: Vec::new(), complete: false });
            }
        }
    });
    true
}

/// An ON_DEMAND chunk arrived: hand each waiting chat whatever is now older than its anchor.
///
/// The answer to a "load older" request carries that request's id; nothing older in it
/// means the chat starts there (remembered, so it isn't asked again). A chunk without a
/// matching id may answer a media backfill for the same chat instead, so it only passes on
/// what it brought.
fn answer_pending_history(ctx: &Ctx, client: &Arc<Client>, chats_in_chunk: &HashMap<String, usize>, session: Option<&str>) {
    let waiting: Vec<(String, Pending, bool)> = {
        let pending = ctx.pending_history.lock().unwrap_or_else(|p| p.into_inner());
        pending
            .iter()
            .filter_map(|(chat, p)| {
                let answers = session.is_some() && p.request.as_deref() == session;
                (answers || chats_in_chunk.contains_key(chat)).then(|| (chat.clone(), p.clone(), answers))
            })
            .collect()
    };
    for (chat_id, p, answers) in waiting {
        let messages = ctx.db().messages_before(&chat_id, p.ts, &p.id, 200);
        let refilling = ctx.backfill_sent.lock().unwrap_or_else(|p| p.into_inner()).get(&chat_id).is_some_and(|t| t.elapsed() < Duration::from_secs(20));
        let complete = messages.is_empty() && (answers || chats_in_chunk.get(&chat_id) == Some(&0) || !refilling);
        info!(
            "older messages for {chat_id}: {} found ({:?} in the chunk), request {:?}, answers it: {answers}, refill in flight: {refilling} -> complete: {complete}",
            messages.len(),
            chats_in_chunk.get(&chat_id),
            p.request
        );
        if messages.is_empty() && !complete {
            continue;
        }
        if complete && answers && ask_under_other_address(ctx, client, &chat_id, &p) {
            continue;
        }
        if complete {
            ctx.db().set_flag(&start_flag(&chat_id, &p.id));
        }
        ctx.pending_history.lock().unwrap_or_else(|p| p.into_inner()).remove(&chat_id);
        ctx.send(Out::OlderMessages { chat_id, messages, complete });
    }
}

struct Ingested {
    /// Chat id -> messages the chunk carried for it.
    chats: HashMap<String, usize>,
    /// Messages already stored without download details that now have them.
    upgraded: Vec<(String, String)>,
    /// Calls the chunk listed (the phone's call history), and how many of them were new here.
    calls: (usize, usize),
}

/// Decodes one history-sync chunk into the store.
fn ingest_history(
    lazy: &whatsapp_rust::wacore::types::events::LazyHistorySync,
    db: &Mutex<Store>,
) -> Result<Ingested, String> {
    let mut stream = lazy.stream();
    let mut store = db.lock().unwrap_or_else(|p| p.into_inner());
    store.batch(|s| {
        let mut chats = HashMap::new();
        let mut upgraded = Vec::new();
        while let Some(conv) = stream.next_conversation().map_err(|e| e.to_string())? {
            if let Some(chat_id) = ingest_conversation(s, &conv, &mut upgraded) {
                chats.insert(chat_id, conv.messages.len());
            }
        }
        let rest = stream.remainder().map_err(|e| e.to_string())?;
        let calls = (rest.call_log_records.len(), call_log::ingest(s, &rest.call_log_records));
        for p in &rest.pushnames {
            if let (Some(id), Some(name)) = (&p.id, &p.pushname) {
                s.set_push_name(id, name);
            }
        }
        for m in &rest.phone_number_to_lid_mappings {
            if let (Some(pn), Some(lid)) = (&m.pn_jid, &m.lid_jid) {
                // Point whichever form has no chat of its own at the one that does.
                if s.chat(lid).is_some() { s.add_alias(pn, lid) } else { s.add_alias(lid, pn) }
            }
        }
        Ok(Ingested { chats, upgraded, calls })
    })
}

fn ingest_conversation(s: &Store, conv: &wa::Conversation, upgraded: &mut Vec<(String, String)>) -> Option<String> {
    if is_hidden_chat(&conv.id) {
        return None;
    }
    let is_group = conv.id.ends_with("@g.us");
    let chat_id = s.canonical(&conv.id);
    for alt in [&conv.pn_jid, &conv.lid_jid].into_iter().flatten() {
        s.add_alias(alt, &chat_id);
    }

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

    for hm in &conv.messages {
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
        let push_name = wmi.push_name.clone().unwrap_or_default();
        if !from_me && !sender.is_empty() {
            s.set_push_name(&sender, &push_name);
        }
        let id = key.id.clone().unwrap_or_default();
        let new_media = content.media.as_ref().is_some_and(|media| s.insert_media(&chat_id, &id, media));
        if let Some(sound) = &content.audio {
            s.insert_media(&chat_id, &store::sound_key(&id), sound);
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
                push_name,
                ts: wmi.message_timestamp.unwrap_or(0) as i64,
                kind: content.kind.to_string(),
                text: content.text,
                file_name: content.file_name,
                status: if from_me { delivery(wmi) } else { 0 },
            },
        );
        s.set_forwarded(&chat_id, &id, forwarded);
        s.set_expiry(&chat_id, &id, eph_start, eph_secs);
        if (new_media || new_extra || new_votes) && !inserted {
            upgraded.push((chat_id.clone(), id));
        }
    }
    Some(chat_id)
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

/// Your vote: shown right away, then sent (encrypted with the poll's secret).
async fn vote_poll(ctx: &Ctx, client: &Arc<Client>, chat_id: String, poll_id: String, options: Vec<String>) {
    info!("voting {options:?} on {chat_id}/{poll_id}");
    let Some((secret, creator, _)) = poll_meta(ctx, &chat_id, &poll_id) else {
        warn!("no key for poll {chat_id}/{poll_id}");
        toast(ctx, false, "toast.pollKeyMissing", &[]);
        return;
    };
    let Some(creator) = poll_creator(client, &chat_id, &creator) else { return };
    if ctx.db().set_vote(&chat_id, &poll_id, "me", &options, whatsapp_rust::wacore::time::now_millis()) {
        send_message_update(ctx, &chat_id, &poll_id);
    }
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
        ingest_conversation(
            &db,
            &history_pin(chat_id, parent_id, event_id, store::unix_now() * 1000),
            &mut upgraded,
        );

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
        ingest_conversation(
            &db,
            &history_live_pin(chat_id, "PARENT_MESSAGE", "PIN_EVENT", store::unix_now() * 1000),
            &mut upgraded,
        );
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
        ingest_conversation(&db, &conversation, &mut upgraded);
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
        ingest_conversation(&db, &conversation, &mut upgraded);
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
        ingest_conversation(&db, &conversation, &mut upgraded);

        assert!(db.pins(chat_id).is_empty(), "the row time must make this one-second pin expire");
        assert!(db.expire_pins(now).contains(&chat_id.to_string()));
    }
}
