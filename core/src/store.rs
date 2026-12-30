//! Local chat/message store. WhatsApp only sends history once (right after
//! linking), so everything shown in the UI is persisted here.

use std::collections::{HashMap, HashSet};

use rusqlite::{Connection, OptionalExtension, params, params_from_iter};

use crate::extract::{Media, PinEvent, PinKey, Quote};
use crate::protocol::{CallLogDto, ChatDto, ContactDto, ExportLineDto, MediaDto, MessageDto, PhoneDto, PinnedDto, PreviewDto, ReplyDto, StarredDto};

pub struct Store {
    db: Connection,
    /// Your own JIDs (phone number and LID), to tell your messages apart in quotes.
    me: Vec<String>,
    /// Paths this process has already found on disk. A page of a chat is nearly all files that
    /// were there a moment ago, and a stat per row was what every page load paid; a path once
    /// seen is known to be there for the life of the process, while a missing one is asked about
    /// every time, because a download that lands has to be able to say so.
    present: std::sync::Mutex<HashSet<String>>,
    /// The first failure of a write whose signature returns `()`, since the current `batch`
    /// began. Write signatures stay `()`, so a failed statement is remembered here and `batch`
    /// rolls back and reports it instead of committing a partial chunk; outside a batch it is
    /// logged and cleared at the next BEGIN.
    batch_error: std::cell::RefCell<Option<String>>,
}

/// A message as stored; names are resolved when it is read back.
pub struct StoredMessage {
    pub id: String,
    pub from_me: bool,
    pub sender: String,
    pub push_name: String,
    pub ts: i64,
    pub kind: String,
    pub text: String,
    pub file_name: String,
    pub status: u8,
}

/// The columns a bubble needs — the message, its attachment and its extras — joined on, so that a
/// page, a search and the media panel all read their rows the same way and share one mapper.
const BUBBLE_SELECT: &str =
    "SELECT m.id, m.from_me, m.sender, m.push_name, m.ts, m.kind, m.text, m.file_name, m.status,
            m.starred, m.edited, m.forwarded,
            x.mimetype, x.width, x.height, x.seconds, x.waveform, x.path,
            e.thumb, e.data
     FROM messages m
     LEFT JOIN media x ON x.chat_id = m.chat_id AND x.message_id = m.id
     LEFT JOIN extras e ON e.chat_id = m.chat_id AND e.message_id = m.id";

/// A message with everything its bubble shows, read along with it (see `messages`).
struct Loaded {
    m: StoredMessage,
    starred: bool,
    edited: bool,
    forwarded: u32,
    media: Option<MediaDto>,
    /// The sender's preview and the details, as they were stored.
    thumb: Option<Vec<u8>>,
    data: String,
}

/// Where a self-chosen name came from. The priority breaks equal-time ties; a newer timestamp
/// always wins, so an old live message cannot beat a newer history row merely by being live.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum PushNameSource {
    History,
    Live,
}

impl PushNameSource {
    fn metadata(self) -> (&'static str, i64) {
        match self {
            Self::History => ("history", 1),
            Self::Live => ("live", 2),
        }
    }
}

/// Where an address-book name came from. A newer timestamp always wins; source priority only
/// breaks equal-time ties, with an explicit removal above local and incremental app-state writes.
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum FullNameSource {
    AppState,
    /// An incremental mutation with no wire timestamp, ordered by its receipt time.
    AppStateLive,
    Local,
    /// An explicit contact removal, authoritative even over a local save at the same instant.
    Removal,
}

impl FullNameSource {
    fn metadata(self) -> (&'static str, i64) {
        match self {
            Self::AppState => ("app-state", 1),
            Self::AppStateLive => ("app-state-live", 2),
            Self::Local => ("local", 3),
            Self::Removal => ("removal", 4),
        }
    }
}

/// The contact forms Web normalizes must not become two people here. Device parts and every
/// other namespace stay untouched: this is an identity boundary, not a message-key parser.
pub fn normalize_jid(jid: &str) -> String {
    let Some((user, server)) = jid.split_once('@') else { return jid.to_string() };
    if server.eq_ignore_ascii_case("c.us") {
        format!("{user}@s.whatsapp.net")
    } else {
        jid.to_string()
    }
}

/// One address' name row. Empty values are states too: their source and timestamp make them
/// tombstones rather than absent data that an older alias or message can resurrect.
#[derive(Default)]
struct NameRow {
    full_name: String,
    push_name: String,
    full_name_ts: i64,
    full_name_source: String,
    full_name_priority: i64,
    push_name_ts: i64,
    push_name_source: String,
    push_name_priority: i64,
}

#[derive(Clone, Copy)]
enum NameKind {
    Full,
    Push,
}

/// Fields are declared in winner order: time, source priority, empty tombstone, value, address.
/// The address is only the final tie-break; derived ordering keeps replay and alias choice stable.
#[derive(Clone, Eq, PartialEq, Ord, PartialOrd)]
struct NameState<'a> {
    ts: i64,
    priority: i64,
    tombstone: bool,
    value: &'a str,
    address: String,
}

impl NameRow {
    fn state<'a>(&'a self, kind: NameKind, address: &str) -> Option<NameState<'a>> {
        let (value, ts, source, priority) = match kind {
            NameKind::Full => (
                self.full_name.as_str(),
                self.full_name_ts,
                self.full_name_source.as_str(),
                self.full_name_priority,
            ),
            NameKind::Push => (
                self.push_name.as_str(),
                self.push_name_ts,
                self.push_name_source.as_str(),
                self.push_name_priority,
            ),
        };
        (!source.is_empty() || ts != 0 || priority != 0 || !value.is_empty()).then(|| NameState {
            ts,
            priority,
            tombstone: value.is_empty(),
            value,
            address: address.to_string(),
        })
    }
}

#[derive(Default)]
struct NamePresentation {
    full_name: String,
    push_name: Option<String>,
    name: String,
    push_selected: bool,
}

/// The names, pictures and numbers behind a page of bubbles, read for the whole page at once.
///
/// Each bubble asks who said it, what they look like, their number, and what it replies to. A
/// 300-message group asks that 300 times for about 70 people: 1,500 statements for 70 answers,
/// each of which read the alias table from the side it had no index on. Here the addresses a page
/// mentions are read a few queries at a time, and every bubble after that is a hash lookup.
#[derive(Default)]
struct People {
    /// Normalized jid -> both name states and their ordering metadata.
    names: HashMap<String, NameRow>,
    /// jid -> cached picture path ('' when they have none)
    pictures: HashMap<String, String>,
    /// LID -> phone number, digits only
    numbers: HashMap<String, String>,
    /// an address -> the chat it belongs to
    canonical: HashMap<String, String>,
    /// a chat -> the other addresses it answers on
    alternates: HashMap<String, Vec<String>>,
}

/// How many ids one statement carries: well under SQLite's parameter limit, so a page of a chat
/// or the whole chat list is a handful of statements.
const ADDRESSES_PER_QUERY: usize = 400;

/// `?,?,?` for an IN list of `n`.
fn placeholders(n: usize) -> String {
    let mut out = String::with_capacity(n * 2);
    for i in 0..n {
        if i > 0 {
            out.push(',');
        }
        out.push('?');
    }
    out
}

impl People {
    /// What a page needs about `jids`: their whole identity components, names, pictures and
    /// numbers. The frontier walk is batched and cycle-safe; a normal LID/PN pair needs one
    /// alias query, while a legacy chain takes one more query per link instead of being truncated.
    fn load(db: &Connection, jids: &[String]) -> Self {
        let mut people = People::default();
        let mut wanted = Vec::with_capacity(jids.len());
        let mut seen = HashSet::new();
        for jid in jids {
            let jid = normalize_jid(jid);
            if !jid.is_empty() && seen.insert(jid.clone()) {
                wanted.push(jid);
            }
        }
        if wanted.is_empty() {
            return people;
        }

        let mut frontier = wanted.clone();
        let mut links = HashSet::new();
        while !frontier.is_empty() {
            let mut next = Vec::new();
            for chunk in frontier.chunks(ADDRESSES_PER_QUERY) {
                let list = placeholders(chunk.len());
                let sql = format!("SELECT alt, chat_id FROM aliases WHERE alt IN ({list}) OR chat_id IN ({list})");
                let Ok(mut stmt) = db.prepare_cached(&sql) else { continue };
                let args: Vec<&str> = chunk.iter().map(String::as_str).collect();
                let rows = stmt
                    .query_map(
                        params_from_iter(args.iter().copied().chain(args.iter().copied())),
                        |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)),
                    )
                    .map(|rows| rows.flatten().collect::<Vec<_>>())
                    .unwrap_or_default();
                for (alt, chat_id) in rows {
                    let alt = normalize_jid(&alt);
                    let chat_id = normalize_jid(&chat_id);
                    for address in [&alt, &chat_id] {
                        if seen.insert(address.clone()) {
                            next.push(address.clone());
                        }
                    }
                    links.insert((alt, chat_id));
                }
            }
            frontier = next;
        }

        let mut addresses: Vec<String> = seen.into_iter().collect();
        addresses.sort();
        let mut links: Vec<(String, String)> = links.into_iter().collect();
        links.sort();
        let mut directed = HashMap::new();
        let mut adjacency: HashMap<String, Vec<String>> = HashMap::new();
        for (alt, chat_id) in links {
            directed.insert(alt.clone(), chat_id.clone());
            adjacency.entry(alt.clone()).or_default().push(chat_id.clone());
            adjacency.entry(chat_id).or_default().push(alt);
        }
        for adjacent in adjacency.values_mut() {
            adjacent.sort();
            adjacent.dedup();
        }

        // Every member gets the same sorted component, so fallback never depends on which side
        // of an alias a row happened to be read from.
        let mut visited = HashSet::new();
        for address in &addresses {
            if !visited.insert(address.clone()) {
                continue;
            }
            let mut component = Vec::new();
            let mut queue = vec![address.clone()];
            while let Some(current) = queue.pop() {
                component.push(current.clone());
                for next in adjacency.get(&current).into_iter().flatten() {
                    if visited.insert(next.clone()) {
                        queue.push(next.clone());
                    }
                }
            }
            component.sort();
            component.dedup();
            for member in &component {
                people.alternates.insert(
                    member.clone(),
                    component.iter().filter(|other| *other != member).cloned().collect(),
                );
            }
        }

        // Keep the directed chat root separately from the undirected identity component. Legacy
        // cycles use the same smallest-member rule as Store::canonical.
        for address in &addresses {
            let mut path: Vec<String> = Vec::new();
            let mut current = address.clone();
            let root = loop {
                if let Some(start) = path.iter().position(|item| item == &current) {
                    break path[start..].iter().min().expect("the cycle is not empty").clone();
                }
                path.push(current.clone());
                match directed.get(&current) {
                    Some(next) if next != &current => current = next.clone(),
                    _ => break current,
                }
            };
            people.canonical.insert(address.clone(), root);
        }

        for chunk in addresses.chunks(ADDRESSES_PER_QUERY) {
            let list = placeholders(chunk.len());
            let args: Vec<&str> = chunk.iter().map(String::as_str).collect();
            let names = format!(
                "SELECT jid, full_name, push_name,
                        full_name_ts, full_name_source, full_name_priority,
                        push_name_ts, push_name_source, push_name_priority
                 FROM names WHERE jid IN ({list})"
            );
            if let Ok(mut stmt) = db.prepare_cached(&names) {
                let rows = stmt
                    .query_map(params_from_iter(args.iter().copied()), |r| {
                        Ok((
                            r.get::<_, String>(0)?,
                            NameRow {
                                full_name: r.get(1)?,
                                push_name: r.get(2)?,
                                full_name_ts: r.get(3)?,
                                full_name_source: r.get(4)?,
                                full_name_priority: r.get(5)?,
                                push_name_ts: r.get(6)?,
                                push_name_source: r.get(7)?,
                                push_name_priority: r.get(8)?,
                            },
                        ))
                    })
                    .map(|rows| rows.flatten().collect::<Vec<_>>())
                    .unwrap_or_default();
                for (jid, row) in rows {
                    people.names.insert(normalize_jid(&jid), row);
                }
            }
            let pictures = format!("SELECT jid, path FROM avatars WHERE jid IN ({list})");
            if let Ok(mut stmt) = db.prepare_cached(&pictures) {
                let rows = stmt
                    .query_map(params_from_iter(args.iter().copied()), |r| {
                        Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?))
                    })
                    .map(|rows| rows.flatten().collect::<Vec<_>>())
                    .unwrap_or_default();
                people.pictures.extend(rows.into_iter().map(|(jid, path)| (normalize_jid(&jid), path)));
            }
            let numbers = format!("SELECT lid, number FROM numbers WHERE lid IN ({list})");
            if let Ok(mut stmt) = db.prepare_cached(&numbers) {
                let rows = stmt
                    .query_map(params_from_iter(args.iter().copied()), |r| {
                        Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?))
                    })
                    .map(|rows| rows.flatten().collect::<Vec<_>>())
                    .unwrap_or_default();
                people.numbers.extend(rows.into_iter().map(|(jid, number)| (normalize_jid(&jid), number)));
            }
        }
        people
    }

    /// Every address in this identity component, in a stable order.
    fn addresses(&self, jid: &str) -> Vec<String> {
        let jid = normalize_jid(jid);
        let mut addresses = vec![jid.clone()];
        addresses.extend(self.canonical.get(&jid).cloned());
        addresses.extend(self.alternates.get(&jid).into_iter().flatten().cloned());
        addresses.sort();
        addresses.dedup();
        addresses
    }

    /// The winning state for one kind of name. Full and push states are deliberately independent:
    /// one alias can carry the address-book name while another carries the newest pushname.
    fn best_state<'a>(&'a self, jid: &str, kind: NameKind) -> Option<NameState<'a>> {
        self.addresses(jid)
            .into_iter()
            .filter_map(|address| self.names.get(&address)?.state(kind, &address))
            .max()
    }

    /// The single presentation shared by chat rows, contact rows, bubbles and labels.
    fn presentation(&self, jid: &str, fallback_push: &str) -> NamePresentation {
        let jid = normalize_jid(jid);
        let full = self.best_state(&jid, NameKind::Full);
        let push = self.best_state(&jid, NameKind::Push);
        let full_name = full
            .as_ref()
            .filter(|state| !state.value.is_empty())
            .map(|state| state.value.to_string())
            .unwrap_or_default();
        let push_name = push
            .as_ref()
            .filter(|state| !state.value.is_empty())
            .map(|state| state.value.to_string());
        let mut presentation = NamePresentation {
            full_name: full_name.clone(),
            push_name,
            ..Default::default()
        };
        if !full_name.is_empty() {
            presentation.name = full_name;
        } else if let Some(state) = push {
            // An explicit empty push state is a tombstone: do not resurrect an older alias value
            // or the cached pushname on an old message through fallback_push.
            if !state.value.is_empty() {
                presentation.name = state.value.to_string();
                presentation.push_selected = true;
            }
        } else if !fallback_push.is_empty() {
            presentation.name = fallback_push.to_string();
            presentation.push_selected = true;
        }
        if presentation.name.is_empty() {
            presentation.name = match self.phone(&jid) {
                Some(number) => format_phone(&number),
                None => pretty_jid(&jid),
            };
        }
        presentation
    }

    /// What to call someone: your address book, then the name they gave themselves, then their
    /// number — and whether the answer is the name they chose, not one of yours.
    fn named(&self, jid: &str, fallback_push: &str) -> (String, bool) {
        let presentation = self.presentation(jid, fallback_push);
        (presentation.name, presentation.push_selected)
    }

    /// The name beside what they said: a name they chose is marked "~name", as WhatsApp marks
    /// someone who isn't in your address book.
    fn label(&self, jid: &str, fallback_push: &str) -> String {
        let presentation = self.presentation(jid, fallback_push);
        if presentation.push_selected {
            format!("~{}", presentation.name)
        } else {
            presentation.name
        }
    }

    /// Someone's cached picture, under whichever of their addresses it was stored.
    fn picture(&self, jid: &str) -> Option<String> {
        let jid = normalize_jid(jid);
        [Some(jid.clone()), self.canonical.get(&jid).cloned(), self.other_address(&jid)]
            .into_iter()
            .flatten()
            .find_map(|address| self.pictures.get(&address).filter(|path| !path.is_empty()).cloned())
    }

    /// A 1:1 chat's other address (its LID when it's kept by number, or the reverse), when known.
    fn other_address(&self, chat_id: &str) -> Option<String> {
        let chat_id = normalize_jid(chat_id);
        let server = chat_id.split_once('@').map(|(_, server)| server);
        self.alternates
            .get(&chat_id)?
            .iter()
            .find(|alt| {
                alt.split_once('@').map(|(_, server)| server) != server
                    && (alt.ends_with("@lid") || alt.ends_with("@s.whatsapp.net"))
            })
            .cloned()
            .map(|alt| normalize_jid(&alt))
    }

    /// The phone number behind an address: its own user part, or for a LID the number it maps to.
    fn phone(&self, jid: &str) -> Option<String> {
        let jid = normalize_jid(jid);
        let number = if jid.ends_with("@s.whatsapp.net") {
            jid.clone()
        } else if jid.ends_with("@lid") {
            self.alternates
                .get(&jid)
                .and_then(|alts| alts.iter().find(|alt| alt.ends_with("@s.whatsapp.net")).cloned())
                .or_else(|| self.canonical.get(&jid).filter(|chat| chat.ends_with("@s.whatsapp.net")).cloned())
                .or_else(|| self.numbers.get(&jid).map(|number| format!("{number}@s.whatsapp.net")))?
        } else {
            return None;
        };
        let user = number.split('@').next()?.split(':').next()?;
        user.chars().all(|c| c.is_ascii_digit()).then(|| user.to_string())
    }
}

/// What a message replies to: the quoted message itself when it's still here, else only what
/// the quote recorded of it.
struct Quoted {
    quoted_id: String,
    /// from_me, sender, push name, kind, text, file name, when the quoted message is stored.
    stored: Option<(bool, String, String, String, String, String)>,
    /// The quote's own account of it: who sent it, and what it said.
    sender: String,
    kind: String,
    text: String,
    file_name: String,
    thumb: Option<Vec<u8>>,
}

/// Pseudo chat id the favourite stickers' files are stored under.
pub const FAVORITES: &str = "favorites";

const RECENTS_INITIALIZED: &str = "recent_stickers_initialized_v2";

#[derive(Clone, Copy, PartialEq, Eq)]
enum RecentRecordMode {
    /// A real send, or the ordered initial replay: decay the other entries.
    Send,
    /// A newly discovered history row after initialization: never decay in arrival order.
    CatchUp,
}

/// The favourite-sticker panel collection has attachment rows but no message or real JID behind them.
pub fn is_sticker_collection(chat_id: &str) -> bool {
    chat_id == FAVORITES
}

/// What a history entry made from a chat's call message is called: this, the chat, `|`, the message.
const CHAT_CALL: &str = "msg:";

/// A call as read from the tables: id, time, seconds, incoming, video, result, group, peers.
type CallRow = (String, i64, i64, bool, bool, String, String, String);

/// One call in the history. `peers`: everyone else in it (JIDs); `result`: connected |
/// missed | rejected | cancelled | elsewhere | failed.
pub struct CallEntry {
    pub id: String,
    pub ts: i64,
    pub duration: i64,
    pub incoming: bool,
    pub video: bool,
    pub result: String,
    pub group_jid: String,
    pub peers: Vec<String>,
}

pub struct ChatMeta<'a> {
    pub id: &'a str,
    pub name: &'a str,
    pub is_group: bool,
    pub unread: u32,
    /// Pin time (Unix seconds), 0 when not pinned.
    pub pinned: i64,
    pub archived: bool,
    pub mute_end: i64,
}

const SCHEMA: &str = "
CREATE TABLE IF NOT EXISTS chats(
    id       TEXT PRIMARY KEY,
    name     TEXT NOT NULL DEFAULT '',
    is_group INTEGER NOT NULL,
    unread   INTEGER NOT NULL DEFAULT 0,
    pinned   INTEGER NOT NULL DEFAULT 0,
    archived INTEGER NOT NULL DEFAULT 0,
    mute_end INTEGER NOT NULL DEFAULT 0,
    last_ts  INTEGER NOT NULL DEFAULT 0
);
CREATE TABLE IF NOT EXISTS messages(
    chat_id   TEXT NOT NULL,
    id        TEXT NOT NULL,
    from_me   INTEGER NOT NULL,
    sender    TEXT NOT NULL,
    push_name TEXT NOT NULL DEFAULT '',
    ts        INTEGER NOT NULL,
    kind      TEXT NOT NULL,
    text      TEXT NOT NULL,
    file_name TEXT NOT NULL DEFAULT '',
    status    INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(chat_id, id)
);
CREATE INDEX IF NOT EXISTS messages_by_time ON messages(chat_id, ts);
-- push_name: what the person calls themselves; full_name: your address-book name.
-- Empty values are timestamped tombstones. Source priority breaks equal-time ties; the value
-- itself is the final deterministic tie-break before People applies the address as one more.
CREATE TABLE IF NOT EXISTS names(
    jid                TEXT PRIMARY KEY,
    push_name          TEXT NOT NULL DEFAULT '',
    full_name          TEXT NOT NULL DEFAULT '',
    full_name_ts       INTEGER NOT NULL DEFAULT 0,
    full_name_source   TEXT NOT NULL DEFAULT '',
    full_name_priority INTEGER NOT NULL DEFAULT 0,
    push_name_ts       INTEGER NOT NULL DEFAULT 0,
    push_name_source   TEXT NOT NULL DEFAULT '',
    push_name_priority INTEGER NOT NULL DEFAULT 0
);
-- Profile pictures cached on disk. path = '' means the chat has no (visible) picture.
CREATE TABLE IF NOT EXISTS avatars(
    jid        TEXT PRIMARY KEY,
    picture_id TEXT NOT NULL DEFAULT '',
    path       TEXT NOT NULL DEFAULT '',
    checked_at INTEGER NOT NULL DEFAULT 0
);
-- Attachments: the CDN reference needed to download later, plus the local file once fetched.
CREATE TABLE IF NOT EXISTS media(
    chat_id         TEXT NOT NULL,
    message_id      TEXT NOT NULL,
    media_type      TEXT NOT NULL,
    direct_path     TEXT NOT NULL,
    media_key       BLOB NOT NULL,
    file_sha256     BLOB NOT NULL,
    file_enc_sha256 BLOB NOT NULL,
    file_length     INTEGER NOT NULL,
    mimetype        TEXT NOT NULL DEFAULT '',
    width           INTEGER NOT NULL DEFAULT 0,
    height          INTEGER NOT NULL DEFAULT 0,
    seconds         INTEGER NOT NULL DEFAULT 0,
    waveform        BLOB,
    url             TEXT NOT NULL DEFAULT '',
    media_key_timestamp INTEGER NOT NULL DEFAULT 0,
    sticker_sent_ts INTEGER NOT NULL DEFAULT 0,
    animated        INTEGER NOT NULL DEFAULT 0,
    is_lottie       INTEGER NOT NULL DEFAULT 0,
    emojis          TEXT NOT NULL DEFAULT '[]',
    accessibility_label TEXT NOT NULL DEFAULT '',
    is_avatar       INTEGER NOT NULL DEFAULT 0,
    is_ai_sticker   INTEGER NOT NULL DEFAULT 0,
    premium         INTEGER NOT NULL DEFAULT 0,
    reuploaded      INTEGER NOT NULL DEFAULT 0,
    path            TEXT NOT NULL DEFAULT '',
    PRIMARY KEY(chat_id, message_id)
);
-- A chat can be addressed by phone-number JID or by LID; both map to one chat id.
CREATE TABLE IF NOT EXISTS aliases(
    alt     TEXT PRIMARY KEY,
    chat_id TEXT NOT NULL
);
-- An address is looked up both ways: which chat a number or LID belongs to, and which other
-- addresses a chat answers on. Every one of those lookups reads this table from the chat side.
CREATE INDEX IF NOT EXISTS aliases_by_chat ON aliases(chat_id);
-- Reactions: one per person per message. reactor = 'me' for yours.
CREATE TABLE IF NOT EXISTS reactions(
    chat_id    TEXT NOT NULL,
    message_id TEXT NOT NULL,
    reactor    TEXT NOT NULL,
    emoji      TEXT NOT NULL,
    ts         INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY(chat_id, message_id, reactor)
);
-- Phone numbers behind LIDs, for showing +44 20 7946 0123 (display only).
CREATE TABLE IF NOT EXISTS numbers(
    lid    TEXT PRIMARY KEY,
    number TEXT NOT NULL
);
-- Replies: the message each one quotes, as the quote itself described it.
CREATE TABLE IF NOT EXISTS quotes(
    chat_id    TEXT NOT NULL,
    message_id TEXT NOT NULL,
    quoted_id  TEXT NOT NULL,
    sender     TEXT NOT NULL DEFAULT '',
    kind       TEXT NOT NULL DEFAULT '',
    text       TEXT NOT NULL DEFAULT '',
    file_name  TEXT NOT NULL DEFAULT '',
    PRIMARY KEY(chat_id, message_id)
);

-- Polls: the secret their votes are encrypted with, and who created them (me = you).
CREATE TABLE IF NOT EXISTS polls(
    chat_id    TEXT NOT NULL,
    message_id TEXT NOT NULL,
    secret     BLOB NOT NULL,
    creator    TEXT NOT NULL,
    PRIMARY KEY(chat_id, message_id)
);

-- Each voter current choice (JSON array of option names; me = you). Newer votes replace older.
CREATE TABLE IF NOT EXISTS poll_votes(
    chat_id    TEXT NOT NULL,
    message_id TEXT NOT NULL,
    voter      TEXT NOT NULL,
    options    TEXT NOT NULL,
    ts         INTEGER NOT NULL,
    PRIMARY KEY(chat_id, message_id, voter)
);

-- Who got / read your messages (Message info): one row per person, the furthest status.
CREATE TABLE IF NOT EXISTS receipts(
    chat_id    TEXT NOT NULL,
    message_id TEXT NOT NULL,
    user       TEXT NOT NULL,
    status     INTEGER NOT NULL,
    ts         INTEGER NOT NULL,
    PRIMARY KEY(chat_id, message_id, user)
);
-- Favourite stickers, synced from the phone. Their files live in media under
-- chat_id FAVORITES, message_id = key.
CREATE TABLE IF NOT EXISTS favorite_stickers(
    key TEXT PRIMARY KEY,
    ts  INTEGER NOT NULL
);
-- Web's dedicated recent-sticker collection: 32 rows, weight first, then recency.
CREATE TABLE IF NOT EXISTS recent_stickers(
    key TEXT PRIMARY KEY,
    chat_id TEXT NOT NULL,
    message_id TEXT NOT NULL,
    ts INTEGER NOT NULL,
    weight REAL NOT NULL DEFAULT 1
);
CREATE INDEX IF NOT EXISTS recent_stickers_order ON recent_stickers(weight DESC, ts DESC);
-- Per-kind details (JSON: map pin, contact numbers, poll options, link card...) and the
-- sender's JPEG preview.
CREATE TABLE IF NOT EXISTS extras(
    chat_id    TEXT NOT NULL,
    message_id TEXT NOT NULL,
    thumb      BLOB,
    data       TEXT NOT NULL DEFAULT '',
    PRIMARY KEY(chat_id, message_id)
);
";

const CHAT_SELECT: &str = "
SELECT c.id, c.name, c.is_group, c.unread, c.pinned, c.archived, c.mute_end, c.last_ts,
       m.kind, m.text, m.file_name, m.from_me, m.status, m.sender, m.push_name,
       a.path, c.blocked, '' AS pinned_msg, c.ephemeral, c.marked_unread, e.data
FROM chats c
LEFT JOIN messages m ON m.rowid = (
    SELECT rowid FROM messages WHERE chat_id = c.id ORDER BY ts DESC, rowid DESC LIMIT 1)
LEFT JOIN avatars a ON a.jid = c.id
LEFT JOIN extras e ON e.chat_id = c.id AND e.message_id = m.id
";

/// Column order shared by every query that reads a full media row.
const MEDIA_COLUMNS: &str = "media_type, direct_path, media_key, file_sha256, file_enc_sha256, file_length, mimetype, path,
    width, height, seconds, waveform, url, media_key_timestamp, sticker_sent_ts, animated, is_lottie,
    emojis, accessibility_label, is_avatar, is_ai_sticker, premium, reuploaded";

/// A media row as its Media and saved-file path, for the queries that select MEDIA_COLUMNS.
fn media_from_row(r: &rusqlite::Row) -> rusqlite::Result<(Media, String)> {
    let media_type: String = r.get(0)?;
    let emojis: String = r.get(17)?;
    Ok((
        Media {
            media_type: match media_type.as_str() {
                "image" => "image",
                "video" => "video",
                "audio" => "audio",
                "sticker" => "sticker",
                // A sticker's sound: its own kind, because the kind decides which key derives it
                // and falling through to a document decrypted it to bytes that failed validation.
                "sticker_audio" => "sticker_audio",
                _ => "document",
            },
            direct_path: r.get(1)?,
            media_key: r.get(2)?,
            file_sha256: r.get(3)?,
            file_enc_sha256: r.get(4)?,
            file_length: r.get::<_, i64>(5)? as u64,
            mimetype: r.get(6)?,
            width: r.get(8)?,
            height: r.get(9)?,
            seconds: r.get(10)?,
            waveform: r.get::<_, Option<Vec<u8>>>(11)?.unwrap_or_default(),
            url: r.get(12)?,
            media_key_timestamp: r.get(13)?,
            sticker_sent_ts: r.get(14)?,
            animated: r.get::<_, i64>(15)? != 0,
            is_lottie: r.get::<_, i64>(16)? != 0,
            emojis: serde_json::from_str(&emojis).unwrap_or_default(),
            accessibility_label: r.get(18)?,
            is_avatar: r.get::<_, i64>(19)? != 0,
            is_ai_sticker: r.get::<_, i64>(20)? != 0,
            premium: r.get(21)?,
            reuploaded: r.get::<_, i64>(22)? != 0,
        },
        r.get(7)?,
    ))
}

impl Store {
    pub fn open(path: &std::path::Path) -> rusqlite::Result<Self> {
        let db = Connection::open(path)?;
        db.pragma_update(None, "journal_mode", "WAL")?;
        db.pragma_update(None, "synchronous", "NORMAL")?;
        // Keep the store's pages to hand: a 32 MB page cache, and the file itself mapped into the
        // process, so a page of a chat comes out of memory instead of a syscall per page. A page
        // of a busy chat is a scattered read of a few hundred rows across the message table.
        db.pragma_update(None, "cache_size", -32_768)?;
        db.pragma_update(None, "mmap_size", 268_435_456)?;
        db.pragma_update(None, "temp_store", "MEMORY")?;
        // A write that finds another one in flight waits its turn instead of failing on the spot:
        // the app-state replay writes hundreds of names in a burst while media, avatars and
        // messages are being stored beside it, and a refused write here is a contact that stays a
        // number (or a message that never appears) with nothing said about it.
        db.busy_timeout(std::time::Duration::from_secs(10))?;
        // This app has no deployed users. Version 1 replaced the old single-ID pin table;
        // version 2 replaced the identity cache rather than migrating unversioned names; version
        // 3 replaces unreleased sticker metadata rather than ALTERing it into the new shape;
        // version 4 replaces channel rows whose preview was a bare, unlocalizable string.
        let version = db.pragma_query_value(None, "user_version", |row| row.get::<_, i64>(0))?;
        let reset_pins = version < 1;
        let reset_identities = version < 2;
        let reset_stickers = version < 3;
        let reset_channels = version < 4;
        if reset_pins {
            db.execute_batch("DROP TABLE IF EXISTS pins;")?;
        }
        if reset_identities {
            db.execute_batch("DROP TABLE IF EXISTS names; DROP TABLE IF EXISTS aliases; DROP TABLE IF EXISTS numbers;")?;
        }
        if reset_stickers {
            db.execute_batch(
                "DROP TABLE IF EXISTS media;
                 DROP TABLE IF EXISTS recent_stickers;
                 DROP TABLE IF EXISTS favorite_stickers;",
            )?;
        }
        if reset_channels {
            db.execute_batch("DROP TABLE IF EXISTS channels;")?;
        }
        db.execute_batch(SCHEMA)?;
        // Columns added later; "duplicate column" once they exist is fine.
        for sql in [
            "ALTER TABLE chats ADD COLUMN blocked INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE chats ADD COLUMN pinned_msg TEXT NOT NULL DEFAULT ''",
            "ALTER TABLE messages ADD COLUMN starred INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE messages ADD COLUMN edited INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE receipts ADD COLUMN delivered_ts INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE messages ADD COLUMN forwarded INTEGER NOT NULL DEFAULT 0",
            // Disappearing messages: the chat's timer (seconds, 0 off) and when each message goes.
            "ALTER TABLE chats ADD COLUMN ephemeral INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE messages ADD COLUMN expires_at INTEGER NOT NULL DEFAULT 0",
            // "Mark as unread" (a dot, no count), apart from real unread messages.
            "ALTER TABLE chats ADD COLUMN marked_unread INTEGER NOT NULL DEFAULT 0",
            // Everyone you've blocked, whether or not there's a chat with them (New chat marks them).
            "CREATE TABLE IF NOT EXISTS blocklist(id TEXT PRIMARY KEY)",
            "INSERT OR IGNORE INTO blocklist SELECT id FROM chats WHERE blocked = 1",
            // Pinned messages: the parent and the pin operation are different keys. UNPIN and
            // expiry are timestamped tombstones, so an older replay cannot resurrect a pin.
            "CREATE TABLE IF NOT EXISTS pins(
                chat_id TEXT NOT NULL, message_id TEXT NOT NULL,
                event_id TEXT NOT NULL DEFAULT '', parent_key TEXT NOT NULL DEFAULT '', event_key TEXT NOT NULL DEFAULT '',
                pin_type INTEGER NOT NULL DEFAULT 1, pinned_at INTEGER NOT NULL, expires_at INTEGER NOT NULL DEFAULT 0,
                duration_seconds INTEGER, sender_timestamp_ms INTEGER NOT NULL DEFAULT 0,
                server_timestamp_ms INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(chat_id, message_id))",
            "CREATE INDEX IF NOT EXISTS pins_by_chat_state ON pins(chat_id, pin_type, pinned_at DESC)",
            // The call history: from the phone (history sync, app state) and calls made here.
            // `peers`: everyone else in the call, comma-separated JIDs.
            "CREATE TABLE IF NOT EXISTS call_log(id TEXT PRIMARY KEY, ts INTEGER NOT NULL, duration INTEGER NOT NULL DEFAULT 0,
                                                  incoming INTEGER NOT NULL, video INTEGER NOT NULL, result TEXT NOT NULL,
                                                  group_jid TEXT NOT NULL DEFAULT '', peers TEXT NOT NULL DEFAULT '')",
            "CREATE INDEX IF NOT EXISTS call_log_ts ON call_log(ts DESC)",
            // Favourite chats, as the phone lists them (its ids, in its order).
            "CREATE TABLE IF NOT EXISTS favorite_chats(jid TEXT PRIMARY KEY, pos INTEGER NOT NULL)",
            // Calls taken out of the Calls page that live on as messages in a chat.
            "CREATE TABLE IF NOT EXISTS call_log_hidden(id TEXT PRIMARY KEY)",
            // Status updates you've looked at (status.rs).
            "CREATE TABLE IF NOT EXISTS status_seen(id TEXT PRIMARY KEY)",
            // The channels you follow (channels.rs): each as its JSON, and when you last opened it.
            "CREATE TABLE IF NOT EXISTS channels(id TEXT PRIMARY KEY, data TEXT NOT NULL, seen_ts INTEGER NOT NULL DEFAULT 0, pos INTEGER NOT NULL DEFAULT 0)",
            // Group receipts once saved under the group instead of the person.
            "DELETE FROM receipts WHERE chat_id LIKE '%@g.us' AND user = chat_id",
        ] {
            let _ = db.execute(sql, []);
        }
        if version < 4 {
            db.pragma_update(None, "user_version", 4)?;
        }
        let store = Self {
            db,
            me: Vec::new(),
            present: std::sync::Mutex::new(HashSet::new()),
            batch_error: std::cell::RefCell::new(None),
        };
        store.merge_split_chats();
        Ok(store)
    }

    /// Runs `f` inside one transaction (history chunks insert thousands of rows). Closure,
    /// begin, and commit failures roll back and are reported. Write failures are also rolled
    /// back when the call site routes them through `write_recorded` into `batch_error`; an
    /// a call site that still discards its SQL error is outside that guarantee.
    pub fn batch<T>(&self, f: impl FnOnce(&Self) -> Result<T, String>) -> Result<T, String> {
        // A failure remembered from a write outside any batch must not poison this one.
        let _ = self.batch_error.borrow_mut().take();
        self.db.execute_batch("BEGIN").map_err(|e| e.to_string())?;
        let out = f(self);
        // A write whose signature returns `()` cannot hand its error back through the closure;
        // one remembered during the run fails the whole chunk instead of committing it half-done.
        let recorded = self.batch_error.borrow_mut().take();
        match out {
            Ok(out) => {
                if let Some(e) = recorded {
                    let _ = self.db.execute_batch("ROLLBACK");
                    return Err(e);
                }
                match self.db.execute_batch("COMMIT") {
                    Ok(()) => Ok(out),
                    Err(e) => {
                        let _ = self.db.execute_batch("ROLLBACK");
                        Err(e.to_string())
                    }
                }
            }
            Err(e) => {
                let _ = self.db.execute_batch("ROLLBACK");
                Err(e)
            }
        }
    }

    /// Remembers the first failure of a write whose signature returns `()`, so an enclosing
    /// `batch` can roll back and report it. Outside a batch the failure is only logged; the
    /// slot is cleared at the next BEGIN.
    fn note_error(&self, e: rusqlite::Error) {
        log::warn!("store write failed: {e}");
        let mut slot = self.batch_error.borrow_mut();
        if slot.is_none() {
            *slot = Some(e.to_string());
        }
    }

    /// A write whose callers cannot receive its error: any failure is remembered for `batch`
    /// and counts as zero rows affected, so an enclosing batch rolls back and reports it
    /// instead of committing a partial chunk. Accepts exactly what `Connection::execute` takes.
    fn write_recorded<P: rusqlite::Params>(&self, sql: &str, params: P) -> usize {
        match self.db.execute(sql, params) {
            Ok(n) => n,
            Err(e) => {
                self.note_error(e);
                0
            }
        }
    }

    /// The multi-statement form of `write_recorded`.
    fn write_recorded_batch(&self, sql: &str) {
        if let Err(e) = self.db.execute_batch(sql) {
            self.note_error(e);
        }
    }

    // ───────────── Writes ─────────────

    pub fn add_alias(&self, alt: &str, chat_id: &str) {
        let alt = normalize_jid(alt);
        let chat_id = normalize_jid(chat_id);
        self.add_alias_normalized(&alt, &chat_id);
    }

    fn add_alias_normalized(&self, alt: &str, chat_id: &str) {
        if alt.is_empty() || alt == chat_id {
            return;
        }
        // Links are written between the roots of the alias graph as it stands, never between
        // the plain addresses: writing aliases[alt] = chat_id between non-roots built chains
        // (A->B->C) that a one-level canonical() could not follow, and writing both directions
        // built cycles (P<->L). Everything that pointed at the absorbed root is flattened onto
        // the survivor, so the graph stays a star.
        let (mut from, mut into) = (self.canonical(alt), self.canonical(chat_id));
        if from == into {
            // Already one root: no second link is written — that is what would close a cycle.
            // A chat can still live under a non-root address (an alias written before either
            // chat existed, then a chat created under the alias); the existing-survivor rule
            // moves the group onto the address that has the chat, or merges a split chat into
            // the root when the root has one too.
            for address in [alt, chat_id] {
                if address != from && self.chat_exists(address) {
                    if self.chat_exists(&from) {
                        self.merge_chat(address, &from);
                    } else {
                        self.reroot(&from, address);
                    }
                    break;
                }
            }
            return;
        }
        // The half that already has a chat keeps its id, and the alias must point at it.
        if self.chat_exists(&from) && !self.chat_exists(&into) {
            std::mem::swap(&mut from, &mut into);
        }
        // A merge that would keep one of two rows sharing a key and delete the other is
        // aborted before anything is written: no alias, no merge, and neither chat nor any
        // row is touched.
        if self.chat_exists(&from) && self.chat_exists(&into) {
            if self.messages_conflict(&from, &into) {
                log::warn!("add_alias: not linking {from} under {into}: different messages share an id under both");
                return;
            }
            if self.dependent_conflict(&from, &into) {
                log::warn!("add_alias: not linking {from} under {into}: dependent rows share a primary key under both");
                return;
            }
        }
        self.write_recorded("UPDATE aliases SET chat_id = ?2 WHERE chat_id = ?1", &[&from, &into]);
        self.write_recorded(
            "INSERT INTO aliases(alt, chat_id) VALUES(?1, ?2) ON CONFLICT(alt) DO UPDATE SET chat_id = excluded.chat_id",
            &[&from, &into],
        );
        self.write_recorded("DELETE FROM aliases WHERE alt = chat_id", []);
        // The same person under both their number and their LID: one chat, not two
        // half-chats that each miss the other's messages.
        if self.chat_exists(&from) {
            self.merge_chat(&from, &into);
        }
    }

    /// Moves a group whose root never got a chat onto the member that has one: everything that
    /// pointed at the old root is repointed at the survivor, the old root becomes its alias,
    /// and the self-reference the repointing leaves behind is dropped.
    fn reroot(&self, root: &str, survivor: &str) {
        self.write_recorded("UPDATE aliases SET chat_id = ?2 WHERE chat_id = ?1", &[&root, &survivor]);
        self.write_recorded(
            "INSERT INTO aliases(alt, chat_id) VALUES(?1, ?2) ON CONFLICT(alt) DO UPDATE SET chat_id = excluded.chat_id",
            &[&root, &survivor],
        );
        self.write_recorded("DELETE FROM aliases WHERE alt = chat_id", []);
    }

    /// Whether merging `from` into `into` would silently drop a message: the same id stored
    /// under both with different content. `UPDATE OR IGNORE` keeps the target's row and the
    /// delete after it drops the source's. A check that itself fails answers yes — an
    /// unverified merge is not allowed to delete. `sender` and `push_name` are compared in a
    /// group, where the sender is part of the message's full key — two participants can share
    /// an id — and skipped only in a 1:1 chat, where they are just address forms of the same
    /// person (number vs LID); flagging those there would abort every legitimate cross-form
    /// merge, pin merging included.
    fn messages_conflict(&self, from: &str, into: &str) -> bool {
        let sender = if from.ends_with("@g.us") || into.ends_with("@g.us") {
            " OR f.sender != i.sender OR f.push_name != i.push_name"
        } else {
            ""
        };
        let conflicts = self
            .db
            .prepare(&format!(
                "SELECT f.id FROM messages f JOIN messages i ON i.chat_id = ?2 AND i.id = f.id
                 WHERE f.chat_id = ?1 AND (
                    f.from_me != i.from_me OR f.ts != i.ts OR f.kind != i.kind OR f.text != i.text
                    OR f.file_name != i.file_name OR f.status != i.status OR f.starred != i.starred
                    OR f.edited != i.edited OR f.forwarded != i.forwarded OR f.expires_at != i.expires_at{sender})"
            ))
            .and_then(|mut stmt| {
                stmt.query_map([from, into], |r| r.get::<_, String>(0))
                    .map(|rows| rows.flatten().collect::<Vec<String>>())
            });
        match conflicts {
            Ok(ids) => !ids.is_empty(),
            Err(e) => {
                self.note_error(e);
                true
            }
        }
    }

    /// Whether any dependent row shares its primary key under both chats. On a shared key
    /// `UPDATE OR IGNORE` keeps the target's row and the delete after it drops the source's;
    /// proving a winner needs per-table rules (reactions and poll_votes are newer-wins,
    /// receipts keep the furthest status, media carries local download state), so until those
    /// exist any shared key — even an identical row — aborts the merge with every row left
    /// intact. Pins are not listed: merge_pins proves a winner by operation ordering. A check
    /// that itself fails answers yes and is remembered for `batch`.
    fn dependent_conflict(&self, from: &str, into: &str) -> bool {
        for (table, key) in [
            ("media", "message_id"),
            ("quotes", "message_id"),
            ("reactions", "message_id, reactor"),
            ("extras", "message_id"),
            ("polls", "message_id"),
            ("poll_votes", "message_id, voter"),
            ("receipts", "message_id, user"),
        ] {
            let join = key.split(", ").map(|column| format!("i.{column} = f.{column}")).collect::<Vec<_>>().join(" AND ");
            let sql = format!("SELECT 1 FROM {table} f JOIN {table} i ON i.chat_id = ?2 AND {join} WHERE f.chat_id = ?1 LIMIT 1");
            match self.db.query_row(&sql, [from, into], |_| Ok(())) {
                Ok(()) => return true,
                Err(rusqlite::Error::QueryReturnedNoRows) => {}
                Err(e) => {
                    self.note_error(e);
                    return true;
                }
            }
        }
        false
    }

    /// Whether the file a stored path points at is there; what `present` remembers.
    fn file_present(&self, path: &str) -> bool {
        if self.present.lock().map(|known| known.contains(path)).unwrap_or(false) {
            return true;
        }
        if !std::path::Path::new(path).exists() {
            return false;
        }
        if let Ok(mut known) = self.present.lock() {
            if known.len() < 8192 { known.insert(path.to_string()); }
        }
        true
    }

    fn chat_exists(&self, id: &str) -> bool {
        self.db.query_row("SELECT 1 FROM chats WHERE id = ?1", [id], |_| Ok(())).is_ok()
    }

    /// Moves everything stored under `from` into `into` and drops `from`.
    fn merge_chat(&self, from: &str, into: &str) {
        if from == into || !self.chat_exists(into) {
            return;
        }
        // UPDATE OR IGNORE keeps the target's row on a primary-key conflict and the delete
        // after it drops the source's; when the two rows are different messages that is silent
        // data loss, so the merge is aborted with both chats and every row left intact.
        if self.messages_conflict(from, into) {
            log::warn!("merge_chat: aborting {from} -> {into}: different messages share an id under both; nothing was deleted");
            return;
        }
        if self.dependent_conflict(from, into) {
            log::warn!("merge_chat: aborting {from} -> {into}: dependent rows share a primary key under both; nothing was deleted");
            return;
        }
        // Receipts join the move only behind the preflight: with no shared key the UPDATE
        // cannot conflict, so nothing is dropped.
        for table in ["media", "quotes", "reactions", "extras", "polls", "poll_votes", "receipts"] {
            self.write_recorded(&format!("UPDATE OR IGNORE {table} SET chat_id = ?2 WHERE chat_id = ?1"), &[&from, &into]);
            self.write_recorded(&format!("DELETE FROM {table} WHERE chat_id = ?1"), &[&from]);
        }
        self.write_recorded("UPDATE OR IGNORE messages SET chat_id = ?2 WHERE chat_id = ?1", &[&from, &into]);
        self.write_recorded("DELETE FROM messages WHERE chat_id = ?1", &[&from]);
        self.merge_pins(from, into);
        self.write_recorded(
            "UPDATE chats SET
                last_ts = MAX(chats.last_ts, f.last_ts),
                unread  = MAX(chats.unread, f.unread),
                pinned  = MAX(chats.pinned, f.pinned),
                name    = CASE WHEN chats.name = '' THEN f.name ELSE chats.name END
             FROM (SELECT last_ts, unread, pinned, name FROM chats WHERE id = ?1) AS f
             WHERE chats.id = ?2",
            &[&from, &into],
        );
        self.write_recorded("DELETE FROM chats WHERE id = ?1", &[&from]);
        self.write_recorded("UPDATE aliases SET chat_id = ?2 WHERE chat_id = ?1", &[&from, &into]);
        self.write_recorded("DELETE FROM aliases WHERE alt = chat_id", []);
    }

    /// Merge pin rows by their operation ordering, not by which alias happened to win a SQL
    /// conflict. The complete row is retained, including its tombstone and original expiry.
    fn merge_pins(&self, from: &str, into: &str) {
        let rows: Vec<(String, String, String, String, i64, i64, i64, Option<i64>, i64, i64)> = self
            .db
            .prepare(
                "SELECT message_id, event_id, parent_key, event_key, pin_type, pinned_at, expires_at,
                        duration_seconds, sender_timestamp_ms, server_timestamp_ms FROM pins WHERE chat_id = ?1",
            )
            .and_then(|mut stmt| {
                stmt.query_map([from], |r| {
                    Ok((
                        r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?, r.get(5)?,
                        r.get(6)?, r.get(7)?, r.get(8)?, r.get(9)?,
                    ))
                })?.collect()
            })
            .unwrap_or_default();
        for (message_id, event_id, parent_key, event_key, pin_type, pinned_at, expires_at, duration, sender, server) in rows {
            let existing = self
                .db
                .query_row(
                    "SELECT event_key, sender_timestamp_ms, server_timestamp_ms FROM pins WHERE chat_id = ?1 AND message_id = ?2",
                    params![into, message_id.as_str()],
                    |r| Ok((r.get::<_, String>(0)?, r.get::<_, i64>(1)?, r.get::<_, i64>(2)?)),
                )
                .optional()
                .ok()
                .flatten();
            let replace = match existing {
                None => true,
                Some((into_key, into_sender, into_server)) => {
                    let from_order = if sender > 0 { sender } else { server };
                    let into_order = if into_sender > 0 { into_sender } else { into_server };
                    from_order > into_order || (from_order == into_order && event_key.as_str() > into_key.as_str())
                }
            };
            if replace {
                self.write_recorded(
                    "INSERT OR REPLACE INTO pins(
                        chat_id, message_id, event_id, parent_key, event_key, pin_type, pinned_at, expires_at,
                        duration_seconds, sender_timestamp_ms, server_timestamp_ms)
                     VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)",
                    params![
                        into, message_id.as_str(), event_id.as_str(), parent_key.as_str(), event_key.as_str(),
                        pin_type, pinned_at, expires_at, duration, sender, server
                    ],
                );
            }
            self.write_recorded(
                "DELETE FROM pins WHERE chat_id = ?1 AND message_id = ?2",
                params![from, message_id.as_str()],
            );
        }
        let _ = self.trim_pins(into);
    }

    /// Chats split before merging existed (an alias whose other half still has a chat row).
    fn merge_split_chats(&self) {
        let pairs: Vec<(String, String)> = self
            .db
            .prepare("SELECT a.alt, a.chat_id FROM aliases a JOIN chats c ON c.id = a.alt")
            .and_then(|mut stmt| stmt.query_map([], |r| Ok((r.get(0)?, r.get(1)?)))?.collect())
            .unwrap_or_default();
        for (from, into) in pairs {
            self.merge_chat(&from, &into);
        }
    }

    /// A chat's id followed by the other ids it is known by (number / LID).
    pub fn chat_jids(&self, chat_id: &str) -> Vec<String> {
        let chat_id = normalize_jid(chat_id);
        let mut jids = vec![chat_id.clone()];
        if let Ok(mut stmt) = self.db.prepare("SELECT alt FROM aliases WHERE chat_id = ?1") {
            if let Ok(rows) = stmt.query_map([&chat_id], |r| r.get::<_, String>(0)) {
                jids.extend(rows.flatten().map(|alt| normalize_jid(&alt)));
            }
        }
        jids
    }

    /// The chat id a JID belongs to (follows phone-number/LID aliases to the root of the alias
    /// graph). The walk is iterative because stores written before links were flattened can
    /// hold chains (A->B->C); a cycle is broken deterministically by naming its smallest
    /// member, so every address in a cycle resolves to the same id from either side.
    pub fn canonical(&self, jid: &str) -> String {
        let mut path: Vec<String> = Vec::new();
        let mut cur = normalize_jid(jid);
        loop {
            if let Some(start) = path.iter().position(|p| p == &cur) {
                return path[start..].iter().min().expect("the cycle is not empty").clone();
            }
            path.push(cur.clone());
            let next = self
                .db
                .query_row("SELECT chat_id FROM aliases WHERE alt = ?1", [&cur], |r| r.get::<_, String>(0))
                .optional()
                .ok()
                .flatten()
                .map(|next| normalize_jid(&next));
            match next {
                Some(next) if next != cur => cur = next,
                _ => return cur,
            }
        }
    }

    /// A 1:1 chat's other address (its LID when it's kept by number, or the reverse), when known.
    pub fn other_address(&self, chat_id: &str) -> Option<String> {
        let chat_id = normalize_jid(chat_id);
        self.db
            .query_row(
                "SELECT alt FROM aliases WHERE chat_id = ?1
                   AND substr(alt, instr(alt, '@')) != substr(?1, instr(?1, '@'))
                   AND (alt LIKE '%@lid' OR alt LIKE '%@s.whatsapp.net')
                   ORDER BY alt LIMIT 1",
                [&chat_id],
                |r| r.get::<_, String>(0),
            )
            .optional()
            .ok()
            .flatten()
            .map(|alt| normalize_jid(&alt))
    }

    pub fn upsert_chat(&self, meta: &ChatMeta) {
        self.write_recorded(
            "INSERT INTO chats(id, name, is_group, unread, pinned, archived, mute_end)
             VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7)
             ON CONFLICT(id) DO UPDATE SET
                name     = CASE WHEN excluded.name != '' THEN excluded.name ELSE chats.name END,
                unread   = excluded.unread,
                pinned   = CASE WHEN excluded.pinned > 0 THEN excluded.pinned ELSE chats.pinned END,
                archived = MAX(chats.archived, excluded.archived),
                mute_end = CASE WHEN excluded.mute_end != 0 THEN excluded.mute_end ELSE chats.mute_end END",
            params![meta.id, meta.name, meta.is_group, meta.unread, meta.pinned, meta.archived, meta.mute_end],
        );
    }

    pub fn set_chat_name(&self, chat_id: &str, name: &str) {
        self.write_recorded("UPDATE chats SET name = ?2 WHERE id = ?1", params![chat_id, name]);
    }

    /// Groups stored without a name: ones first seen through a message, not the phone's history.
    pub fn nameless_groups(&self) -> Vec<String> {
        let Ok(mut q) = self.db.prepare("SELECT id FROM chats WHERE id LIKE '%@g.us' AND (name IS NULL OR name = '')") else { return Vec::new() };
        q.query_map([], |r| r.get(0)).map(|rows| rows.flatten().collect()).unwrap_or_default()
    }

    pub fn group_is_nameless(&self, chat_id: &str) -> bool {
        chat_id.ends_with("@g.us")
            && self
                .db
                .query_row("SELECT name IS NULL OR name = '' FROM chats WHERE id = ?1", [chat_id], |r| r.get(0))
                .unwrap_or(false)
    }

    /// Returns true if the chat is new.
    pub fn ensure_chat(&self, id: &str, is_group: bool) -> bool {
        self.write_recorded("INSERT OR IGNORE INTO chats(id, is_group) VALUES(?1, ?2)", params![id, is_group]) > 0
    }

    /// Returns true if the message was new.
    pub fn insert_message(&self, chat_id: &str, m: &StoredMessage) -> bool {
        let inserted = self.write_recorded(
            "INSERT OR IGNORE INTO messages(chat_id, id, from_me, sender, push_name, ts, kind, text, file_name, status)
             VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
            params![chat_id, m.id, m.from_me, m.sender, m.push_name, m.ts, m.kind, m.text, m.file_name, m.status],
        ) > 0;
        if inserted {
            self.write_recorded(
                "UPDATE chats SET last_ts = MAX(last_ts, ?2) WHERE id = ?1",
                params![chat_id, m.ts],
            );
        }
        inserted
    }

    pub fn set_me(&mut self, jids: Vec<String>) {
        self.me = jids;
    }

    pub fn is_me(&self, jid: &str) -> bool {
        let user = jid.split(['@', ':']).next().unwrap_or("");
        self.me.iter().any(|me| me.split(['@', ':']).next() == Some(user))
    }

    pub fn insert_quote(&self, chat_id: &str, message_id: &str, q: &Quote) {
        self.write_recorded(
            "INSERT OR IGNORE INTO quotes(chat_id, message_id, quoted_id, sender, kind, text, file_name)
             VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7)",
            params![chat_id, message_id, q.id, q.sender, q.kind, q.text, q.file_name],
        );
    }

    /// Records (or with an empty emoji, removes) one person's reaction. Older updates lose.
    pub fn set_reaction(&self, chat_id: &str, message_id: &str, reactor: &str, emoji: &str, ts: i64) {
        let _ = if emoji.is_empty() {
            self.write_recorded(
                "DELETE FROM reactions WHERE chat_id = ?1 AND message_id = ?2 AND reactor = ?3 AND ts <= ?4",
                params![chat_id, message_id, reactor, ts],
            )
        } else {
            self.write_recorded(
                "INSERT INTO reactions(chat_id, message_id, reactor, emoji, ts) VALUES(?1, ?2, ?3, ?4, ?5)
                 ON CONFLICT(chat_id, message_id, reactor) DO UPDATE SET emoji = excluded.emoji, ts = excluded.ts
                 WHERE excluded.ts >= reactions.ts",
                params![chat_id, message_id, reactor, emoji, ts],
            )
        };
    }

    /// (every reaction oldest first, yours).
    pub fn reactions(&self, chat_id: &str, message_id: &str) -> (Vec<String>, Option<String>) {
        let Ok(mut stmt) = self.db.prepare(
            "SELECT reactor, emoji FROM reactions WHERE chat_id = ?1 AND message_id = ?2 ORDER BY ts, rowid",
        ) else {
            return (Vec::new(), None);
        };
        let rows: Vec<(String, String)> = stmt
            .query_map([chat_id, message_id], |r| Ok((r.get(0)?, r.get(1)?)))
            .map(|rows| rows.flatten().collect())
            .unwrap_or_default();
        let mine = rows.iter().find(|(who, _)| who == "me").map(|(_, e)| e.clone());
        (rows.into_iter().map(|(_, e)| e).collect(), mine)
    }

    /// Receipts only move forward (sent -> delivered -> read). Returns the ids that changed.
    pub fn upgrade_status(&self, chat_id: &str, ids: &[String], status: u8) -> Vec<String> {
        ids.iter()
            .filter(|id| {
                self.write_recorded(
                    "UPDATE messages SET status = ?3 WHERE chat_id = ?1 AND id = ?2 AND from_me = 1 AND status < ?3",
                    params![chat_id, id, status],
                ) > 0
            })
            .cloned()
            .collect()
    }

    /// App-state (phone) chat settings. `pinned_at` 0 = unpinned.
    pub fn set_pinned(&self, chat_id: &str, pinned_at: i64) {
        self.write_recorded("UPDATE chats SET pinned = ?2 WHERE id = ?1", params![chat_id, pinned_at]);
    }

    pub fn set_archived(&self, chat_id: &str, archived: bool) {
        self.write_recorded("UPDATE chats SET archived = ?2 WHERE id = ?1", params![chat_id, archived]);
    }

    pub fn set_mute_end(&self, chat_id: &str, mute_end: i64) {
        self.write_recorded("UPDATE chats SET mute_end = ?2 WHERE id = ?1", params![chat_id, mute_end]);
    }

    /// 1:1 chats kept under a LID with no phone-number alias yet.
    pub fn lid_chats_without_number(&self) -> Vec<String> {
        let Ok(mut stmt) = self.db.prepare(
            "SELECT id FROM chats WHERE id LIKE '%@lid'
               AND NOT EXISTS (SELECT 1 FROM aliases WHERE chat_id = chats.id AND alt LIKE '%@s.whatsapp.net')
               AND NOT EXISTS (SELECT 1 FROM aliases WHERE alt = chats.id AND chat_id LIKE '%@s.whatsapp.net')
               AND NOT EXISTS (SELECT 1 FROM numbers WHERE lid = chats.id)",
        ) else {
            return Vec::new();
        };
        stmt.query_map([], |r| r.get(0)).map(|rows| rows.flatten().collect()).unwrap_or_default()
    }

    /// Saved contacts known by phone number (their normalized JIDs), for looking up their LIDs.
    pub fn contact_number_jids(&self) -> Vec<String> {
        let rows: Vec<String> = self
            .db
            .prepare("SELECT jid FROM names WHERE (full_name_source != '' OR full_name != '') AND jid NOT LIKE '%@g.us' ORDER BY jid")
            .and_then(|mut s| s.query_map([], |r| r.get(0)).map(|r| r.flatten().collect()))
            .unwrap_or_default();
        let people = self.people(&rows);
        let mut numbers = Vec::new();
        for jid in rows {
            if people.best_state(&jid, NameKind::Full).map_or(true, |state| state.value.is_empty()) {
                continue;
            }
            numbers.extend(
                people
                    .addresses(&jid)
                    .into_iter()
                    .filter(|address| address.ends_with("@s.whatsapp.net")),
            );
        }
        numbers.sort();
        numbers.dedup();
        numbers
    }

    pub fn set_number(&self, lid: &str, number: &str) {
        let lid = normalize_jid(lid);
        self.write_recorded(
            "INSERT INTO numbers(lid, number) VALUES(?1, ?2) ON CONFLICT(lid) DO UPDATE SET number = excluded.number",
            params![lid, number],
        );
    }

    // ───────────── Chat / message actions ─────────────

    pub fn set_blocked(&self, chat_id: &str, blocked: bool) {
        self.write_recorded("UPDATE chats SET blocked = ?2 WHERE id = ?1", params![chat_id, blocked]);
        // Kept apart from the chats too: a blocked contact may have no chat.
        let _ = if blocked {
            self.write_recorded("INSERT OR IGNORE INTO blocklist(id) VALUES(?1)", [chat_id])
        } else {
            self.write_recorded("DELETE FROM blocklist WHERE id = ?1", [chat_id])
        };
    }

    /// The server's blocklist replaces ours.
    pub fn set_blocklist(&self, chat_ids: &[String]) {
        self.write_recorded("UPDATE chats SET blocked = 0", []);
        self.write_recorded("DELETE FROM blocklist", []);
        for id in chat_ids {
            self.set_blocked(id, true);
        }
    }

    /// Blocked people, as chat ids and as phone numbers (a block may be listed under the
    /// LID while the contact is known by number, or the other way round).
    fn blocked_keys(&self) -> std::collections::HashSet<String> {
        let ids: Vec<String> = self
            .db
            .prepare("SELECT id FROM blocklist")
            .and_then(|mut s| s.query_map([], |r| r.get(0)).map(|r| r.flatten().collect()))
            .unwrap_or_default();
        let mut keys = std::collections::HashSet::new();
        for id in ids {
            if let Some(number) = self.phone_number(&id) {
                keys.insert(number);
            }
            keys.insert(self.canonical(&id));
            keys.insert(id);
        }
        keys
    }

    /// Apply one pin operation. The newest sender timestamp wins; UNPIN and trimming leave a
    /// tombstone so an older history replay cannot bring the pin back.
    pub fn apply_pin(&self, chat_id: &str, event: &PinEvent) -> bool {
        let chat_id = self.canonical(chat_id);
        if event.parent.id.is_empty() || event.parent.remote_jid.is_empty() || event.event.id.is_empty() {
            return false;
        }
        let now = unix_now();
        let order_ms = pin_order_ms(event);
        let pinned_at = if order_ms > 0 { order_ms / 1000 } else { now };
        let expires_at = pin_expires_at(event, now);
        let parent_key = event.parent.to_json();
        let event_key = event.event.to_json();
        let existing = self
            .db
            .query_row(
                "SELECT event_id, sender_timestamp_ms, server_timestamp_ms, event_key, pin_type, duration_seconds
                 FROM pins WHERE chat_id = ?1 AND message_id = ?2",
                params![chat_id.as_str(), event.parent.id.as_str()],
                |r| Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, i64>(1)?,
                    r.get::<_, i64>(2)?,
                    r.get::<_, String>(3)?,
                    r.get::<_, i64>(4)?,
                    r.get::<_, Option<i64>>(5)?,
                )),
            )
            .optional()
            .ok()
            .flatten();
        if let Some((previous_id, sender, server, previous_key, pin_type, duration)) = existing {
            // The operation id is stable even when its echo arrives under the other LID/PN form.
            if previous_id.as_str() == event.event.id.as_str() {
                // A send result has no server envelope time. An echo may fill or advance that
                // metadata, but it is still the same operation and must not emit another change.
                if event.server_timestamp_ms > 0 && (server <= 0 || event.server_timestamp_ms > server) {
                    let order_ms = pin_timestamp_ms(sender, event.server_timestamp_ms);
                    let pinned_at = if order_ms > 0 { order_ms / 1000 } else { now };
                    let expires_at = pin_expiry(
                        pin_type == 1,
                        duration.and_then(|seconds| u32::try_from(seconds).ok()),
                        sender,
                        event.server_timestamp_ms,
                        now,
                    );
                    let updated = self.write_recorded(
                        "UPDATE pins SET server_timestamp_ms = ?3, pinned_at = ?4, expires_at = ?5
                         WHERE chat_id = ?1 AND message_id = ?2",
                        params![
                            chat_id.as_str(),
                            event.parent.id.as_str(),
                            event.server_timestamp_ms,
                            pinned_at,
                            expires_at
                        ],
                    ) > 0;
                    if updated {
                        let _ = self.trim_pins(&chat_id);
                    }
                }
                return false;
            }
            let previous_order = pin_timestamp_ms(sender, server);
            if previous_order > order_ms || (previous_order == order_ms && previous_key.as_str() >= event_key.as_str()) {
                return false;
            }
        }
        let changed = self.write_recorded(
            "INSERT OR REPLACE INTO pins(
                chat_id, message_id, event_id, parent_key, event_key, pin_type, pinned_at, expires_at,
                duration_seconds, sender_timestamp_ms, server_timestamp_ms)
             VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)",
            params![
                chat_id.as_str(), event.parent.id.as_str(), event.event.id.as_str(), parent_key, event_key,
                if event.pinned { 1 } else { 2 }, pinned_at, expires_at, event.duration.map(i64::from),
                event.sender_timestamp_ms, event.server_timestamp_ms
            ],
        ) > 0;
        let trimmed = self.trim_pins(&chat_id);
        changed || trimmed
    }

    /// WhatsApp keeps four active pins. The displaced row remains as an UNPIN tombstone.
    fn trim_pins(&self, chat_id: &str) -> bool {
        match self.db.execute(
            "UPDATE pins SET pin_type = 2 WHERE chat_id = ?1 AND pin_type = 1 AND message_id NOT IN(
                SELECT message_id FROM pins WHERE chat_id = ?1 AND pin_type = 1
                ORDER BY pinned_at DESC, (CASE WHEN sender_timestamp_ms > 0 THEN sender_timestamp_ms ELSE server_timestamp_ms END) DESC, event_id DESC LIMIT 4)",
            [chat_id],
        ) {
            Ok(n) => n > 0,
            Err(e) => {
                self.note_error(e);
                false
            }
        }
    }

    /// Find the parent through the chat's LID/PN aliases and verify the rest of its full key.
    fn message_for_pin(&self, chat_id: &str, parent: &PinKey) -> Option<StoredMessage> {
        let canonical = self.canonical(chat_id);
        if parent.remote_jid.is_empty() || self.canonical(&parent.remote_jid) != canonical {
            return None;
        }
        let mut addresses = vec![canonical.clone()];
        addresses.extend(self.chat_jids(&canonical));
        addresses.push(parent.remote_jid.clone());
        addresses.push(self.canonical(&parent.remote_jid));
        let mut seen = HashSet::new();
        for address in addresses {
            if !seen.insert(address.clone()) {
                continue;
            }
            let Some(message) = self.message(&address, &parent.id) else { continue };
            if message.from_me != parent.from_me {
                continue;
            }
            if canonical.ends_with("@g.us") && !message.from_me {
                if parent.participant.is_empty() {
                    continue;
                }
                let sender = self.canonical(&message.sender);
                let participant = self.canonical(&parent.participant);
                if sender != participant && bare_jid(&message.sender) != bare_jid(&parent.participant) {
                    continue;
                }
            }
            return Some(message);
        }
        None
    }

    /// A chat's resolved pins, newest first. An event whose parent has not arrived remains an
    /// orphan in the table and becomes visible when that parent is inserted; it is not rendered
    /// as a misleading generic message in the meantime.
    pub fn pins(&self, chat_id: &str) -> Vec<PinnedDto> {
        let chat_id = self.canonical(chat_id);
        let Ok(mut stmt) = self.db.prepare(
            "SELECT message_id, parent_key, expires_at FROM pins
             WHERE chat_id = ?1 AND pin_type = 1 AND (expires_at = 0 OR expires_at > ?2)
             ORDER BY pinned_at DESC, (CASE WHEN sender_timestamp_ms > 0 THEN sender_timestamp_ms ELSE server_timestamp_ms END) DESC, event_id DESC",
        ) else {
            return Vec::new();
        };
        let rows: Vec<(String, String, i64)> = stmt
            .query_map(params![chat_id.as_str(), unix_now()], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))
            .map(|rows| rows.flatten().collect())
            .unwrap_or_default();
        let mut out = Vec::new();
        for (id, key, expires_at) in rows {
            let Some(parent) = PinKey::from_json(&key) else { continue };
            let Some(message) = self.message_for_pin(&chat_id, &parent) else { continue };
            let preview = preview(&message.kind, &plain_mentions(&self.render_mentions(&message.text)), &message.file_name);
            out.push(PinnedDto { preview, ts: message.ts, id, expires_at });
            if out.len() == 4 {
                break;
            }
        }
        out
    }

    /// Pins that ran out become tombstones; their event and parent keys remain available for
    /// ordering and for a later, genuinely newer pin operation.
    pub fn expire_pins(&self, now: i64) -> Vec<String> {
        let chats: Vec<String> = self
            .db
            .prepare("SELECT DISTINCT chat_id FROM pins WHERE pin_type = 1 AND expires_at > 0 AND expires_at <= ?1")
            .and_then(|mut s| s.query_map([now], |r| r.get(0)).map(|r| r.flatten().collect()))
            .unwrap_or_default();
        if !chats.is_empty() {
            self.write_recorded(
                "UPDATE pins SET pin_type = 2 WHERE pin_type = 1 AND expires_at > 0 AND expires_at <= ?1",
                [now],
            );
        }
        chats
    }

    pub fn set_starred(&self, chat_id: &str, message_id: &str, starred: bool) -> bool {
        self.write_recorded("UPDATE messages SET starred = ?3 WHERE chat_id = ?1 AND id = ?2", params![chat_id, message_id, starred]) > 0
    }

    /// "Delete for everyone": the bubble stays as "This message was deleted".
    pub fn set_deleted(&self, chat_id: &str, message_id: &str) -> bool {
        self.write_recorded("DELETE FROM media WHERE chat_id = ?1 AND message_id = ?2", [chat_id, message_id]);
        self.write_recorded("DELETE FROM quotes WHERE chat_id = ?1 AND message_id = ?2", [chat_id, message_id]);
        self.write_recorded("DELETE FROM extras WHERE chat_id = ?1 AND message_id = ?2", [chat_id, message_id]);
        self.write_recorded(
            "UPDATE messages SET kind = 'deleted', text = '', file_name = '' WHERE chat_id = ?1 AND id = ?2",
            [chat_id, message_id],
        ) > 0
    }

    /// How many times the message had been forwarded (from its context info).
    pub fn set_forwarded(&self, chat_id: &str, message_id: &str, score: u32) {
        if score > 0 {
            self.write_recorded(
                "UPDATE messages SET forwarded = ?3 WHERE chat_id = ?1 AND id = ?2",
                params![chat_id, message_id, score],
            );
        }
    }

    pub fn forwarded(&self, chat_id: &str, message_id: &str) -> u32 {
        self.db
            .query_row("SELECT forwarded FROM messages WHERE chat_id = ?1 AND id = ?2", [chat_id, message_id], |r| r.get(0))
            .unwrap_or(0)
    }

    pub fn set_edited(&self, chat_id: &str, message_id: &str, text: &str) -> bool {
        self.write_recorded(
            "UPDATE messages SET text = ?3, edited = 1 WHERE chat_id = ?1 AND id = ?2 AND kind != 'deleted'",
            params![chat_id, message_id, text],
        ) > 0
    }

    /// "Delete for me": gone from this device. Its pin stays as an orphan so a later copy can
    /// resolve it instead of losing the operation's identity.
    pub fn delete_message(&self, chat_id: &str, message_id: &str) -> bool {
        for table in ["media", "quotes", "reactions", "extras", "polls", "poll_votes"] {
            self.write_recorded(&format!("DELETE FROM {table} WHERE chat_id = ?1 AND message_id = ?2"), [chat_id, message_id]);
        }
        self.write_recorded("DELETE FROM messages WHERE chat_id = ?1 AND id = ?2", [chat_id, message_id]) > 0
    }

    /// Empties a chat but keeps it in the list.
    pub fn clear_messages(&self, chat_id: &str) {
        for table in ["media", "quotes", "reactions", "extras", "polls", "poll_votes", "pins"] {
            self.write_recorded(&format!("DELETE FROM {table} WHERE chat_id = ?1"), [chat_id]);
        }
        self.write_recorded("DELETE FROM messages WHERE chat_id = ?1", [chat_id]);
        self.write_recorded("UPDATE chats SET pinned_msg = '', unread = 0 WHERE id = ?1", [chat_id]);
    }

    pub fn delete_chat(&self, chat_id: &str) {
        self.clear_messages(chat_id);
        self.write_recorded("DELETE FROM chats WHERE id = ?1", [chat_id]);
    }

    /// Starred messages across all chats, newest first.
    /// One chat's messages matching `condition` (SQL over the messages table), newest first.
    ///
    /// Read as a page is, and put together the same way: what a bubble shows — the sender's name
    /// and picture, the reply, the reactions — is looked up for the whole run at once, instead of
    /// six statements for each of up to a thousand rows.
    fn chat_messages_where(&self, chat_id: &str, condition: &str, limit: u32) -> Vec<MessageDto> {
        let sql = format!(
            "{BUBBLE_SELECT} WHERE m.chat_id = ?1 AND ({condition}) ORDER BY m.ts DESC LIMIT {limit}"
        );
        let Ok(mut stmt) = self.db.prepare(&sql) else {
            return Vec::new();
        };
        let rows: Vec<Loaded> = stmt
            .query_map([chat_id], |r| self.loaded(r))
            .map(|rows| rows.flatten().collect())
            .unwrap_or_default();
        self.page(chat_id, rows)
    }

    /// Media, links and docs: (photos/videos/GIFs, documents, messages with links).
    pub fn chat_media(&self, chat_id: &str) -> (Vec<MessageDto>, Vec<MessageDto>, Vec<MessageDto>) {
        (
            self.chat_messages_where(chat_id, "kind IN ('image', 'video', 'gif')", 1000),
            self.chat_messages_where(chat_id, "kind = 'document'", 500),
            self.chat_messages_where(
                chat_id,
                "kind != 'deleted' AND (text LIKE '%http://%' OR text LIKE '%https://%' OR text LIKE '%www.%')",
                500,
            ),
        )
    }

    pub fn starred(&self) -> Vec<StarredDto> {
        let Ok(mut stmt) = self.db.prepare(
            "SELECT chat_id, id, from_me, sender, push_name, ts, kind, text, file_name, status
             FROM messages WHERE starred = 1 ORDER BY ts DESC LIMIT 500",
        ) else {
            return Vec::new();
        };
        let rows: Vec<(String, StoredMessage)> = stmt
            .query_map([], |r| {
                Ok((
                    r.get(0)?,
                    StoredMessage {
                        id: r.get(1)?,
                        from_me: r.get(2)?,
                        sender: r.get(3)?,
                        push_name: r.get(4)?,
                        ts: r.get(5)?,
                        kind: r.get(6)?,
                        text: r.get(7)?,
                        file_name: r.get(8)?,
                        status: r.get(9)?,
                    },
                ))
            })
            .map(|rows| rows.flatten().collect())
            .unwrap_or_default();
        rows.into_iter()
            .map(|(chat_id, m)| {
                let chat_name = self.chat(&chat_id).map(|c| c.name).unwrap_or_else(|| self.person_name(&chat_id, ""));
                let message = self.to_dto(&chat_id, m);
                StarredDto { chat_id, chat_name, message }
            })
            .collect()
    }

    /// Every message of a chat, oldest first, for export: (ts, from_me, sender name, text line).
    /// A chat's whole history for the text export: when, who, and the line it shows. The line comes
    /// in the shape a chat row's does — a label or a notice for the app to word — because a notice
    /// has no words of its own and only the app knows the language to say one in.
    pub fn export_lines(&self, chat_id: &str) -> Vec<ExportLineDto> {
        let Ok(mut stmt) = self.db.prepare(
            "SELECT m.from_me, m.sender, m.push_name, m.ts, m.kind, m.text, m.file_name, e.data
             FROM messages m LEFT JOIN extras e ON e.chat_id = m.chat_id AND e.message_id = m.id
             WHERE m.chat_id = ?1 ORDER BY m.ts, m.rowid",
        ) else {
            return Vec::new();
        };
        let rows: Vec<(bool, String, String, i64, String, String, String, Option<String>)> = stmt
            .query_map([chat_id], |r| {
                Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?, r.get(5)?, r.get(6)?, r.get(7)?))
            })
            .map(|rows| rows.flatten().collect())
            .unwrap_or_default();
        rows.into_iter()
            .map(|(from_me, sender, push_name, ts, kind, text, file_name, extra)| {
                let who = if from_me {
                    crate::extract::SELF.to_string()
                } else if sender.is_empty() {
                    self.person_name(chat_id, "")
                } else {
                    self.person_label(&sender, &push_name)
                };
                let mut preview = preview(&kind, &plain_mentions(&self.render_mentions(&text)), &file_name);
                preview.notice = extra.and_then(|data| serde_json::from_str::<serde_json::Value>(&data).ok()).and_then(|extra| extra.get("notice").cloned());
                ExportLineDto { ts, who, preview }
            })
            .collect()
    }

    /// The newest message they sent (reports quote it).
    pub fn newest_incoming(&self, chat_id: &str) -> Option<(String, i64)> {
        self.db
            .query_row(
                "SELECT id, ts FROM messages WHERE chat_id = ?1 AND from_me = 0 ORDER BY ts DESC LIMIT 1",
                [chat_id],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()
            .ok()
            .flatten()
    }

    /// In your address book (a saved name is known for them).
    pub fn is_saved(&self, jid: &str) -> bool {
        self.has_full_name(jid) || self.has_full_name(&self.canonical(jid))
    }

    fn has_full_name(&self, jid: &str) -> bool {
        !self.full_name_of(jid).is_empty()
    }

    /// The phone-number JID for a chat (its own id, an alias, or the LID map).
    /// Saved contacts (names from your address book), one per identity component, by name.
    pub fn contacts(&self) -> Vec<ContactDto> {
        let rows: Vec<String> = self
            .db
            .prepare("SELECT jid FROM names WHERE (full_name_source != '' OR full_name != '') AND jid NOT LIKE '%@g.us' ORDER BY jid")
            .and_then(|mut s| s.query_map([], |r| r.get(0)).map(|r| r.flatten().collect()))
            .unwrap_or_default();
        let people = self.people(&rows);
        let blocked_keys = self.blocked_keys();
        let mut seen = std::collections::HashSet::new();
        let mut contacts: Vec<ContactDto> = rows
            .into_iter()
            .filter_map(|jid| {
                let jid = normalize_jid(&jid);
                if self.is_me(&jid) {
                    return None;
                }
                let name = people.presentation(&jid, "").full_name;
                if name.is_empty() {
                    return None;   // the component's winning full-name state is a tombstone
                }
                let chat_id = people.canonical.get(&jid).cloned().unwrap_or_else(|| self.canonical(&jid));
                let phone = people.phone(&jid).or_else(|| people.phone(&chat_id)).unwrap_or_default();
                // The same person under their number and their LID is one contact. Rows are read
                // by normalized jid, so the survivor and its metadata are deterministic.
                if !seen.insert(if phone.is_empty() { chat_id.clone() } else { phone.clone() }) {
                    return None;
                }
                let (blocked, has_chat): (bool, bool) = self
                    .db
                    .query_row("SELECT blocked FROM chats WHERE id = ?1", [&chat_id], |r| Ok((r.get(0)?, true)))
                    .unwrap_or((false, false));
                let blocked = blocked
                    || blocked_keys.contains(&chat_id)
                    || blocked_keys.contains(&jid)
                    || (!phone.is_empty() && blocked_keys.contains(&phone));
                let avatar = people.picture(&chat_id).or_else(|| people.picture(&jid));
                Some(ContactDto { chat_id, name, phone, avatar, blocked, has_chat })
            })
            .collect();
        contacts.sort_by_key(|c| c.name.to_lowercase());
        contacts
    }

    pub fn favorite_chats(&self) -> Vec<String> {
        self.db
            .prepare("SELECT jid FROM favorite_chats ORDER BY pos")
            .and_then(|mut s| s.query_map([], |r| r.get(0)).map(|r| r.flatten().collect()))
            .unwrap_or_default()
    }

    pub fn set_favorite_chats(&self, jids: &[String]) {
        self.write_recorded("DELETE FROM favorite_chats", []);
        for (pos, jid) in jids.iter().enumerate() {
            self.write_recorded("INSERT OR IGNORE INTO favorite_chats(jid, pos) VALUES(?1, ?2)", params![jid, pos as i64]);
        }
    }

    /// Adds a call to the history (or replaces what's known of it). True when something changed.
    pub fn put_call(&self, c: &CallEntry) -> bool {
        self.write_recorded(
            "INSERT INTO call_log(id, ts, duration, incoming, video, result, group_jid, peers) VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
             ON CONFLICT(id) DO UPDATE SET ts = ?2, duration = ?3, incoming = ?4, video = ?5, result = ?6, group_jid = ?7, peers = ?8
             WHERE ts != ?2 OR duration != ?3 OR result != ?6 OR peers != ?8 OR video != ?5",
            params![c.id, c.ts, c.duration, c.incoming, c.video, c.result, c.group_jid, c.peers.join(",")],
        ) > 0
    }

    pub fn remove_call(&self, id: &str) -> bool {
        if id.starts_with(CHAT_CALL) {
            // A call that's a message in a chat: the message stays, the Calls page stops listing it.
            return self.write_recorded("INSERT OR IGNORE INTO call_log_hidden(id) VALUES(?1)", [id]) > 0;
        }
        self.write_recorded("DELETE FROM call_log WHERE id = ?1", [id]) > 0
    }

    /// The lines WAFluent left in 1:1 chats about its own calls ("Voice call · 0:29"): (message, chat, time, text).
    pub fn call_notices(&self) -> Vec<(String, String, i64, String)> {
        self.db
            .prepare(
                "SELECT id, chat_id, ts, text FROM messages WHERE id LIKE 'notice-%' AND chat_id NOT LIKE '%@g.us'
                 AND (text LIKE '%oice call%' OR text LIKE '%ideo call%')",
            )
            .and_then(|mut s| s.query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?))).map(|r| r.flatten().collect()))
            .unwrap_or_default()
    }

    /// Calls in chats used to be a grey line (the ones made here) or a "📞" text (the phone's):
    /// they become call cards (kind "call", with the call's details), once.
    pub fn call_cards_once(&self) {
        const FLAG: &str = "call_cards_v1";
        if self.flag(FLAG) {
            return;
        }
        self.write_recorded("UPDATE messages SET kind = 'call', text = substr(text, 3) WHERE kind = 'text' AND text LIKE '📞 %call'", []);
        let lines: Vec<(String, String, i64, String)> = self
            .db
            .prepare(
                "SELECT id, chat_id, ts, text FROM messages WHERE id LIKE 'notice-%' AND kind = 'system'
                 AND (text LIKE 'Voice call ·%' OR text LIKE 'Video call ·%' OR text LIKE 'Missed % call')",
            )
            .and_then(|mut s| s.query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?))).map(|r| r.flatten().collect()))
            .unwrap_or_default();
        for (id, chat_id, ts, text) in lines {
            let video = text.contains("ideo call");
            let detail = text.rsplit_once(" · ").map(|(_, d)| d.trim()).unwrap_or("");
            // "0:21", "1:02:33": the time talked.
            let talked = detail.split(':').try_fold(0i64, |sum, part| part.parse::<i64>().ok().map(|n| sum * 60 + n)).filter(|_| detail.contains(':'));
            let (result, duration) = match talked {
                _ if text.starts_with("Missed") => ("missed", 0),
                _ if detail == "Declined" => ("rejected", 0),
                Some(seconds) => ("connected", seconds),
                None => ("cancelled", 0),
            };
            // Who called is in the call history (the line didn't say); without it, a missed call was theirs.
            let incoming: bool = self
                .db
                .query_row(
                    "SELECT incoming FROM call_log WHERE ts BETWEEN ?2 - ?3 - 180 AND ?2 + 5
                     AND ((',' || peers || ',') LIKE '%,' || ?1 || ',%' OR group_jid = ?1) ORDER BY ts DESC LIMIT 1",
                    params![chat_id, ts, duration],
                    |r| r.get(0),
                )
                .unwrap_or(result == "missed");
            self.write_recorded(
                "UPDATE messages SET kind = 'call', from_me = ?3, text = ?4 WHERE chat_id = ?1 AND id = ?2",
                params![chat_id, id, !incoming, crate::extract::call_title(video, result == "missed")],
            );
            self.insert_extra(&chat_id, &id, &[], Some(&serde_json::json!({ "call": { "video": video, "result": result, "duration": duration } })));
        }
        let _ = self.set_flag(FLAG);
    }

    /// Whether the history has a call with this chat within two minutes of `ts`.
    pub fn call_near(&self, chat_id: &str, ts: i64) -> bool {
        self.db
            .query_row(
                "SELECT 1 FROM call_log WHERE abs(ts - ?2) <= 120 AND (',' || peers || ',') LIKE '%,' || ?1 || ',%'",
                params![chat_id, ts],
                |_| Ok(()),
            )
            .is_ok()
    }

    /// The calls WhatsApp wrote into 1:1 chats ("Voice call", "Missed video call"), as history
    /// rows: most of the history, since the phone's own call list only syncs a few. Newer ones
    /// carry their outcome and length (extract.rs); older ones only say voice or video.
    fn chat_calls(&self, limit: u32) -> Vec<CallRow> {
        let found: Vec<(String, String, i64, bool, String, String)> = self
            .db
            .prepare(
                "SELECT m.id, m.chat_id, m.ts, m.from_me, m.text, COALESCE(e.data, '') FROM messages m
                 LEFT JOIN extras e ON e.chat_id = m.chat_id AND e.message_id = m.id
                 WHERE m.chat_id NOT LIKE '%@g.us' AND m.id NOT LIKE 'notice-%'
                   AND (m.kind = 'call' OR (m.kind = 'text' AND m.text LIKE ?2) OR (m.kind = 'system' AND m.text LIKE '%Missed % call'))
                 ORDER BY m.ts DESC LIMIT ?1",
            )
            .and_then(|mut s| {
                s.query_map(params![limit, "📞 %call"], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?, r.get(5)?)))
                    .map(|r| r.flatten().collect())
            })
            .unwrap_or_default();
        found
            .into_iter()
            .filter_map(|(message_id, chat_id, ts, from_me, text, extra)| {
                let id = format!("{CHAT_CALL}{chat_id}|{message_id}");
                if self.db.query_row("SELECT 1 FROM call_log_hidden WHERE id = ?1", [&id], |_| Ok(())).is_ok() {
                    return None;
                }
                let details = serde_json::from_str::<serde_json::Value>(&extra).ok().and_then(|e| e.get("call").cloned());
                let detail = |key: &str| details.as_ref().and_then(|d| d.get(key).cloned());
                let video = detail("video").and_then(|v| v.as_bool()).unwrap_or_else(|| text.contains("ideo call"));
                let result = detail("result")
                    .and_then(|v| v.as_str().map(str::to_string))
                    .unwrap_or_else(|| if text.contains("Missed") { "missed" } else { "connected" }.to_string());
                let duration = detail("duration").and_then(|v| v.as_i64()).unwrap_or(0);
                Some((id, ts, duration, !from_me, video, result, String::new(), chat_id))
            })
            .collect()
    }

    /// The call history, newest first, with each call's person (or people) named.
    pub fn calls(&self, limit: u32) -> Vec<CallLogDto> {
        let mut rows: Vec<CallRow> = self
            .db
            .prepare("SELECT id, ts, duration, incoming, video, result, group_jid, peers FROM call_log ORDER BY ts DESC LIMIT ?1")
            .and_then(|mut s| {
                s.query_map([limit], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?, r.get(5)?, r.get(6)?, r.get(7)?)))
                    .map(|r| r.flatten().collect())
            })
            .unwrap_or_default();
        // The ones in chats too, unless the phone's list has the same call (same person, same minute).
        for call in self.chat_calls(limit) {
            let listed = rows.iter().any(|r| (r.1 - call.1).abs() <= 120 && r.7.split(',').any(|p| self.canonical(p) == call.7));
            if !listed {
                rows.push(call);
            }
        }
        rows.sort_by(|a, b| b.1.cmp(&a.1));
        rows.truncate(limit as usize);
        rows.into_iter()
            .map(|(id, ts, duration, incoming, video, result, group_jid, peers)| {
                let mut people: Vec<String> = Vec::new();
                for peer in peers.split(',').filter(|p| !p.is_empty()) {
                    let chat = self.canonical(peer);
                    if !self.is_me(&chat) && !self.is_me(peer) && !people.contains(&chat) {
                        people.push(chat);
                    }
                }
                let named = |jid: &str| self.chat(jid).map(|c| c.name).filter(|n| !n.is_empty()).unwrap_or_else(|| self.person_name(jid, ""));
                let group = !group_jid.is_empty() || people.len() > 1;
                let (chat_id, name) = if !group_jid.is_empty() && self.chat(&group_jid).is_some() {
                    (group_jid.clone(), named(&group_jid))
                } else if people.len() == 1 {
                    (people[0].clone(), named(&people[0]))
                } else if people.is_empty() {
                    (String::new(), "Unknown".to_string())
                } else {
                    // "Iqra & khadija": first names, like WhatsApp.
                    let first: Vec<String> = people.iter().map(|p| named(p).split_whitespace().next().unwrap_or("").to_string()).collect();
                    (String::new(), first.join(" & "))
                };
                let phone = if group { String::new() } else { self.phone_number(&chat_id).unwrap_or_default() };
                let avatar: Option<String> = self
                    .db
                    .query_row("SELECT path FROM avatars WHERE jid = ?1", [&chat_id], |r| r.get(0))
                    .ok()
                    .filter(|p: &String| !p.is_empty());
                CallLogDto { id, ts, duration, incoming, video, result, chat_id, name, phone, avatar, group }
            })
            .collect()
    }

    // ───────────── Channels ─────────────

    /// The channels you follow, as last heard from WhatsApp.
    pub fn channels(&self) -> Vec<crate::protocol::ChannelDto> {
        self.db
            .prepare("SELECT data FROM channels ORDER BY pos")
            .and_then(|mut s| s.query_map([], |r| r.get::<_, String>(0)).map(|r| r.flatten().collect::<Vec<_>>()))
            .unwrap_or_default()
            .iter()
            .filter_map(|data| serde_json::from_str(data).ok())
            .collect()
    }

    pub fn channel(&self, id: &str) -> Option<crate::protocol::ChannelDto> {
        let data: String = self.db.query_row("SELECT data FROM channels WHERE id = ?1", [id], |r| r.get(0)).ok()?;
        serde_json::from_str(&data).ok()
    }

    /// The followed list, whole: ones no longer in it go (when each was last opened is kept).
    pub fn set_channels(&self, list: &[crate::protocol::ChannelDto]) {
        for (pos, channel) in list.iter().enumerate() {
            self.write_recorded(
                "INSERT INTO channels(id, data, pos) VALUES(?1, ?2, ?3) ON CONFLICT(id) DO UPDATE SET data = excluded.data, pos = excluded.pos",
                params![channel.id, serde_json::to_string(channel).unwrap_or_default(), pos as i64],
            );
        }
        let kept: Vec<String> = self
            .db
            .prepare("SELECT id FROM channels")
            .and_then(|mut s| s.query_map([], |r| r.get(0)).map(|r| r.flatten().collect()))
            .unwrap_or_default();
        for id in kept.iter().filter(|id| !list.iter().any(|c| &c.id == *id)) {
            self.write_recorded("DELETE FROM channels WHERE id = ?1", [id]);
        }
    }

    pub fn forget_channel(&self, id: &str) {
        self.write_recorded("DELETE FROM channels WHERE id = ?1", [id]);
    }

    /// One kept channel changed without replacing the followed list or deleting its neighbours.
    pub fn update_channel(&self, channel: &crate::protocol::ChannelDto) {
        self.write_recorded(
            "UPDATE channels SET data = ?2 WHERE id = ?1",
            params![channel.id, serde_json::to_string(channel).unwrap_or_default()],
        );
    }

    pub fn set_channel_muted(&self, id: &str, muted: bool) {
        if let Some(mut channel) = self.channel(id) {
            channel.muted = muted;
            self.update_channel(&channel);
        }
    }

    /// When you last opened a channel (0: never), Unix seconds.
    pub fn channel_seen(&self, id: &str) -> i64 {
        self.db.query_row("SELECT seen_ts FROM channels WHERE id = ?1", [id], |r| r.get(0)).unwrap_or(0)
    }

    pub fn set_channel_seen(&self, id: &str, ts: i64) {
        self.write_recorded("UPDATE channels SET seen_ts = ?2 WHERE id = ?1", params![id, ts]);
    }

    /// A post that's kept already: its text (it may have been edited) and its details (the reaction counts).
    pub fn update_post(&self, chat_id: &str, id: &str, text: &str, extra: &serde_json::Value) {
        self.write_recorded("UPDATE messages SET text = ?3 WHERE chat_id = ?1 AND id = ?2", params![chat_id, id, text]);
        self.write_recorded("UPDATE extras SET data = ?3 WHERE chat_id = ?1 AND message_id = ?2", params![chat_id, id, extra.to_string()]);
    }

    /// The server id of the oldest post kept for a channel (where asking for older ones starts).
    pub fn oldest_post(&self, chat_id: &str) -> Option<u64> {
        self.db
            .query_row("SELECT MIN(json_extract(data, '$.channel.serverId')) FROM extras WHERE chat_id = ?1 AND data != ''", [chat_id], |r| {
                r.get::<_, Option<i64>>(0)
            })
            .ok()
            .flatten()
            .map(|n| n as u64)
    }

    pub fn post_server_id(&self, chat_id: &str, id: &str) -> Option<u64> {
        self.db
            .query_row("SELECT json_extract(data, '$.channel.serverId') FROM extras WHERE chat_id = ?1 AND message_id = ?2 AND data != ''", [chat_id, id], |r| {
                r.get::<_, Option<i64>>(0)
            })
            .ok()
            .flatten()
            .map(|n| n as u64)
    }

    /// The channel-specific details kept for a post, when its extras carry them.
    pub fn post_channel(&self, chat_id: &str, id: &str) -> Option<serde_json::Value> {
        let data: String = self
            .db
            .query_row("SELECT data FROM extras WHERE chat_id = ?1 AND message_id = ?2 AND data != ''", [chat_id, id], |r| r.get(0))
            .ok()?;
        serde_json::from_str::<serde_json::Value>(&data).ok()?.get("channel").cloned()
    }

    /// Your reaction to a post ("" none), as kept here.
    pub fn post_mine(&self, chat_id: &str, id: &str) -> Option<String> {
        self.db
            .query_row("SELECT json_extract(data, '$.channel.mine') FROM extras WHERE chat_id = ?1 AND message_id = ?2 AND data != ''", [chat_id, id], |r| {
                r.get::<_, Option<String>>(0)
            })
            .ok()
            .flatten()
            .filter(|mine| !mine.is_empty())
    }

    /// You reacted to a post ("" took it back): the one you had counts one less, the new one one more.
    pub fn set_post_mine(&self, chat_id: &str, id: &str, emoji: &str) {
        let Ok(data) = self.db.query_row("SELECT data FROM extras WHERE chat_id = ?1 AND message_id = ?2", [chat_id, id], |r| r.get::<_, String>(0)) else { return };
        let Ok(mut extra) = serde_json::from_str::<serde_json::Value>(&data) else { return };
        let before = extra["channel"]["mine"].as_str().unwrap_or("").to_string();
        let mut counts: Vec<(String, u64)> = extra["channel"]["reactions"]
            .as_array()
            .map(|all| all.iter().filter_map(|one| Some((one[0].as_str()?.to_string(), one[1].as_u64()?))).collect())
            .unwrap_or_default();
        if !before.is_empty()
            && let Some(old) = counts.iter_mut().find(|(code, _)| *code == before)
        {
            old.1 = old.1.saturating_sub(1);
        }
        if !emoji.is_empty() {
            match counts.iter_mut().find(|(code, _)| code == emoji) {
                Some(now) => now.1 += 1,
                None => counts.push((emoji.to_string(), 1)),
            }
        }
        counts.retain(|(_, n)| *n > 0);
        extra["channel"]["reactions"] = counts.iter().map(|(code, n)| serde_json::json!([code, n])).collect();
        extra["channel"]["mine"] = serde_json::json!(emoji);
        self.write_recorded("UPDATE extras SET data = ?3 WHERE chat_id = ?1 AND message_id = ?2", params![chat_id, id, extra.to_string()]);
    }

    /// The kept post with this server id.
    pub fn post_by_server_id(&self, chat_id: &str, server_id: u64) -> Option<String> {
        self.db
            .query_row(
                "SELECT message_id FROM extras WHERE chat_id = ?1 AND data != '' AND json_extract(data, '$.channel.serverId') = ?2",
                params![chat_id, server_id as i64],
                |r| r.get(0),
            )
            .ok()
    }

    /// New reaction counts for the post with this server id; its message id when it's kept.
    pub fn set_post_reactions(&self, chat_id: &str, server_id: u64, reactions: &[(String, u64)]) -> Option<String> {
        let (id, data): (String, String) = self
            .db
            .query_row(
                "SELECT message_id, data FROM extras WHERE chat_id = ?1 AND data != '' AND json_extract(data, '$.channel.serverId') = ?2",
                params![chat_id, server_id as i64],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .ok()?;
        let mut extra: serde_json::Value = serde_json::from_str(&data).ok()?;
        extra["channel"]["reactions"] = reactions.iter().map(|(emoji, count)| serde_json::json!([emoji, count])).collect();
        self.write_recorded("UPDATE extras SET data = ?3 WHERE chat_id = ?1 AND message_id = ?2", params![chat_id, id, extra.to_string()]);
        Some(id)
    }

    // ───────────── Status updates ─────────────

    /// Status updates newer than `since`, oldest first (see status.rs).
    pub fn statuses(&self, since: i64) -> Vec<crate::protocol::StatusDto> {
        let chat = crate::status::CHAT;
        let rows: Vec<StoredMessage> = self
            .db
            .prepare(
                "SELECT id, from_me, sender, push_name, ts, kind, text, file_name, status FROM messages
                 WHERE chat_id = ?1 AND ts > ?2 AND kind != 'deleted' ORDER BY ts ASC, rowid ASC",
            )
            .and_then(|mut stmt| {
                stmt.query_map(params![chat, since], |r| {
                    Ok(StoredMessage {
                        id: r.get(0)?,
                        from_me: r.get(1)?,
                        sender: r.get(2)?,
                        push_name: r.get(3)?,
                        ts: r.get(4)?,
                        kind: r.get(5)?,
                        text: r.get(6)?,
                        file_name: r.get(7)?,
                        status: r.get(8)?,
                    })
                })?
                .collect()
            })
            .unwrap_or_default();
        let mut people: std::collections::HashMap<String, (String, Option<String>)> = Default::default();
        rows.into_iter()
            .map(|m| {
                let author = if m.from_me { String::new() } else { self.canonical(&m.sender) };
                let (name, avatar) = people
                    .entry(author.clone())
                    .or_insert_with(|| {
                        let key = if author.is_empty() { crate::avatars::SELF_ID } else { author.as_str() };
                        let avatar = self.avatar(key).map(|(_, path, _)| path).filter(|p| !p.is_empty());
                        let name = if author.is_empty() { "My status".to_string() } else { self.person_name(&author, &m.push_name) };
                        (name, avatar)
                    })
                    .clone();
                let seen = self.db.query_row("SELECT 1 FROM status_seen WHERE id = ?1", [&m.id], |_| Ok(())).is_ok();
                let views = if m.from_me {
                    self.receipts(chat, &m.id).iter().filter(|r| r.status >= 3 && !self.is_me(&r.user)).count() as u32
                } else {
                    0
                };
                crate::protocol::StatusDto { author, name, avatar, seen, views, message: self.to_dto(chat, m) }
            })
            .collect()
    }

    /// True when it hadn't been looked at before.
    pub fn set_status_seen(&self, id: &str) -> bool {
        self.write_recorded("INSERT OR IGNORE INTO status_seen(id) VALUES(?1)", [id]) > 0
    }

    pub fn forget_status_seen(&self, id: &str) {
        self.write_recorded("DELETE FROM status_seen WHERE id = ?1", [id]);
    }

    pub fn phone_jid(&self, jid: &str) -> Option<String> {
        self.phone_number(jid).map(|n| format!("{n}@s.whatsapp.net"))
    }

    pub fn pinned_count(&self) -> u32 {
        self.db.query_row("SELECT COUNT(*) FROM chats WHERE pinned > 0", [], |r| r.get(0)).unwrap_or(0)
    }

    /// How many address-book names are on file, and how many of those are filed under a LID:
    /// the tally that says whether an app-state replay brought the whole contact collection.
    pub fn named_contacts(&self) -> (u32, u32) {
        let names = self.db.query_row("SELECT COUNT(*) FROM names WHERE full_name != ''", [], |r| r.get(0)).unwrap_or(0);
        let lids = self
            .db
            .query_row("SELECT COUNT(*) FROM names WHERE full_name != '' AND jid LIKE '%@lid'", [], |r| r.get(0))
            .unwrap_or(0);
        (names, lids)
    }

    /// Small key/value flags (one-time migrations).
    pub fn flag(&self, key: &str) -> bool {
        self.write_recorded("CREATE TABLE IF NOT EXISTS flags(key TEXT PRIMARY KEY)", []);
        self.db.query_row("SELECT 1 FROM flags WHERE key = ?1", [key], |_| Ok(())).is_ok()
    }

    pub fn set_flag(&self, key: &str) -> Result<(), String> {
        if let Err(e) = self.db.execute_batch("CREATE TABLE IF NOT EXISTS flags(key TEXT PRIMARY KEY)") {
            let message = e.to_string();
            self.note_error(e);
            return Err(message);
        }
        if let Err(e) = self.db.execute("INSERT OR IGNORE INTO flags(key) VALUES(?1)", [key]) {
            let message = e.to_string();
            self.note_error(e);
            return Err(message);
        }
        Ok(())
    }

    #[cfg(test)]
    pub(crate) fn make_flags_read_only_for_test(&self) {
        self.db
            .execute_batch("DROP TABLE IF EXISTS flags; CREATE VIEW flags AS SELECT '' AS key")
            .expect("the read-only flags fixture");
    }

    /// Whether a chat setting (`kind`: pin | archive | mute) dated `ts` is the newest heard for that
    /// chat, and if so remembers it. The phone's records are replayed, old after new; only the
    /// newest counts. The same record again counts too (it changes nothing).
    pub fn setting_is_newest(&self, chat_id: &str, kind: &str, ts: i64) -> bool {
        self.write_recorded(
            "CREATE TABLE IF NOT EXISTS setting_times(chat_id TEXT NOT NULL, kind TEXT NOT NULL, ts INTEGER NOT NULL, PRIMARY KEY(chat_id, kind))",
            [],
        );
        let last: Option<i64> = self
            .db
            .query_row("SELECT ts FROM setting_times WHERE chat_id = ?1 AND kind = ?2", params![chat_id, kind], |r| r.get(0))
            .ok();
        if last.is_some_and(|last| ts < last) {
            return false;
        }
        self.write_recorded(
            "INSERT INTO setting_times(chat_id, kind, ts) VALUES(?1, ?2, ?3)
             ON CONFLICT(chat_id, kind) DO UPDATE SET ts = excluded.ts",
            params![chat_id, kind, ts],
        );
        true
    }

    pub fn forget_setting_times(&self) {
        self.write_recorded("DROP TABLE IF EXISTS setting_times", []);
    }

    /// A new link: the one-time jobs are this link's to do again (all but `keep`).
    pub fn reset_flags(&self, keep: &str) {
        self.write_recorded("CREATE TABLE IF NOT EXISTS flags(key TEXT PRIMARY KEY)", []);
        self.write_recorded("DELETE FROM flags WHERE key != ?1", [keep]);
    }

    /// A chat's settings (pinned, archived, muted) that arrived under its other address before the
    /// chat itself did: they're moved onto the chat, and the empty row they sat on goes.
    pub fn adopt_settings(&self, from: &str, to: &str) {
        if from == to {
            return;
        }
        self.write_recorded(
            "UPDATE chats SET
                pinned   = MAX(pinned, COALESCE((SELECT pinned FROM chats WHERE id = ?1), 0)),
                archived = MAX(archived, COALESCE((SELECT archived FROM chats WHERE id = ?1), 0)),
                mute_end = CASE WHEN mute_end = 0 THEN COALESCE((SELECT mute_end FROM chats WHERE id = ?1), 0) ELSE mute_end END
             WHERE id = ?2 AND EXISTS (SELECT 1 FROM chats WHERE id = ?1 AND COALESCE(last_ts, 0) = 0)",
            params![from, to],
        );
        self.write_recorded("DELETE FROM chats WHERE id = ?1 AND COALESCE(last_ts, 0) = 0", [from]);
    }

    pub fn remove_flag(&self, key: &str) {
        self.write_recorded("CREATE TABLE IF NOT EXISTS flags(key TEXT PRIMARY KEY)", []);
        self.write_recorded("DELETE FROM flags WHERE key = ?1", [key]);
    }

    pub fn increment_unread(&self, chat_id: &str) {
        self.write_recorded("UPDATE chats SET unread = unread + 1, marked_unread = 0 WHERE id = ?1", [chat_id]);
    }

    pub fn mark_read(&self, chat_id: &str) {
        self.write_recorded("UPDATE chats SET unread = 0, marked_unread = 0 WHERE id = ?1", [chat_id]);
    }

    /// "Mark as unread": a dot in the list, until the chat is opened.
    pub fn set_marked_unread(&self, chat_id: &str, marked: bool) {
        self.write_recorded("UPDATE chats SET marked_unread = ?2 WHERE id = ?1", params![chat_id, marked]);
    }

    // ───────────── Disappearing messages ─────────────

    /// The chat's timer in seconds (0: off).
    pub fn ephemeral(&self, chat_id: &str) -> u32 {
        self.db.query_row("SELECT ephemeral FROM chats WHERE id = ?1", [chat_id], |r| r.get(0)).unwrap_or(0)
    }

    pub fn set_ephemeral(&self, chat_id: &str, seconds: u32) -> bool {
        self.write_recorded("UPDATE chats SET ephemeral = ?2 WHERE id = ?1 AND ephemeral != ?2", params![chat_id, seconds]) > 0
    }

    /// When the message goes (Unix seconds; `seconds` 0 leaves it).
    pub fn set_expiry(&self, chat_id: &str, message_id: &str, sent_at: i64, seconds: u32) {
        if seconds > 0 {
            self.write_recorded(
                "UPDATE messages SET expires_at = ?3 WHERE chat_id = ?1 AND id = ?2",
                params![chat_id, message_id, sent_at + i64::from(seconds)],
            );
        }
    }

    /// Messages whose time is up (starred ones stay, like kept ones on the phone).
    pub fn expired(&self, now: i64) -> Vec<(String, String)> {
        let Ok(mut stmt) = self
            .db
            .prepare("SELECT chat_id, id FROM messages WHERE expires_at > 0 AND expires_at <= ?1 AND starred = 0 LIMIT 500")
        else {
            return Vec::new();
        };
        stmt.query_map([now], |r| Ok((r.get(0)?, r.get(1)?))).map(|rows| rows.flatten().collect()).unwrap_or_default()
    }

    /// The newest message in a chat (for archive / read state synced to the phone).
    pub fn last_message(&self, chat_id: &str) -> Option<StoredMessage> {
        self.db
            .query_row(
                "SELECT id, from_me, sender, push_name, ts, kind, text, file_name, status
                 FROM messages WHERE chat_id = ?1 AND kind != 'system' ORDER BY ts DESC, rowid DESC LIMIT 1",
                [chat_id],
                |r| {
                    Ok(StoredMessage {
                        id: r.get(0)?,
                        from_me: r.get(1)?,
                        sender: r.get(2)?,
                        push_name: r.get(3)?,
                        ts: r.get(4)?,
                        kind: r.get(5)?,
                        text: r.get(6)?,
                        file_name: r.get(7)?,
                        status: r.get(8)?,
                    })
                },
            )
            .ok()
    }

    /// The newest channel post as the same structured, mention-normalized line a chat row carries.
    /// `last_message` excludes system notices, so this projection has no extras notice to attach.
    pub fn channel_preview(&self, chat_id: &str) -> Option<(i64, PreviewDto)> {
        let last = self.last_message(chat_id)?;
        let preview = preview(
            &last.kind,
            &plain_mentions(&self.render_mentions(&last.text)),
            &last.file_name,
        );
        Some((last.ts, preview))
    }

    /// Store one self-chosen name state. The row-value comparison is the same ordering People
    /// uses across aliases: time, source priority, empty tombstone, then the value itself.
    pub fn set_push_name(&self, jid: &str, name: &str, source: PushNameSource, ts: i64) {
        let jid = normalize_jid(jid);
        let (source_name, priority) = source.metadata();
        if let Err(e) = self.db.execute(
            "INSERT INTO names(jid, push_name, push_name_ts, push_name_source, push_name_priority)
             VALUES(?1, ?2, ?3, ?4, ?5)
             ON CONFLICT(jid) DO UPDATE SET
                push_name = excluded.push_name,
                push_name_ts = excluded.push_name_ts,
                push_name_source = excluded.push_name_source,
                push_name_priority = excluded.push_name_priority
             WHERE (excluded.push_name_ts, excluded.push_name_priority,
                    excluded.push_name = '', excluded.push_name)
                 > (names.push_name_ts, names.push_name_priority,
                    names.push_name = '', names.push_name)",
            params![jid, name, ts, source_name, priority],
        ) {
            log::warn!("could not store the name {jid} chose: {e}");
            self.note_error(e);
        }
    }

    /// Store one address-book name state, including an explicit empty tombstone.
    pub fn set_full_name(&self, jid: &str, name: &str, source: FullNameSource, ts: i64) {
        let jid = normalize_jid(jid);
        let (source_name, priority) = source.metadata();
        if let Err(e) = self.db.execute(
            "INSERT INTO names(jid, full_name, full_name_ts, full_name_source, full_name_priority)
             VALUES(?1, ?2, ?3, ?4, ?5)
             ON CONFLICT(jid) DO UPDATE SET
                full_name = excluded.full_name,
                full_name_ts = excluded.full_name_ts,
                full_name_source = excluded.full_name_source,
                full_name_priority = excluded.full_name_priority
             WHERE (excluded.full_name_ts, excluded.full_name_priority,
                    excluded.full_name = '', excluded.full_name)
                 > (names.full_name_ts, names.full_name_priority,
                    names.full_name = '', names.full_name)",
            params![jid, name, ts, source_name, priority],
        ) {
            log::warn!("could not store the contact name for {jid}: {e}");
            self.note_error(e);
        }
    }

    /// Write one full-name state to every known alternate. Removals use this so no alias can
    /// keep resurrecting the deleted address-book name; local saves use it for the same reason.
    pub fn set_full_name_everywhere(&self, jid: &str, name: &str, source: FullNameSource, ts: i64) -> usize {
        let addresses = self.one(jid).addresses(jid);
        for address in &addresses {
            self.set_full_name(address, name, source, ts);
        }
        addresses.len()
    }

    /// Forget the address-book name, not the person's self-chosen pushname. An untimed full
    /// replay passes zero, which remains older than timed evidence rather than erasing it.
    pub fn remove_full_name(&self, jid: &str, ts: i64) -> usize {
        self.set_full_name_everywhere(jid, "", FullNameSource::Removal, ts)
    }

    /// Forget everything (after logging out).
    pub fn clear(&self) {
        self.write_recorded_batch(
            "DELETE FROM messages; DELETE FROM chats; DELETE FROM names; DELETE FROM aliases; DELETE FROM avatars; DELETE FROM media; DELETE FROM quotes; DELETE FROM reactions; DELETE FROM numbers; DELETE FROM extras; DELETE FROM polls; DELETE FROM poll_votes; DELETE FROM pins; DELETE FROM status_seen; DELETE FROM channels;",
        );
    }

    /// (picture_id, path, checked_at) for a cached profile picture.
    pub fn avatar(&self, jid: &str) -> Option<(String, String, i64)> {
        self.db
            .query_row("SELECT picture_id, path, checked_at FROM avatars WHERE jid = ?1", [jid], |r| {
                Ok((r.get(0)?, r.get(1)?, r.get(2)?))
            })
            .optional()
            .ok()
            .flatten()
    }

    /// LID chats recorded as having no picture count as never checked again.
    pub fn forget_missing_lid_avatars(&self) {
        self.write_recorded("DELETE FROM avatars WHERE path = '' AND jid LIKE '%@lid'", []);
    }

    pub fn set_avatar(&self, jid: &str, picture_id: &str, path: &str, checked_at: i64) {
        self.write_recorded(
            "INSERT INTO avatars(jid, picture_id, path, checked_at) VALUES(?1, ?2, ?3, ?4)
             ON CONFLICT(jid) DO UPDATE SET picture_id = excluded.picture_id, path = excluded.path, checked_at = excluded.checked_at",
            params![jid, picture_id, path, checked_at],
        );
    }

    /// Chats whose picture was never fetched or was last checked before `older_than`, most recent first.
    pub fn chats_needing_avatar(&self, older_than: i64) -> Vec<String> {
        let Ok(mut stmt) = self.db.prepare(
            "SELECT c.id FROM chats c LEFT JOIN avatars a ON a.jid = c.id
             WHERE c.last_ts > 0 AND (a.jid IS NULL OR a.checked_at < ?1)
             ORDER BY c.pinned DESC, c.last_ts DESC",
        ) else {
            return Vec::new();
        };
        stmt.query_map([older_than], |r| r.get(0)).map(|rows| rows.flatten().collect()).unwrap_or_default()
    }

    // ───────────── Reads ─────────────

    /// Chats that have at least one message, pinned first, newest first.
    pub fn chats(&self) -> Vec<ChatDto> {
        // Chats with something in them, and your favourites even when this PC has none of their messages.
        let sql = format!(
            "{CHAT_SELECT} WHERE c.last_ts > 0 OR c.id IN (SELECT jid FROM favorite_chats)
             OR c.id IN (SELECT chat_id FROM aliases WHERE alt IN (SELECT jid FROM favorite_chats))
             ORDER BY c.pinned DESC, c.last_ts DESC"
        );
        self.query_chats(&sql, [])
    }

    pub fn chat(&self, id: &str) -> Option<ChatDto> {
        let id = normalize_jid(id);
        let sql = format!("{CHAT_SELECT} WHERE c.id = ?1");
        self.query_chats(&sql, [&id]).into_iter().next()
    }

    fn query_chats<P: rusqlite::Params>(&self, sql: &str, params: P) -> Vec<ChatDto> {
        let Ok(mut stmt) = self.db.prepare(sql) else { return Vec::new() };
        let now = unix_now();
        let rows = stmt.query_map(params, |r| {
            Ok((
                r.get::<_, String>(0)?,
                r.get::<_, String>(1)?,
                r.get::<_, bool>(2)?,
                r.get::<_, u32>(3)?,
                r.get::<_, i64>(4)?,
                r.get::<_, bool>(5)?,
                r.get::<_, i64>(6)?,
                r.get::<_, i64>(7)?,
                r.get::<_, Option<String>>(8)?,
                r.get::<_, Option<String>>(9)?,
                r.get::<_, Option<String>>(10)?,
                r.get::<_, Option<bool>>(11)?,
                r.get::<_, Option<u8>>(12)?,
                r.get::<_, Option<String>>(13)?,
                r.get::<_, Option<String>>(14)?,
                r.get::<_, Option<String>>(15)?,
                r.get::<_, bool>(16)?,
                r.get::<_, String>(17)?,
                r.get::<_, u32>(18)?,
                r.get::<_, bool>(19)?,
                r.get::<_, Option<String>>(20)?,
            ))
        });
        let Ok(rows) = rows else { return Vec::new() };
        let rows: Vec<_> = rows.flatten().collect();
        // Who the list names: each chat, and whoever spoke last in it — read together, rather
        // than a name, a picture and a number per chat, each of them a statement of its own.
        let mut addresses: Vec<String> = Vec::with_capacity(rows.len() * 2);
        for row in &rows {
            addresses.push(row.0.clone());
            if let Some(sender) = &row.13 {
                if !sender.is_empty() {
                    addresses.push(sender.clone());
                }
            }
        }
        let people = self.people(&addresses);
        rows.into_iter()
            .map(|(id, name, is_group, unread, pinned, archived, mute_end, last_ts, kind, text, file_name, from_me, status, sender, push_name, avatar, blocked, pinned_msg, ephemeral, marked_unread, extra)| {
                let kind = kind.unwrap_or_default();
                let from_me = from_me.unwrap_or(false);
                let presentation = people.presentation(&id, "");
                let saved = !is_group && !presentation.full_name.is_empty();
                let push = if is_group { None } else { presentation.push_name.clone() };
                let phone = if is_group { None } else { people.phone(&id).and_then(|n| phone_parts(&n)) };
                let _ = pinned_msg;
                let pinned_messages = self.pins(&id);
                let last_sender = match (&sender, is_group && !from_me) {
                    (Some(s), true) => Some(short_name(&people.label(s, push_name.as_deref().unwrap_or("")))),
                    _ => None,
                };
                // A group keeps its subject. A 1:1 row uses the same identity projection as every
                // bubble and contact: a stale chats.name cannot outlive removal or outrank a
                // pushname. The server's masked number survives only when no identity name exists.
                let name = if is_group {
                    name
                } else if is_masked_number(&name) && presentation.name == pretty_jid(&normalize_jid(&id)) {
                    name
                } else {
                    presentation.name.clone()
                };
                // The row says what the last message says, in the app's words when that message is
                // a notice: the notice travels with the line, since only the app has the words.
                let mut preview = preview(&kind, &plain_mentions(&self.render_mentions(text.as_deref().unwrap_or(""))), file_name.as_deref().unwrap_or(""));
                preview.notice = extra.and_then(|data| serde_json::from_str::<serde_json::Value>(&data).ok()).and_then(|extra| extra.get("notice").cloned());
                ChatDto {
                    name,
                    preview,
                    muted: mute_end == -1 || mute_end > now,
                    last_from_me: from_me,
                    // Messages to yourself are read as they're sent (blue ticks, like the phone).
                    last_status: if from_me && self.is_me(&id) { 3 } else { status.unwrap_or(0) },
                    ephemeral,
                    marked_unread: marked_unread && unread == 0,
                    id,
                    is_group,
                    unread,
                    pinned: pinned > 0,
                    pinned_at: pinned,
                    archived,
                    last_ts,
                    last_sender,
                    avatar: avatar.filter(|p| !p.is_empty()),
                    blocked,
                    saved,
                    push_name: push,
                    phone,
                    pinned_messages,
                }
            })
            .collect()
    }

    /// The newest `limit` messages of a chat, oldest first.
    pub fn messages(&self, chat_id: &str, limit: u32) -> Vec<MessageDto> {
        let Ok(mut stmt) = self.db.prepare(
            &format!("{BUBBLE_SELECT} WHERE m.chat_id = ?1 ORDER BY m.ts DESC, m.rowid DESC LIMIT ?2"),
        ) else {
            return Vec::new();
        };
        let rows = stmt.query_map(params![chat_id, limit], |r| self.loaded(r));
        let Ok(rows) = rows else { return Vec::new() };
        let mut out = self.page(chat_id, rows.flatten().collect());
        out.reverse();
        out
    }

    /// Up to `limit` messages older than the anchor message, oldest first.
    /// Newest first, up to 300: text, captions and file names containing `query`
    /// (case-insensitive for Latin letters).
    pub fn search(&self, chat_id: &str, query: &str) -> Vec<MessageDto> {
        let needle = query.trim().to_lowercase();
        if needle.is_empty() {
            return Vec::new();
        }
        // Read as a page is, and put together the same way: a search of three hundred hits used to
        // ask the store six times for each of them.
        let sql = format!(
            "{BUBBLE_SELECT}
             WHERE m.chat_id = ?1 AND m.kind NOT IN ('system', 'deleted')
               AND (instr(lower(m.text), ?2) > 0 OR instr(lower(m.file_name), ?2) > 0)
             ORDER BY m.ts DESC, m.rowid DESC LIMIT 300"
        );
        let rows: Vec<Loaded> = self
            .db
            .prepare(&sql)
            .and_then(|mut stmt| {
                stmt.query_map(params![chat_id, needle], |r| self.loaded(r))?
                    .collect()
            })
            .unwrap_or_default();
        self.page(chat_id, rows)
    }

    /// The oldest message's time in a chat.
    pub fn oldest_ts(&self, chat_id: &str) -> Option<i64> {
        self.db.query_row("SELECT MIN(ts) FROM messages WHERE chat_id = ?1", [chat_id], |r| r.get(0)).ok().flatten()
    }

    /// The first message on or after `ts` (else the last one before it).
    pub fn message_at(&self, chat_id: &str, ts: i64) -> Option<(String, i64)> {
        let after = self
            .db
            .query_row(
                "SELECT id, ts FROM messages WHERE chat_id = ?1 AND ts >= ?2 AND kind != 'system' ORDER BY ts, rowid LIMIT 1",
                params![chat_id, ts],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .ok();
        after.or_else(|| {
            self.db
                .query_row(
                    "SELECT id, ts FROM messages WHERE chat_id = ?1 AND ts < ?2 AND kind != 'system' ORDER BY ts DESC, rowid DESC LIMIT 1",
                    params![chat_id, ts],
                    |r| Ok((r.get(0)?, r.get(1)?)),
                )
                .ok()
        })
    }

    pub fn messages_before(&self, chat_id: &str, before_ts: i64, before_id: &str, limit: u32) -> Vec<MessageDto> {
        let Ok(mut stmt) = self.db.prepare(
            &format!("{BUBBLE_SELECT}
             WHERE m.chat_id = ?1
               AND (m.ts < ?2 OR (m.ts = ?2 AND m.rowid < IFNULL((SELECT rowid FROM messages WHERE chat_id = ?1 AND id = ?3), -1)))
             ORDER BY m.ts DESC, m.rowid DESC LIMIT ?4"),
        ) else {
            return Vec::new();
        };
        let rows = stmt.query_map(params![chat_id, before_ts, before_id, limit], |r| self.loaded(r));
        let Ok(rows) = rows else { return Vec::new() };
        let mut out = self.page(chat_id, rows.flatten().collect());
        out.reverse();
        out
    }

    /// Up to `limit` messages newer than the anchor, oldest first. Together with
    /// [`Store::messages_before`] this reads a real around-window, including a target that is
    /// inside the visible time span but missing from the view's current collection.
    pub fn messages_after(&self, chat_id: &str, after_ts: i64, after_id: &str, limit: u32) -> Vec<MessageDto> {
        let Ok(mut stmt) = self.db.prepare(
            &format!("{BUBBLE_SELECT}
             WHERE m.chat_id = ?1
               AND (m.ts > ?2 OR (m.ts = ?2 AND m.rowid > IFNULL((SELECT rowid FROM messages WHERE chat_id = ?1 AND id = ?3), -1)))
             ORDER BY m.ts ASC, m.rowid ASC LIMIT ?4"),
        ) else {
            return Vec::new();
        };
        let rows = stmt.query_map(params![chat_id, after_ts, after_id, limit], |r| self.loaded(r));
        let Ok(rows) = rows else { return Vec::new() };
        self.page(chat_id, rows.flatten().collect())
    }

    pub fn message(&self, chat_id: &str, id: &str) -> Option<StoredMessage> {
        self.db
            .query_row(
                "SELECT id, from_me, sender, push_name, ts, kind, text, file_name, status
                 FROM messages WHERE chat_id = ?1 AND id = ?2",
                [chat_id, id],
                |r| {
                    Ok(StoredMessage {
                        id: r.get(0)?,
                        from_me: r.get(1)?,
                        sender: r.get(2)?,
                        push_name: r.get(3)?,
                        ts: r.get(4)?,
                        kind: r.get(5)?,
                        text: r.get(6)?,
                        file_name: r.get(7)?,
                        status: r.get(8)?,
                    })
                },
            )
            .optional()
            .ok()
            .flatten()
    }

    /// The store's exact page ordering for one message: `(ts, rowid)`.
    pub fn message_order(&self, chat_id: &str, id: &str) -> Option<(i64, i64)> {
        self.db
            .query_row(
                "SELECT ts, rowid FROM messages WHERE chat_id = ?1 AND id = ?2",
                [chat_id, id],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()
            .ok()
            .flatten()
    }

    /// Newest stored message of a chat: (id, from_me, ts).
    pub fn newest(&self, chat_id: &str) -> Option<(String, bool, i64)> {
        self.db
            .query_row(
                "SELECT id, from_me, ts FROM messages WHERE chat_id = ?1 ORDER BY ts DESC, rowid DESC LIMIT 1",
                [chat_id],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )
            .optional()
            .ok()
            .flatten()
    }

    /// One row of [`BUBBLE_SELECT`], read into the pieces a bubble shows.
    fn loaded(&self, r: &rusqlite::Row) -> rusqlite::Result<Loaded> {
        // NULL when the message has no attachment (it is a LEFT JOIN).
        let path: Option<String> = r.get(17)?;
        let file = path.filter(|p| !p.is_empty() && self.file_present(p));
        Ok(Loaded {
            m: StoredMessage {
                id: r.get(0)?,
                from_me: r.get(1)?,
                sender: r.get(2)?,
                push_name: r.get(3)?,
                ts: r.get(4)?,
                kind: r.get(5)?,
                text: r.get(6)?,
                file_name: r.get(7)?,
                status: r.get(8)?,
            },
            starred: r.get(9)?,
            edited: r.get(10)?,
            forwarded: r.get(11)?,
            // A cleared cache folder shouldn't point at missing files.
            media: match r.get::<_, Option<String>>(12)? {
                Some(mime) => Some(MediaDto {
                    mime,
                    width: r.get(13)?,
                    height: r.get(14)?,
                    seconds: r.get(15)?,
                    waveform: r.get::<_, Option<Vec<u8>>>(16)?.unwrap_or_default(),
                    path: file.clone(),
                }),
                None => None,
            },
            // The preview is only a placeholder for a file that isn't here yet: once the
            // attachment is on disk the bubble draws it, and the base64 would be a few KB of every
            // page's payload for nothing.
            thumb: if file.is_some() { None } else { r.get::<_, Option<Vec<u8>>>(18)? },
            data: r.get::<_, Option<String>>(19)?.unwrap_or_default(),
        })
    }

    /// The bubble of a message whose parts came with it: nothing is asked per message.
    /// The bubble of a message whose parts came with it: the page's people, replies and reactions
    /// are to hand, so nothing is asked per message.
    fn to_dto_loaded(
        &self,
        chat_id: &str,
        loaded: Loaded,
        people: &People,
        replies: &HashMap<String, ReplyDto>,
        reactions: &HashMap<String, (Vec<String>, Option<String>)>,
    ) -> MessageDto {
        let m = loaded.m;
        let sender_name = if m.from_me { String::new() } else { people.label(&m.sender, &m.push_name) };
        let from_a_group = !m.from_me && chat_id.ends_with("@g.us");
        let avatar = from_a_group.then(|| people.picture(&m.sender)).flatten();
        let phone = from_a_group.then(|| people.phone(&m.sender).map(|n| format_phone(&n))).flatten();
        let reply = replies.get(&m.id).cloned();
        let (reactions, my_reaction) = reactions.get(&m.id).cloned().unwrap_or_default();
        let (thumb, extra) = self.extra_from(chat_id, &m.id, loaded.thumb, &loaded.data);
        MessageDto {
            thumb,
            extra,
            avatar,
            phone,
            starred: loaded.starred,
            edited: loaded.edited,
            forwarded: loaded.forwarded,
            media: loaded.media,
            reply,
            reactions,
            my_reaction,
            id: m.id,
            from_me: m.from_me,
            sender: m.sender,
            sender_name,
            ts: m.ts,
            kind: m.kind,
            text: self.render_mentions(&m.text),
            file_name: m.file_name,
            status: if m.from_me && self.is_me(chat_id) { m.status.max(3) } else { m.status },
        }
    }

    pub fn to_dto(&self, chat_id: &str, m: StoredMessage) -> MessageDto {
        // One message is one person: their name, picture and number are read together.
        let people = self.one(&m.sender);
        let sender_name = if m.from_me { String::new() } else { people.label(&m.sender, &m.push_name) };
        // In a group each bubble says whose it is: their picture beside it, and their number,
        // which their contact card (a tap on either) shows and messages them by.
        let from_a_group = !m.from_me && chat_id.ends_with("@g.us");
        let avatar = from_a_group.then(|| people.picture(&m.sender)).flatten();
        let phone = from_a_group.then(|| people.phone(&m.sender).map(|n| format_phone(&n))).flatten();
        let media = self.media_dto(chat_id, &m.id);
        let reply = self.reply_dto(chat_id, &m.id);
        let (reactions, my_reaction) = self.reactions(chat_id, &m.id);
        let (starred, edited, forwarded): (bool, bool, u32) = self
            .db
            .query_row("SELECT starred, edited, forwarded FROM messages WHERE chat_id = ?1 AND id = ?2", [chat_id, &m.id], |r| {
                Ok((r.get(0)?, r.get(1)?, r.get(2)?))
            })
            .unwrap_or((false, false, 0));
        let (thumb, extra) = self.extra(chat_id, &m.id);
        MessageDto {
            thumb,
            extra,
            avatar,
            phone,
            starred,
            edited,
            forwarded,
            media,
            reply,
            reactions,
            my_reaction,
            id: m.id,
            from_me: m.from_me,
            sender: m.sender,
            sender_name,
            ts: m.ts,
            kind: m.kind,
            text: self.render_mentions(&m.text),
            file_name: m.file_name,
            status: if m.from_me && self.is_me(chat_id) { m.status.max(3) } else { m.status },
        }
    }

    // ───────────── Extras ─────────────

    /// True when this message had no preview/details stored yet.
    pub fn insert_extra(&self, chat_id: &str, message_id: &str, thumb: &[u8], extra: Option<&serde_json::Value>) -> bool {
        if thumb.is_empty() && extra.is_none() {
            return false;
        }
        self.write_recorded(
            "INSERT OR IGNORE INTO extras(chat_id, message_id, thumb, data) VALUES(?1, ?2, ?3, ?4)",
            params![
                chat_id,
                message_id,
                (!thumb.is_empty()).then_some(thumb),
                extra.map(|e| e.to_string()).unwrap_or_default()
            ],
        ) > 0
    }

    /// (preview as base64, details) for the UI. Polls get their current results too.
    fn extra(&self, chat_id: &str, message_id: &str) -> (Option<String>, Option<serde_json::Value>) {
        let (thumb, data) = self
            .db
            .query_row(
                "SELECT thumb, data FROM extras WHERE chat_id = ?1 AND message_id = ?2",
                [chat_id, message_id],
                |r| Ok((r.get::<_, Option<Vec<u8>>>(0)?, r.get::<_, String>(1)?)),
            )
            .unwrap_or((None, String::new()));
        self.extra_from(chat_id, message_id, thumb, &data)
    }

    /// The same, from columns that came with the message.
    fn extra_from(
        &self,
        chat_id: &str,
        message_id: &str,
        thumb: Option<Vec<u8>>,
        data: &str,
    ) -> (Option<String>, Option<serde_json::Value>) {
        let (thumb, mut extra) = (
            thumb.filter(|t| !t.is_empty()).map(|t| base64(&t)),
            serde_json::from_str::<serde_json::Value>(data).ok(),
        );
        if let Some(obj) = extra.as_mut().and_then(|e| e.as_object_mut()).filter(|o| o.contains_key("options")) {
            let (votes, mine) = self.poll_results(chat_id, message_id);
            obj.insert("votes".into(), votes);
            obj.insert("mine".into(), mine);
        }
        (thumb, extra)
    }

    // ───────────── Sticker panel ─────────────

    /// A sticker starred on the phone (or its new CDN reference); keeps the downloaded file
    /// and its place in the list. `ts` is when the star happened (the mutation's own action
    /// time), not the local filing time — a full sync re-files everything and would
    /// otherwise order the panel by replay order instead of star order.
    pub fn set_favorite(&self, key: &str, m: &Media, ts: i64) {
        self.upsert_sticker_media(FAVORITES, key, m);
        self.write_recorded(
            "INSERT INTO favorite_stickers(key, ts) VALUES(?1, ?2)
             ON CONFLICT(key) DO UPDATE SET ts = excluded.ts",
            params![key, ts],
        );
    }

    /// New sticker metadata for a favorite.
    pub fn upsert_sticker_media(&self, chat_id: &str, key: &str, m: &Media) {
        debug_assert_eq!(m.media_type, "sticker");
        self.upsert_media(chat_id, key, m);
    }

    /// Refresh an attachment without discarding its downloaded file. A changed CDN path clears
    /// only the missing-file marker, so the next request can discover the new ciphertext.
    pub fn upsert_media(&self, chat_id: &str, key: &str, m: &Media) {
        let emojis = serde_json::to_string(&m.emojis).unwrap_or_default();
        self.write_recorded(
            "INSERT INTO media(chat_id, message_id, media_type, direct_path, media_key, file_sha256,
                               file_enc_sha256, file_length, mimetype, width, height, seconds, waveform,
                               url, media_key_timestamp, sticker_sent_ts, animated, is_lottie, emojis,
                               accessibility_label, is_avatar, is_ai_sticker, premium, reuploaded)
             VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20, ?21, ?22, ?23, ?24)
             ON CONFLICT(chat_id, message_id) DO UPDATE SET
                media_type = excluded.media_type,
                direct_path = CASE WHEN excluded.direct_path <> '' THEN excluded.direct_path ELSE media.direct_path END,
                media_key = CASE WHEN length(excluded.media_key) > 0 THEN excluded.media_key ELSE media.media_key END,
                file_sha256 = CASE WHEN length(excluded.file_sha256) > 0 THEN excluded.file_sha256 ELSE media.file_sha256 END,
                file_enc_sha256 = CASE WHEN length(excluded.file_enc_sha256) > 0 THEN excluded.file_enc_sha256 ELSE media.file_enc_sha256 END,
                file_length = CASE WHEN excluded.file_length > 0 THEN excluded.file_length ELSE media.file_length END,
                mimetype = CASE WHEN excluded.mimetype <> '' THEN excluded.mimetype ELSE media.mimetype END,
                width = CASE WHEN excluded.width > 0 THEN excluded.width ELSE media.width END,
                height = CASE WHEN excluded.height > 0 THEN excluded.height ELSE media.height END,
                seconds = CASE WHEN excluded.seconds > 0 THEN excluded.seconds ELSE media.seconds END,
                waveform = COALESCE(excluded.waveform, media.waveform),
                url = CASE WHEN excluded.url <> '' THEN excluded.url ELSE media.url END,
                media_key_timestamp = CASE WHEN excluded.media_key_timestamp > 0 THEN excluded.media_key_timestamp ELSE media.media_key_timestamp END,
                sticker_sent_ts = CASE WHEN excluded.sticker_sent_ts > 0 THEN excluded.sticker_sent_ts ELSE media.sticker_sent_ts END,
                animated = CASE
                    WHEN length(excluded.file_sha256) > 0 AND excluded.file_sha256 <> media.file_sha256 THEN excluded.animated
                    ELSE media.animated OR excluded.animated END,
                is_lottie = CASE
                    WHEN length(excluded.file_sha256) > 0 AND excluded.file_sha256 <> media.file_sha256 THEN excluded.is_lottie
                    ELSE media.is_lottie OR excluded.is_lottie END,
                emojis = CASE
                    WHEN length(excluded.file_sha256) > 0 AND excluded.file_sha256 <> media.file_sha256 THEN excluded.emojis
                    WHEN excluded.emojis <> '[]' THEN excluded.emojis ELSE media.emojis END,
                accessibility_label = CASE
                    WHEN length(excluded.file_sha256) > 0 AND excluded.file_sha256 <> media.file_sha256 THEN excluded.accessibility_label
                    WHEN excluded.accessibility_label <> '' THEN excluded.accessibility_label ELSE media.accessibility_label END,
                is_avatar = CASE
                    WHEN length(excluded.file_sha256) > 0 AND excluded.file_sha256 <> media.file_sha256 THEN excluded.is_avatar
                    ELSE media.is_avatar OR excluded.is_avatar END,
                is_ai_sticker = CASE
                    WHEN length(excluded.file_sha256) > 0 AND excluded.file_sha256 <> media.file_sha256 THEN excluded.is_ai_sticker
                    ELSE media.is_ai_sticker OR excluded.is_ai_sticker END,
                premium = CASE
                    WHEN length(excluded.file_sha256) > 0 AND excluded.file_sha256 <> media.file_sha256 THEN excluded.premium
                    WHEN excluded.premium <> 0 THEN excluded.premium ELSE media.premium END,
                reuploaded = CASE
                    WHEN length(excluded.file_sha256) > 0 AND excluded.file_sha256 <> media.file_sha256 THEN excluded.reuploaded
                    ELSE media.reuploaded OR excluded.reuploaded END,
                path = CASE
                    WHEN length(excluded.file_sha256) > 0 AND excluded.file_sha256 <> media.file_sha256 THEN ''
                    WHEN media.path = ?25 AND excluded.direct_path <> ''
                         AND excluded.direct_path <> media.direct_path THEN ''
                    ELSE media.path END",
            params![chat_id, key, m.media_type, m.direct_path, m.media_key, m.file_sha256, m.file_enc_sha256,
                    m.file_length as i64, m.mimetype, m.width, m.height, m.seconds,
                    (!m.waveform.is_empty()).then_some(&m.waveform), m.url, m.media_key_timestamp, m.sticker_sent_ts,
                    m.animated, m.is_lottie, emojis, m.accessibility_label, m.is_avatar, m.is_ai_sticker,
                    m.premium, m.reuploaded, crate::media::GONE],
        );
    }

    fn favorite_keys_for_hash(&self, hash: &[u8]) -> Vec<String> {
        self.db
            .prepare("SELECT key FROM favorite_stickers")
            .and_then(|mut stmt| {
                stmt.query_map([], |r| r.get::<_, String>(0))?
                    .collect::<Result<Vec<String>, _>>()
            })
            .unwrap_or_default()
            .into_iter()
            .filter(|key| sticker_file_hash(key).as_deref() == Some(hash))
            .collect()
    }

    /// Favourites whose key is this sticker file's hash and that have no file of their own:
    /// re-file them under this message's media details and return their keys. A star can
    /// arrive before the message, or the file can come back from the phone's favourites tray.
    pub fn heal_favorite_from_copy(&self, m: &Media) -> Vec<String> {
        if m.media_type != "sticker" || m.file_sha256.len() != 32 || m.direct_path.is_empty() {
            return Vec::new();
        }
        let mut healed = Vec::new();
        for key in self.favorite_keys_for_hash(&m.file_sha256) {
            let path: Option<String> = self
                .db
                .query_row(
                    "SELECT path FROM media WHERE chat_id = ?1 AND message_id = ?2",
                    params![FAVORITES, &key],
                    |r| r.get(0),
                )
                .ok();
            if let Some(p) = &path
                && !p.is_empty()
                && p != crate::media::GONE
                && std::path::Path::new(p).exists()
            {
                continue; // the favourite already has its own file
            }
            let ts = self
                .db
                .query_row("SELECT ts FROM favorite_stickers WHERE key = ?1", [&key], |r| r.get(0))
                .unwrap_or_else(|_| unix_now());
            self.set_favorite(&key, m, ts);
            self.set_media_path(FAVORITES, &key, "");
            healed.push(key);
        }
        healed
    }

    /// Copy a chat sticker's sound track to each matching favorite. The favorite gets its own
    /// download rather than a link to the chat's file, so unstarring cannot delete the chat's copy.
    /// Returns keys whose metadata changed or whose own file needs to be fetched.
    pub fn heal_favorite_audio_from_copy(&self, sticker: &Media, sound: &Media) -> Vec<String> {
        if sticker.media_type != "sticker"
            || sticker.file_sha256.len() != 32
            || sound.media_type != "sticker_audio"
            || sound.direct_path.is_empty()
        {
            return Vec::new();
        }
        let mut changed = Vec::new();
        for key in self.favorite_keys_for_hash(&sticker.file_sha256) {
            let sound_id = sound_key(&key);
            let existing = self.media(FAVORITES, &sound_id);
            let present = existing.as_ref().is_some_and(|(_, path)| {
                !path.is_empty()
                    && path != crate::media::GONE
                    && std::path::Path::new(path).exists()
            });
            let metadata_changed = existing.as_ref().is_none_or(|(old, _)| old != sound);
            if !metadata_changed && present {
                continue;
            }
            if metadata_changed {
                self.upsert_media(FAVORITES, &sound_id, sound);
            }
            if !present {
                self.set_media_path(FAVORITES, &sound_id, "");
            }
            changed.push(key);
        }
        changed
    }

    pub fn remove_favorite(&self, key: &str) {
        self.write_recorded("DELETE FROM favorite_stickers WHERE key = ?1", [key]);
        for message_id in [key.to_string(), sound_key(key)] {
            if let Ok(path) = self.db.query_row(
                "SELECT path FROM media WHERE chat_id = ?1 AND message_id = ?2",
                params![FAVORITES, &message_id],
                |r| r.get::<_, String>(0),
            ) && !path.is_empty()
                && path != crate::media::GONE
            {
                // Sending from the panel can make a chat row reuse the collection's saved file.
                // Unstarring removes only the collection's ownership, never a chat's last copy.
                let shared = self.db.query_row(
                    "SELECT EXISTS(SELECT 1 FROM media WHERE path = ?1 AND (chat_id <> ?2 OR message_id <> ?3))",
                    params![path, FAVORITES, message_id],
                    |r| r.get::<_, bool>(0),
                ).unwrap_or(false);
                if !shared {
                    let _ = std::fs::remove_file(path);
                }
            }
            self.write_recorded(
                "DELETE FROM media WHERE chat_id = ?1 AND message_id = ?2",
                params![FAVORITES, &message_id],
            );
        }
    }

    /// The chat copy of a sticker by its plaintext hash — a live favourite mutation's filehash
    /// is that hash in base64, and the copy's message carried it as file_sha256. Returns the
    /// media details to file the favourite under, preferring a copy whose file is already here.
    /// The favourite's own row is excluded.
    pub fn sticker_copy_by_file_sha256(&self, file_sha256: &[u8]) -> Option<Media> {
        let rows: Vec<(Media, String)> = self
            .db
            .prepare(&format!(
                "SELECT {MEDIA_COLUMNS} FROM media
                 WHERE media_type = 'sticker' AND file_sha256 = ?1 AND chat_id != ?2 AND direct_path != ''"
            ))
            .and_then(|mut stmt| {
                stmt.query_map(params![file_sha256, FAVORITES], media_from_row)?.collect()
            })
            .unwrap_or_default();
        let mut fallback: Option<Media> = None;
        for (media, path) in rows {
            if !path.is_empty() && path != crate::media::GONE && std::path::Path::new(&path).exists() {
                return Some(media);   // a copy whose file is already here
            }
            if fallback.is_none() {
                fallback = Some(media);
            }
        }
        fallback
    }

    /// The sound track belonging to a chat copy of this sticker file, if one is stored.
    pub fn sticker_audio_copy_by_file_sha256(&self, file_sha256: &[u8]) -> Option<Media> {
        let rows: Vec<(Media, String)> = self
            .db
            .prepare(&format!(
                "SELECT {MEDIA_COLUMNS} FROM media
                 WHERE media_type = 'sticker_audio' AND direct_path != '' AND chat_id != ?2
                   AND EXISTS(SELECT 1 FROM media sticker
                              WHERE sticker.chat_id = media.chat_id
                                AND sticker.message_id || '#sound' = media.message_id
                                AND sticker.file_sha256 = ?1)"
            ))
            .and_then(|mut stmt| {
                stmt.query_map(params![file_sha256, FAVORITES], media_from_row)?
                    .collect()
            })
            .unwrap_or_default();
        let mut fallback = None;
        for (media, path) in rows {
            if !path.is_empty()
                && path != crate::media::GONE
                && std::path::Path::new(&path).exists()
            {
                return Some(media);
            }
            if fallback.is_none() {
                fallback = Some(media);
            }
        }
        fallback
    }

    /// Favourite stickers, newest first.
    pub fn favorites(&self) -> Vec<crate::protocol::StickerDto> {
        self.db
            .prepare(
                "SELECT f.key, f.ts, x.width, x.height, x.path, x.animated, x.is_lottie, x.emojis,
                        EXISTS(SELECT 1 FROM media a WHERE a.chat_id = x.chat_id AND a.message_id = f.key || '#sound')
                 FROM favorite_stickers f
                 JOIN media x ON x.chat_id = ?1 AND x.message_id = f.key
                 ORDER BY f.ts DESC, f.rowid DESC",
            )
            .and_then(|mut stmt| {
                stmt.query_map([FAVORITES], |r| {
                    let path: String = r.get(4)?;
                    let present = !path.is_empty() && std::path::Path::new(&path).exists();
                    let emojis: String = r.get(7)?;
                    Ok(crate::protocol::StickerDto {
                        chat_id: FAVORITES.into(),
                        message_id: r.get(0)?,
                        width: r.get(2)?,
                        height: r.get(3)?,
                        path: present.then_some(path.clone()),
                        id: r.get(0)?,
                        ts: r.get::<_, i64>(1)? * 1000,
                        weight: None,
                        animated: r.get::<_, i64>(5)? != 0 || (present && crate::extract::animated_file(&path)),
                        lottie: r.get::<_, i64>(6)? != 0,
                        has_audio: r.get::<_, i64>(8)? != 0,
                        emojis: serde_json::from_str(&emojis).unwrap_or_default(),
                    })
                })?
                .collect()
            })
            .unwrap_or_default()
    }

    /// The plaintext hash, for attachments that arrived without one (favourite stickers).
    pub fn set_file_sha256(&self, chat_id: &str, message_id: &str, hash: &[u8]) {
        self.write_recorded(
            "UPDATE media SET file_sha256 = ?3 WHERE chat_id = ?1 AND message_id = ?2",
            params![chat_id, message_id, hash],
        );
    }

    /// Whether the sticker arrived animated: the details kept with the message say so.
    pub fn animated(&self, chat_id: &str, message_id: &str) -> bool {
        self.db
            .query_row("SELECT data FROM extras WHERE chat_id = ?1 AND message_id = ?2", [chat_id, message_id], |r| {
                r.get::<_, String>(0)
            })
            .ok()
            .is_some_and(|data| data.contains("\"animated\":true"))
    }

    /// Web's dedicated recent-sticker collection, initialized once from outgoing messages.
    pub fn recent_stickers(&self, limit: usize) -> Vec<crate::protocol::StickerDto> {
        if !self.initialize_recents() {
            return Vec::new();
        }
        self.db
            .prepare(
                "SELECT r.key, r.chat_id, r.message_id, r.ts, r.weight, x.width, x.height, x.path,
                        x.animated, x.is_lottie, x.emojis,
                        EXISTS(SELECT 1 FROM media a WHERE a.chat_id = x.chat_id AND a.message_id = r.message_id || '#sound')
                 FROM recent_stickers r
                 JOIN media x ON x.chat_id = r.chat_id AND x.message_id = r.message_id
                 ORDER BY r.weight DESC, r.ts DESC, r.rowid ASC LIMIT ?1",
            )
            .and_then(|mut stmt| {
                stmt.query_map([limit.clamp(1, 32) as i64], |r| {
                    let path: String = r.get(7)?;
                    let present = !path.is_empty() && std::path::Path::new(&path).exists();
                    let emojis: String = r.get(10)?;
                    Ok(crate::protocol::StickerDto {
                        chat_id: r.get(1)?,
                        message_id: r.get(2)?,
                        width: r.get(5)?,
                        height: r.get(6)?,
                        path: present.then_some(path.clone()),
                        id: r.get(0)?,
                        ts: r.get(3)?,
                        weight: Some(r.get(4)?),
                        animated: r.get::<_, i64>(8)? != 0 || (present && crate::extract::animated_file(&path)),
                        lottie: r.get::<_, i64>(9)? != 0,
                        has_audio: r.get::<_, i64>(11)? != 0,
                        emojis: serde_json::from_str(&emojis).unwrap_or_default(),
                    })
                })?
                .collect()
            })
            .unwrap_or_default()
    }

    /// Record one successful outgoing sticker with Web's weight and timestamp rules.
    pub fn record_recent_sticker(&self, chat_id: &str, message_id: &str, ts_ms: i64) -> bool {
        self.initialize_recents_except(Some((chat_id, message_id)))
            && self.record_recent_sticker_inner(chat_id, message_id, ts_ms, RecentRecordMode::Send)
    }

    /// History is a replay, not a new send arriving in real time. The first replay is ordered by
    /// the messages' own timestamps; later discoveries catch up without decaying in arrival order.
    pub fn record_history_sticker(&self, chat_id: &str, message_id: &str, ts_ms: i64) -> bool {
        if !self.flag(RECENTS_INITIALIZED) {
            return self.initialize_recents_except(None)
                && self.media(chat_id, message_id).is_some_and(|(media, _)| media.media_type == "sticker");
        }
        self.record_recent_sticker_inner(chat_id, message_id, ts_ms, RecentRecordMode::CatchUp)
    }

    fn initialize_recents(&self) -> bool {
        self.initialize_recents_except(None)
    }

    fn initialize_recents_except(&self, exclude: Option<(&str, &str)>) -> bool {
        // Schema v3 replaced the unreleased table; this flag must backfill the new one once.
        if self.flag(RECENTS_INITIALIZED) {
            return true;
        }
        let rows: Vec<(String, String, i64)> = self
            .db
            .prepare(
                "SELECT m.chat_id, m.id, m.ts FROM messages m
                 JOIN media x ON x.chat_id = m.chat_id AND x.message_id = m.id
                 WHERE m.kind = 'sticker' AND m.from_me = 1 AND x.media_type = 'sticker'
                 ORDER BY m.ts ASC, m.rowid ASC",
            )
            .and_then(|mut stmt| {
                stmt.query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?
                    .collect()
            })
            .unwrap_or_default();
        let initialize = |s: &Store| -> Result<(), String> {
            for (chat_id, message_id, ts) in &rows {
                if exclude == Some((chat_id.as_str(), message_id.as_str())) {
                    continue;
                }
                if !s.record_recent_sticker_inner(chat_id, message_id, ts.saturating_mul(1000), RecentRecordMode::Send) {
                    return Err(format!(
                        "could not initialize recent sticker {chat_id}/{message_id}"
                    ));
                }
            }
            s.set_flag(RECENTS_INITIALIZED)
        };
        if self.db.is_autocommit() {
            self.batch(initialize).is_ok()
        } else {
            // The caller already owns the history transaction; its rollback covers this too.
            initialize(self).is_ok() && self.batch_error.borrow().is_none()
        }
    }

    fn record_recent_sticker_inner(&self, chat_id: &str, message_id: &str, ts_ms: i64, mode: RecentRecordMode) -> bool {
        let Some((media, _)) = self.media(chat_id, message_id) else {
            return false;
        };
        if media.media_type != "sticker" {
            return false;
        }
        let key = recent_key(chat_id, message_id, &media.file_sha256);
        let ts_ms = if media.sticker_sent_ts > 0 {
            media.sticker_sent_ts
        } else {
            ts_ms
        };
        let write = |s: &Store| -> Result<(), String> {
            if mode == RecentRecordMode::Send {
                // Every other entry loses a little weight; the reused entry is handled below.
                s.write_recorded(
                    "UPDATE recent_stickers SET weight = ROUND(weight * 0.9, 2) WHERE key <> ?1",
                    [&key],
                );
            }
            let existing =
                s.db.query_row(
                    "SELECT ts, weight FROM recent_stickers WHERE key = ?1",
                    [&key],
                    |r| Ok((r.get::<_, i64>(0)?, r.get::<_, f64>(1)?)),
                )
                .optional()
                .ok()
                .flatten();
            if let Some((old_ts, old_weight)) = existing {
                if mode == RecentRecordMode::CatchUp && ts_ms <= old_ts {
                    // An older row discovered late is not a newer reuse of this file.
                    return Ok(());
                }
                // Web keeps the original msgId and moves only the timestamp. Its transient
                // isNewSticker marker keeps a new row at 1 during insertion; every later reuse
                // of an existing row gains one, rounded to two decimals like the other weights.
                let weight = ((old_weight + 1.0) * 100.0).round() / 100.0;
                s.write_recorded(
                    "UPDATE recent_stickers SET ts = ?2, weight = ?3 WHERE key = ?1",
                    params![key, old_ts.max(ts_ms), weight],
                );
            } else {
                s.write_recorded(
                    "INSERT INTO recent_stickers(key, chat_id, message_id, ts, weight)
                     VALUES(?1, ?2, ?3, ?4, 1)",
                    params![key, chat_id, message_id, ts_ms],
                );
            }
            s.write_recorded(
                "DELETE FROM recent_stickers WHERE key NOT IN
                 (SELECT key FROM recent_stickers ORDER BY weight DESC, ts DESC, rowid ASC LIMIT 32)",
                [],
            );
            Ok(())
        };
        if self.db.is_autocommit() {
            self.batch(write).is_ok()
        } else {
            // History already owns the transaction; never issue a nested BEGIN.
            write(self).is_ok() && self.batch_error.borrow().is_none()
        }
    }

    /// Apply Web's remove-recent mutation. A newer entry survives a timestamped removal;
    /// no timestamp removes the current entry unconditionally. A future send can re-add it.
    pub fn remove_recent_sticker(&self, key: &str, last_sticker_sent_ts: Option<i64>) -> bool {
        let key = normalize_recent_key(key);
        if key.is_empty() {
            return false;
        }
        let removed = match last_sticker_sent_ts {
            Some(ts) => self.write_recorded(
                "DELETE FROM recent_stickers WHERE key = ?1 AND ts <= ?2",
                params![key, ts],
            ),
            None => self.write_recorded("DELETE FROM recent_stickers WHERE key = ?1", [&key]),
        };
        removed > 0
    }

    /// The entry timestamp Web puts in an outgoing remove-recent mutation.
    pub fn recent_sticker_timestamp(&self, key: &str) -> Option<i64> {
        if !self.initialize_recents() {
            return None;
        }
        let key = normalize_recent_key(key);
        self.db
            .query_row(
                "SELECT ts FROM recent_stickers WHERE key = ?1",
                [&key],
                |r| r.get(0),
            )
            .optional()
            .ok()
            .flatten()
    }

    /// The same sticker as it came in a chat (the newest copy), for a favourite whose own app
    /// state link has expired: that message is one the phone can upload again.
    /// A copy already on disk first, then any other.
    pub fn sticker_copy(&self, file_enc_sha256: &[u8]) -> Option<(String, String, String)> {
        let rows: Vec<(String, String, String)> = self
            .db
            .prepare(
                "SELECT m.chat_id, m.id, x.path
                 FROM messages m JOIN media x ON x.chat_id = m.chat_id AND x.message_id = m.id
                 WHERE m.kind = 'sticker' AND x.file_enc_sha256 = ?1 AND x.direct_path != ''
                 ORDER BY m.ts DESC LIMIT 20",
            )
            .and_then(|mut stmt| stmt.query_map([file_enc_sha256], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?.collect())
            .unwrap_or_default();
        rows.iter()
            .find(|(_, _, path)| !path.is_empty() && path != crate::media::GONE && std::path::Path::new(path).exists())
            .cloned()
            .or_else(|| rows.into_iter().find(|(_, _, path)| path != crate::media::GONE))
    }

    /// The chat copy of a sticker by its plaintext hash — a favourite key decodes to it, so a
    /// star whose mutation carried no CDN fields can still be served from a message's file.
    pub fn sticker_copy_by_plain_hash(&self, file_sha256: &[u8]) -> Option<(String, String, String)> {
        let rows: Vec<(String, String, String)> = self
            .db
            .prepare(
                "SELECT m.chat_id, m.id, x.path
                 FROM messages m JOIN media x ON x.chat_id = m.chat_id AND x.message_id = m.id
                 WHERE m.kind = 'sticker' AND x.file_sha256 = ?1 AND x.direct_path != ''
                 ORDER BY m.ts DESC LIMIT 20",
            )
            .and_then(|mut stmt| stmt.query_map([file_sha256], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?.collect())
            .unwrap_or_default();
        rows.iter()
            .find(|(_, _, path)| !path.is_empty() && path != crate::media::GONE && std::path::Path::new(path).exists())
            .cloned()
            .or_else(|| rows.into_iter().find(|(_, _, path)| path != crate::media::GONE))
    }

    // ───────────── Polls ─────────────

    pub fn set_poll(&self, chat_id: &str, message_id: &str, secret: &[u8], creator: &str) {
        self.write_recorded(
            "INSERT OR IGNORE INTO polls(chat_id, message_id, secret, creator) VALUES(?1, ?2, ?3, ?4)",
            params![chat_id, message_id, secret, creator],
        );
    }

    /// (secret, creator, option names) of a poll.
    pub fn poll(&self, chat_id: &str, message_id: &str) -> Option<(Vec<u8>, String, Vec<String>)> {
        let (secret, creator): (Vec<u8>, String) = self
            .db
            .query_row(
                "SELECT secret, creator FROM polls WHERE chat_id = ?1 AND message_id = ?2",
                [chat_id, message_id],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()
            .ok()
            .flatten()?;
        Some((secret, creator, self.poll_options(chat_id, message_id)))
    }

    pub fn poll_options(&self, chat_id: &str, message_id: &str) -> Vec<String> {
        self.db
            .query_row("SELECT data FROM extras WHERE chat_id = ?1 AND message_id = ?2", [chat_id, message_id], |r| r.get::<_, String>(0))
            .ok()
            .and_then(|d| serde_json::from_str::<serde_json::Value>(&d).ok())
            .and_then(|v| v.get("options").and_then(|o| o.as_array()).map(|a| a.iter().filter_map(|x| x.as_str().map(str::to_string)).collect()))
            .unwrap_or_default()
    }

    /// A voter's choice; ignored when an equal-or-newer one is stored. True when it changed.
    pub fn set_vote(&self, chat_id: &str, message_id: &str, voter: &str, options: &[String], ts: i64) -> bool {
        self.write_recorded(
            "INSERT INTO poll_votes(chat_id, message_id, voter, options, ts) VALUES(?1, ?2, ?3, ?4, ?5)
             ON CONFLICT(chat_id, message_id, voter) DO UPDATE SET options = excluded.options, ts = excluded.ts
             WHERE excluded.ts >= poll_votes.ts AND excluded.options != poll_votes.options",
            params![chat_id, message_id, voter, serde_json::to_string(options).unwrap_or_default(), ts],
        ) > 0
    }

    /// Per option: how many voted for it and who (counts only when the poll hides its voters);
    /// plus your own choice.
    fn poll_results(&self, chat_id: &str, message_id: &str) -> (serde_json::Value, serde_json::Value) {
        let rows: Vec<(String, String)> = self
            .db
            .prepare("SELECT voter, options FROM poll_votes WHERE chat_id = ?1 AND message_id = ?2 ORDER BY ts")
            .and_then(|mut stmt| stmt.query_map([chat_id, message_id], |r| Ok((r.get(0)?, r.get(1)?)))?.collect())
            .unwrap_or_default();
        let mut votes: Vec<(String, Vec<String>)> = self.poll_options(chat_id, message_id).into_iter().map(|o| (o, Vec::new())).collect();
        let mut mine = Vec::new();
        for (voter, options) in rows {
            let chosen: Vec<String> = serde_json::from_str(&options).unwrap_or_default();
            let name = if voter == "me" || self.is_me(&voter) { crate::extract::SELF.to_string() } else { self.person_label(&voter, "") };
            if voter == "me" || self.is_me(&voter) {
                mine = chosen.clone();
            }
            for option in chosen {
                if let Some((_, who)) = votes.iter_mut().find(|(o, _)| *o == option) {
                    who.push(name.clone());
                }
            }
        }
        // A poll that hides its voters keeps the names out of what the app is sent: counts only.
        let hidden = self.poll_flag(chat_id, message_id, "hideVoters");
        let votes = votes.into_iter().map(|(name, voters)| if hidden {
            serde_json::json!({ "name": name, "count": voters.len(), "voters": [] })
        } else {
            serde_json::json!({ "name": name, "voters": voters })
        }).collect();
        (serde_json::Value::Array(votes), serde_json::json!(mine))
    }

    /// A boolean flag in a message's stored extra (a poll's hideVoters, say).
    fn poll_flag(&self, chat_id: &str, message_id: &str, flag: &str) -> bool {
        self.db
            .query_row("SELECT data FROM extras WHERE chat_id = ?1 AND message_id = ?2", [chat_id, message_id], |r| r.get::<_, String>(0))
            .ok()
            .and_then(|d| serde_json::from_str::<serde_json::Value>(&d).ok())
            .and_then(|v| v.get(flag).and_then(|f| f.as_bool()))
            .unwrap_or(false)
    }

    // ───────────── Media ─────────────

    /// True when the attachment details are new (not already stored).
    pub fn insert_media(&self, chat_id: &str, message_id: &str, m: &Media) -> bool {
        let emojis = serde_json::to_string(&m.emojis).unwrap_or_default();
        self.write_recorded(
            "INSERT OR IGNORE INTO media(chat_id, message_id, media_type, direct_path, media_key, file_sha256,
                                         file_enc_sha256, file_length, mimetype, width, height, seconds, waveform,
                                         url, media_key_timestamp, sticker_sent_ts, animated, is_lottie, emojis,
                                         accessibility_label, is_avatar, is_ai_sticker, premium, reuploaded)
             VALUES(?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20, ?21, ?22, ?23, ?24)",
            params![
                chat_id, message_id, m.media_type, m.direct_path, m.media_key, m.file_sha256,
                m.file_enc_sha256, m.file_length as i64, m.mimetype, m.width, m.height, m.seconds,
                (!m.waveform.is_empty()).then_some(&m.waveform), m.url, m.media_key_timestamp, m.sticker_sent_ts,
                m.animated, m.is_lottie, emojis, m.accessibility_label, m.is_avatar, m.is_ai_sticker, m.premium, m.reuploaded
            ],
        ) > 0
    }

    /// The phone re-uploaded an expired attachment: its new CDN path and ciphertext may differ.
    pub fn set_direct_path(&self, chat_id: &str, message_id: &str, direct_path: &str) {
        self.write_recorded(
            "UPDATE media SET direct_path = ?3, reuploaded = 1 WHERE chat_id = ?1 AND message_id = ?2",
            params![chat_id, message_id, direct_path],
        );
    }

    /// The stored CDN reference and local path for an attachment.
    pub fn media(&self, chat_id: &str, message_id: &str) -> Option<(Media, String)> {
        self.db
            .query_row(
                &format!(
                    "SELECT {MEDIA_COLUMNS} FROM media WHERE chat_id = ?1 AND message_id = ?2"
                ),
                [chat_id, message_id],
                media_from_row,
            )
            .optional()
            .ok()
            .flatten()
    }

    pub fn set_media_path(&self, chat_id: &str, message_id: &str, path: &str) {
        self.write_recorded(
            "UPDATE media SET path = ?3 WHERE chat_id = ?1 AND message_id = ?2",
            params![chat_id, message_id, path],
        );
    }

    /// The room the saved attachments take, by kind and by chat, largest first (Settings › Storage).
    /// The files are measured on disk, so a row whose file is gone counts for nothing.
    pub fn storage(&self) -> (Vec<(String, u64, u32)>, Vec<(String, u64, u32)>) {
        let Ok(mut stmt) =
            self.db
                .prepare("SELECT chat_id, media_type, path FROM media WHERE path != '' AND path != ?1")
        else {
            return (Vec::new(), Vec::new());
        };
        let Ok(rows) = stmt.query_map([crate::media::GONE], |r| {
            Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?, r.get::<_, String>(2)?))
        }) else {
            return (Vec::new(), Vec::new());
        };
        let mut kinds: HashMap<String, (u64, u32)> = HashMap::new();
        let mut chats: HashMap<String, (u64, u32)> = HashMap::new();
        for (chat_id, kind, path) in rows.flatten() {
            let Ok(meta) = std::fs::metadata(&path) else { continue };
            let bytes = meta.len();
            let k = kinds.entry(kind).or_default();
            k.0 += bytes;
            k.1 += 1;
            let c = chats.entry(chat_id).or_default();
            c.0 += bytes;
            c.1 += 1;
        }
        fn largest(totals: HashMap<String, (u64, u32)>) -> Vec<(String, u64, u32)> {
            let mut out: Vec<(String, u64, u32)> = totals.into_iter().map(|(k, (bytes, count))| (k, bytes, count)).collect();
            out.sort_by(|a, b| b.1.cmp(&a.1));
            out
        }
        (largest(kinds), largest(chats))
    }

    /// Deletes the saved copies of a chat's attachments (all of them, or one message's), so they can
    /// be downloaded again: the files go, their rows keep their download details without a path.
    /// Answers the messages that lost theirs and the room that came back.
    pub fn clear_media(&self, chat_id: &str, message_id: Option<&str>) -> (Vec<String>, u64) {
        let Ok(mut stmt) =
            self.db
                .prepare("SELECT message_id, path FROM media WHERE chat_id = ?1 AND path != '' AND path != ?2")
        else {
            return (Vec::new(), 0);
        };
        let rows: Vec<(String, String)> = stmt
            .query_map(params![chat_id, crate::media::GONE], |r| Ok((r.get(0)?, r.get(1)?)))
            .map(|rows| rows.flatten().collect())
            .unwrap_or_default();
        let mut cleared = Vec::new();
        let mut freed = 0u64;
        for (id, path) in rows {
            if message_id.is_some_and(|only| only != id) {
                continue;
            }
            if let Ok(meta) = std::fs::metadata(&path) {
                freed += meta.len();
            }
            let _ = std::fs::remove_file(&path);
            if let Some(folder) = std::path::Path::new(&path).parent() {
                let _ = std::fs::remove_dir(folder);   // only when that chat's folder is empty now
            }
            self.write_recorded(
                "UPDATE media SET path = '' WHERE chat_id = ?1 AND message_id = ?2",
                params![chat_id, id],
            );
            cleared.push(id);
        }
        (cleared, freed)
    }

    /// The quote shown on top of a reply. Prefers our own copy of the quoted
    /// message (full text, sender) over what the quote carried.
    /// The bubble a message replies to, when it has one.
    fn reply_dto(&self, chat_id: &str, message_id: &str) -> Option<ReplyDto> {
        let mut quoted = self.quotes(chat_id, std::slice::from_ref(&message_id.to_string()));
        let quote = quoted.remove(message_id)?;
        let sender = quote.stored.as_ref().map(|stored| stored.1.clone()).unwrap_or_else(|| quote.sender.clone());
        let people = self.people(&[sender]);
        Some(self.reply_from(chat_id, quote, &people))
    }

    /// What a page's messages reply to, read with the message each one quotes.
    fn quotes(&self, chat_id: &str, message_ids: &[String]) -> HashMap<String, Quoted> {
        let mut out = HashMap::new();
        for chunk in message_ids.chunks(ADDRESSES_PER_QUERY) {
            let list = placeholders(chunk.len());
            let sql = format!(
                "SELECT q.message_id, q.quoted_id, q.sender, q.kind, q.text, q.file_name,
                        m.from_me, m.sender, m.push_name, m.kind, m.text, m.file_name,
                        e.thumb
                 FROM quotes q
                 LEFT JOIN messages m ON m.chat_id = q.chat_id AND m.id = q.quoted_id
                 LEFT JOIN extras e ON e.chat_id = q.chat_id AND e.message_id = q.quoted_id
                 WHERE q.chat_id = ?1 AND q.message_id IN ({list})"
            );
            let Ok(mut stmt) = self.db.prepare_cached(&sql) else { continue };
            let args = std::iter::once(chat_id).chain(chunk.iter().map(String::as_str));
            let found = stmt
                .query_map(params_from_iter(args), |r| {
                    // NULL when the quoted message isn't here any more: only what the quote said.
                    let stored = match r.get::<_, Option<bool>>(6)? {
                        Some(from_me) => Some((
                            from_me,
                            r.get::<_, Option<String>>(7)?.unwrap_or_default(),
                            r.get::<_, Option<String>>(8)?.unwrap_or_default(),
                            r.get::<_, Option<String>>(9)?.unwrap_or_default(),
                            r.get::<_, Option<String>>(10)?.unwrap_or_default(),
                            r.get::<_, Option<String>>(11)?.unwrap_or_default(),
                        )),
                        None => None,
                    };
                    Ok((
                        r.get::<_, String>(0)?,
                        Quoted {
                            quoted_id: r.get(1)?,
                            stored,
                            sender: r.get(2)?,
                            kind: r.get(3)?,
                            text: r.get(4)?,
                            file_name: r.get(5)?,
                            thumb: r.get(12)?,
                        },
                    ))
                })
                .map(|rows| rows.flatten().collect::<Vec<_>>())
                .unwrap_or_default();
            out.extend(found);
        }
        out
    }

    /// A reply as its bubble shows it: whose it was, its line, and a picture's preview.
    fn reply_from(&self, chat_id: &str, quoted: Quoted, people: &People) -> ReplyDto {
        let (from_me, sender, push, kind, text, file_name) = match quoted.stored.clone() {
            Some(stored) => stored,
            None => {
                let bare = bare_jid(&quoted.sender);
                let canonical = people.canonical.get(&bare).cloned().unwrap_or_else(|| bare.clone());
                (self.me.contains(&bare), canonical, String::new(), quoted.kind.clone(), quoted.text.clone(), quoted.file_name.clone())
            }
        };
        let sender_name = if from_me {
            "You".to_string()
        } else if sender.is_empty() {
            people.named(chat_id, "").0
        } else {
            people.label(&sender, &push)
        };
        let thumb = matches!(kind.as_str(), "image" | "video" | "gif" | "sticker" | "document" | "location")
            .then(|| quoted.thumb.filter(|thumb| !thumb.is_empty()).map(|thumb| base64(&thumb)))
            .flatten();
        ReplyDto { id: quoted.quoted_id, from_me, sender_name, preview: preview(&kind, &text, &file_name), thumb }
    }

    /// Every reaction on a page's messages, by message: oldest first, yours apart.
    fn reactions_for(&self, chat_id: &str, message_ids: &[String]) -> HashMap<String, (Vec<String>, Option<String>)> {
        let mut rows: HashMap<String, Vec<(String, String)>> = HashMap::new();
        for chunk in message_ids.chunks(ADDRESSES_PER_QUERY) {
            let list = placeholders(chunk.len());
            let sql = format!(
                "SELECT message_id, reactor, emoji FROM reactions
                 WHERE chat_id = ?1 AND message_id IN ({list}) ORDER BY ts, rowid"
            );
            let Ok(mut stmt) = self.db.prepare_cached(&sql) else { continue };
            let args = std::iter::once(chat_id).chain(chunk.iter().map(String::as_str));
            let found = stmt
                .query_map(params_from_iter(args), |r| {
                    Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?, r.get::<_, String>(2)?))
                })
                .map(|rows| rows.flatten().collect::<Vec<_>>())
                .unwrap_or_default();
            for (message_id, reactor, emoji) in found {
                rows.entry(message_id).or_default().push((reactor, emoji));
            }
        }
        rows.into_iter()
            .map(|(message_id, rows)| {
                let mine = rows.iter().find(|(who, _)| who == "me").map(|(_, emoji)| emoji.clone());
                (message_id, (rows.into_iter().map(|(_, emoji)| emoji).collect(), mine))
            })
            .collect()
    }

    /// A page's bubbles: everything each one shows, read in a handful of statements for the page
    /// rather than a handful for every message.
    fn page(&self, chat_id: &str, rows: Vec<Loaded>) -> Vec<MessageDto> {
        let ids: Vec<String> = rows.iter().map(|row| row.m.id.clone()).collect();
        let quoted = self.quotes(chat_id, &ids);
        // Everyone the page names: who spoke, and who is quoted under a reply.
        let mut addresses: Vec<String> = Vec::with_capacity(rows.len());
        for row in &rows {
            if !row.m.sender.is_empty() {
                addresses.push(row.m.sender.clone());
            }
        }
        for quote in quoted.values() {
            let sender = quote.stored.as_ref().map(|stored| stored.1.clone()).unwrap_or_else(|| quote.sender.clone());
            if !sender.is_empty() {
                addresses.push(sender);
            }
        }
        let people = self.people(&addresses);
        let replies: HashMap<String, ReplyDto> =
            quoted.into_iter().map(|(id, quote)| (id, self.reply_from(chat_id, quote, &people))).collect();
        let reactions = self.reactions_for(chat_id, &ids);
        rows.into_iter()
            .map(|row| self.to_dto_loaded(chat_id, row, &people, &replies, &reactions))
            .collect()
    }

    pub fn media_dto(&self, chat_id: &str, message_id: &str) -> Option<MediaDto> {
        self.db
            .query_row(
                "SELECT mimetype, width, height, seconds, waveform, path FROM media WHERE chat_id = ?1 AND message_id = ?2",
                [chat_id, message_id],
                |r| {
                    let path: String = r.get(5)?;
                    Ok(MediaDto {
                        mime: r.get(0)?,
                        width: r.get(1)?,
                        height: r.get(2)?,
                        seconds: r.get(3)?,
                        waveform: r.get::<_, Option<Vec<u8>>>(4)?.unwrap_or_default(),
                        // A cleared cache folder shouldn't point at missing files.
                        path: (!path.is_empty() && std::path::Path::new(&path).exists()).then_some(path),
                    })
                },
            )
            .optional()
            .ok()
            .flatten()
    }

    /// One person's receipt: kept when it moves forward (delivered, then read).
    pub fn set_receipt(&self, chat_id: &str, message_id: &str, user: &str, status: u8, ts: i64) {
        self.write_recorded(
            "INSERT INTO receipts(chat_id, message_id, user, status, ts, delivered_ts)
             VALUES(?1, ?2, ?3, ?4, ?5, CASE WHEN ?4 = 2 THEN ?5 ELSE 0 END)
             ON CONFLICT(chat_id, message_id, user) DO UPDATE SET
                status = MAX(receipts.status, excluded.status),
                ts = CASE WHEN excluded.status > receipts.status THEN excluded.ts ELSE receipts.ts END,
                delivered_ts = CASE WHEN excluded.status = 2 AND receipts.delivered_ts = 0 THEN excluded.ts ELSE receipts.delivered_ts END",
            params![chat_id, message_id, user, status, ts],
        );
    }

    /// Everyone who got or read a message: (person, name, status, when).
    pub fn receipts(&self, chat_id: &str, message_id: &str) -> Vec<crate::protocol::ReceiptDto> {
        let rows: Vec<(String, u8, i64, i64)> = self
            .db
            .prepare("SELECT user, status, ts, delivered_ts FROM receipts WHERE chat_id = ?1 AND message_id = ?2 ORDER BY ts DESC")
            .and_then(|mut stmt| stmt.query_map([chat_id, message_id], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)))?.collect())
            .unwrap_or_default();
        rows.into_iter()
            .map(|(user, status, ts, delivered_ts): (String, u8, i64, i64)| crate::protocol::ReceiptDto {
                delivered_ts,
                name: self.person_label(&user, ""),
                chat_id: self.canonical(&user),
                user,
                status,
                ts,
            })
            .collect()
    }

    /// "@442079460123" (how WhatsApp writes a mention) becomes "@Name", the name set between
    /// Unicode isolates (U+2068 U+2069) so the app can colour it. Unknown numbers stay.
    pub fn render_mentions(&self, text: &str) -> String {
        if !text.contains('@') {
            return text.to_string();
        }
        let chars: Vec<char> = text.chars().collect();
        let mut out = String::with_capacity(text.len());
        let mut i = 0;
        while i < chars.len() {
            let starts_word = i == 0 || !chars[i - 1].is_alphanumeric();
            if chars[i] == '@' && starts_word {
                let digits: String = chars[i + 1..].iter().take_while(|c| c.is_ascii_digit()).collect();
                if (5..=20).contains(&digits.len()) {
                    let name = [format!("{digits}@s.whatsapp.net"), format!("{digits}@lid")]
                        .iter()
                        .find_map(|jid| {
                            if self.is_me(jid) {
                                return Some("You".to_string());
                            }
                            let name = self.person_name(jid, "");
                            (name != pretty_jid(jid) && !name.chars().filter(char::is_ascii_digit).eq(digits.chars())).then_some(name)
                        });
                    if let Some(name) = name {
                        let jid = if self.is_me(&format!("{digits}@s.whatsapp.net")) || self.person_name(&format!("{digits}@s.whatsapp.net"), "") != pretty_jid(&format!("{digits}@s.whatsapp.net")) {
                            format!("{digits}@s.whatsapp.net")
                        } else {
                            format!("{digits}@lid")
                        };
                        let phone = self.phone_number(&jid).map(|p| p.split('@').next().unwrap_or("").to_string()).unwrap_or_default();
                        out.push('@');
                        out.push('\u{2068}');
                        out.push_str(&name);
                        out.push('\u{2063}');
                        out.push_str(&self.canonical(&jid));
                        out.push('\u{2063}');
                        out.push_str(&phone);
                        out.push('\u{2069}');
                        i += 1 + digits.chars().count();
                        continue;
                    }
                }
                // "@all": everyone in the group was mentioned.
                let word: String = chars[i + 1..].iter().take_while(|c| c.is_alphanumeric()).collect();
                if word.eq_ignore_ascii_case("all") {
                    out.push_str("@\u{2068}all\u{2069}");
                    i += 4;
                    continue;
                }
            }
            out.push(chars[i]);
            i += 1;
        }
        out
    }

    /// What a page or a chat list needs about a set of addresses, read in one go.
    fn people(&self, jids: &[String]) -> People {
        People::load(&self.db, jids)
    }

    /// The same for one address: a single message, a mention, a quote.
    fn one(&self, jid: &str) -> People {
        People::load(&self.db, &[jid.to_string()])
    }

    /// The name to show for someone in a title: your address book, then the name they gave
    /// themselves (WhatsApp shows that one over a number it knows), then their number.
    pub fn person_name(&self, jid: &str, fallback_push: &str) -> String {
        self.one(jid).named(jid, fallback_push).0
    }

    /// The name to show beside what they said: the same, but a name they chose is marked
    /// "~name", as WhatsApp marks someone who isn't in your address book.
    pub fn person_label(&self, jid: &str, fallback_push: &str) -> String {
        self.one(jid).label(jid, fallback_push)
    }

    /// Your address-book name for them, empty when you haven't saved them.
    fn full_name_of(&self, jid: &str) -> String {
        self.one(jid).presentation(jid, "").full_name
    }

    /// The phone number behind a JID: its own user part, or for a LID the phone-number JID it maps to.
    fn phone_number(&self, jid: &str) -> Option<String> {
        self.one(jid).phone(jid)
    }
}

fn pin_timestamp_ms(sender_timestamp_ms: i64, server_timestamp_ms: i64) -> i64 {
    if sender_timestamp_ms > 0 { sender_timestamp_ms } else { server_timestamp_ms }
}

fn pin_order_ms(event: &PinEvent) -> i64 {
    pin_timestamp_ms(event.sender_timestamp_ms, event.server_timestamp_ms)
}

fn pin_expires_at(event: &PinEvent, now: i64) -> i64 {
    pin_expiry(
        event.pinned,
        event.duration,
        event.sender_timestamp_ms,
        event.server_timestamp_ms,
        now,
    )
}

fn pin_expiry(
    pinned: bool,
    duration: Option<u32>,
    sender_timestamp_ms: i64,
    server_timestamp_ms: i64,
    now: i64,
) -> i64 {
    if !pinned {
        return 0;
    }
    let duration = duration.unwrap_or(604_800);
    if duration == 0 {
        return 0;
    }
    let base_ms = if server_timestamp_ms > 0 {
        server_timestamp_ms
    } else if sender_timestamp_ms > 0 {
        sender_timestamp_ms
    } else {
        now.saturating_mul(1000)
    };
    (base_ms / 1000).saturating_add(i64::from(duration))
}

fn recent_key(chat_id: &str, message_id: &str, file_sha256: &[u8]) -> String {
    use base64::Engine as _;
    if file_sha256.is_empty() {
        format!("message:{chat_id}/{message_id}")
    } else {
        base64::engine::general_purpose::STANDARD.encode(file_sha256)
    }
}

fn decode_sticker_key(key: &str) -> Option<Vec<u8>> {
    use base64::Engine as _;
    use base64::engine::general_purpose::{STANDARD, URL_SAFE, URL_SAFE_NO_PAD};
    STANDARD
        .decode(key)
        .or_else(|_| URL_SAFE.decode(key))
        .or_else(|_| URL_SAFE_NO_PAD.decode(key))
        .ok()
}

pub(crate) fn sticker_file_hash(key: &str) -> Option<Vec<u8>> {
    decode_sticker_key(key).filter(|hash| hash.len() == 32)
}

pub(crate) fn normalize_recent_key(key: &str) -> String {
    use base64::Engine as _;
    decode_sticker_key(key)
        .map(|raw| base64::engine::general_purpose::STANDARD.encode(raw))
        .unwrap_or_else(|| key.to_string())
}

/// A sticker with sound is two files, and an attachment row is one file keyed by its message: the
/// track is filed under the message's own id plus this suffix, so asking for it is asking for an
/// attachment like any other and neither file can take the other's place.
pub fn sound_key(message_id: &str) -> String {
    format!("{message_id}#sound")
}

pub fn unix_now() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

/// "123:4@s.whatsapp.net" (a device) -> "123@s.whatsapp.net".
pub fn bare_jid(jid: &str) -> String {
    match jid.split_once('@') {
        Some((user, server)) => format!("{}@{server}", user.split(':').next().unwrap_or(user)),
        None => jid.to_string(),
    }
}

/// "442079460123" -> "GB".
pub fn phone_region(digits: &str) -> Option<String> {
    phone_parts(digits).map(|p| p.region).filter(|r| r.len() == 2)
}

/// "442079460123" -> GB / +44 / "20 7946 0123".
fn phone_parts(digits: &str) -> Option<PhoneDto> {
    let number = phonenumber::parse(None, format!("+{digits}")).ok()?;
    let code = format!("+{}", number.country().code());
    let region = number.country().id().map(|id| format!("{id:?}")).unwrap_or_default();
    let full = format_phone(digits);
    let national = full.strip_prefix(&code).map(|s| s.trim().to_string()).unwrap_or(full);
    Some(PhoneDto { region, code, national })
}

/// "442079460123" -> "+44 20 7946 0123" (international format for the number's country).
pub fn format_phone(digits: &str) -> String {
    let plus = format!("+{digits}");
    match phonenumber::parse(None, &plus) {
        Ok(number) => number.format().mode(phonenumber::Mode::International).to_string(),
        Err(_) => plus,
    }
}

/// First name for "Maya: hello" previews; phone numbers stay whole.
fn short_name(name: &str) -> String {
    if name.starts_with('+') {
        return name.to_string();
    }
    name.split_whitespace().next().unwrap_or(name).to_string()
}

/// "+15551234567" for phone-number JIDs, the bare id otherwise.
fn pretty_jid(jid: &str) -> String {
    let (user, server) = jid.split_once('@').unwrap_or((jid, ""));
    if server == "s.whatsapp.net" { format!("+{user}") } else { user.to_string() }
}

/// U+2219 BULLET OPERATOR, the mark WhatsApp puts over the digits of a number it won't show.
const HIDDEN_DIGIT: char = '\u{2219}';

/// WhatsApp hides the digits of a number it won't show and sends the mask as a name
/// ("+55∙∙∙∙∙∙∙∙18"): it names nobody, so a name of yours can take its place.
fn is_masked_number(name: &str) -> bool {
    name.contains(HIDDEN_DIGIT)
        && name.chars().all(|c| c.is_ascii_digit() || c == '+' || c == ' ' || c == HIDDEN_DIGIT)
}

/// Preview line for a message, and whether it is a label ("Photo") rather than something the
/// sender wrote: the app words labels in the user's language, so it must not pass them through.
pub fn preview(kind: &str, text: &str, file_name: &str) -> PreviewDto {
    let line = |text: String, label: bool| PreviewDto { text, kind: kind.to_string(), label, notice: None };
    let label = match kind {
        "text" | "system" => return line(text.to_string(), false),
        "image" => "Photo",
        "video" => "Video",
        "gif" => "GIF",
        "voice" => "Voice message",
        "audio" => "Audio",
        "document" => return line(if file_name.is_empty() { "Document".into() } else { file_name.into() }, file_name.is_empty()),
        "sticker" => "Sticker",
        "location" => "Location",
        "contact" => "Contact",
        // The poll's question: the app puts its own "Poll:" in front.
        "poll" => return line(text.to_string(), false),
        "deleted" => return line("This message was deleted".into(), true),
        // The noun the message names itself with ("photo", "video", "voice message", "text").
        "viewonce" => return line(text.to_string(), true),
        "" => "",
        _ => "Message",
    };
    if text.is_empty() { line(label.to_string(), true) } else { line(text.to_string(), false) }
}

/// Standard base64 (the UI decodes previews with Convert.FromBase64String).
/// Mentions as plain "@Name" (chat list previews): drops the markers and who they point at.
fn plain_mentions(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let mut hidden = false;
    for c in text.chars() {
        match c {
            '\u{2068}' => {}
            '\u{2063}' => hidden = true,
            '\u{2069}' => hidden = false,
            _ if hidden => {}
            _ => out.push(c),
        }
    }
    out
}

fn base64(data: &[u8]) -> String {
    const ABC: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(data.len().div_ceil(3) * 4);
    for chunk in data.chunks(3) {
        let b = [chunk[0], *chunk.get(1).unwrap_or(&0), *chunk.get(2).unwrap_or(&0)];
        let n = (u32::from(b[0]) << 16) | (u32::from(b[1]) << 8) | u32::from(b[2]);
        for i in 0..4 {
            if i <= chunk.len() {
                out.push(ABC[(n >> (18 - 6 * i) & 63) as usize] as char);
            } else {
                out.push('=');
            }
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn store() -> Store {
        Store::open(std::path::Path::new(":memory:")).expect("an in-memory store")
    }

    fn message(id: &str, sender: &str, ts: i64) -> StoredMessage {
        StoredMessage {
            id: id.to_string(),
            from_me: false,
            sender: sender.to_string(),
            push_name: String::new(),
            ts,
            kind: "text".to_string(),
            text: "hello".to_string(),
            file_name: String::new(),
            status: 0,
        }
    }

    fn chat<'a>(id: &'a str, name: &'a str, is_group: bool) -> ChatMeta<'a> {
        ChatMeta { id, name, is_group, unread: 0, pinned: 0, archived: false, mute_end: 0 }
    }

    fn apply_test_pin(
        s: &Store,
        chat_id: &str,
        parent: &str,
        event: &str,
        pinned: bool,
        duration: Option<u32>,
        at_ms: i64,
    ) -> bool {
        let parent = PinKey::new(chat_id, false, parent, "");
        let event = PinKey::new(chat_id, true, event, "");
        s.apply_pin(chat_id, &PinEvent::new(parent, event, pinned, duration, at_ms, 0))
    }

    fn pin_row(s: &Store, chat_id: &str, parent: &str) -> (i64, String, i64) {
        s.db.query_row(
            "SELECT pin_type, event_id, expires_at FROM pins WHERE chat_id = ?1 AND message_id = ?2",
            [chat_id, parent],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
        )
        .expect("the pin row")
    }

    /// A sticker message with its attachment, as it comes in or goes out.
    fn sticker(s: &Store, chat_id: &str, id: &str, from_me: bool, ts: i64, enc: &str) {
        let mut m = message(id, "5511999990001@s.whatsapp.net", ts);
        m.kind = "sticker".into();
        m.from_me = from_me;
        s.insert_message(chat_id, &m);
        s.insert_media(
            chat_id,
            id,
            &Media {
                media_type: "sticker",
                direct_path: format!("/cdn/{id}"),
                file_sha256: enc.as_bytes().to_vec(),
                file_enc_sha256: enc.as_bytes().to_vec(),
                mimetype: "image/webp".into(),
                ..Default::default()
            },
        );
    }

    /// A notice is the app's words, so a row carries which sentence it is and who it names, and no
    /// words of its own: a name that has a comma in it stays one name, because the names are a list
    /// and not a sentence the app has to split.
    #[test]
    fn a_notice_carries_which_sentence_it_is() {
        let s = store();
        let chat_id = "5511999990003@g.us";
        s.ensure_chat(chat_id, true);
        let mut row = message("N1", "", 100);
        (row.kind, row.text) = ("system".into(), String::new());
        s.insert_message(chat_id, &row);
        let args = json!({ "who": crate::extract::SELF, "names": ["Alice", "Bob, the builder"] });
        s.insert_extra(chat_id, "N1", &[], Some(&crate::extract::notice("notice.membersAdded", args)));

        let dto = s.to_dto(chat_id, row);
        assert_eq!(dto.text, "", "a notice has no words of its own");
        let carried = dto.extra.expect("the notice reaches the app").to_string();
        assert!(carried.contains("notice.membersAdded"), "key: {carried}");
        assert!(carried.contains("Bob, the builder"), "names keep their commas: {carried}");
        assert!(carried.contains(crate::extract::SELF), "who: {carried}");
    }

    /// A chat row says what its last message says: when that message is a notice, the row carries
    /// the notice too, since only the app has the words for it — otherwise the row under the name
    /// would stay in the English the core wrote while the chat itself spoke the user's language.
    #[test]
    fn a_chat_row_carries_the_notice_it_shows() {
        let s = store();
        let chat_id = "5511999990010@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let mut notice = message("N1", "", 100);
        (notice.kind, notice.text) = ("system".into(), String::new());
        s.insert_message(chat_id, &notice);
        let args = json!({ "who": crate::extract::SELF });
        s.insert_extra(chat_id, "N1", &[], Some(&crate::extract::notice("notice.pinned", args)));

        let row = s.chat(chat_id).expect("the chat");
        assert_eq!(row.preview.kind, "system");
        assert_eq!(row.preview.text, "", "the row has no English to show");
        let notice = row.preview.notice.expect("the row carries the sentence to word").to_string();
        assert!(notice.contains("notice.pinned"), "key: {notice}");
        assert!(notice.contains(crate::extract::SELF), "who: {notice}");
    }

    /// The text export is built from the same lines the app shows, so a notice in an exported chat
    /// is worded in the app's language too, and an attachment still names itself and keeps its
    /// caption.
    #[test]
    fn an_exported_line_is_a_line_the_app_can_word() {
        let s = store();
        let chat_id = "5511999990011@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let mut pinned = message("N1", "", 100);
        (pinned.kind, pinned.text, pinned.from_me) = ("system".into(), String::new(), true);
        s.insert_message(chat_id, &pinned);
        let args = json!({ "who": crate::extract::SELF });
        s.insert_extra(chat_id, "N1", &[], Some(&crate::extract::notice("notice.pinned", args)));
        let mut photo = message("P1", chat_id, 200);
        (photo.kind, photo.text) = ("image".into(), "The waterfall".into());
        s.insert_message(chat_id, &photo);

        let lines = s.export_lines(chat_id);
        assert_eq!(lines.len(), 2);
        let notice = lines.iter().find(|l| l.preview.kind == "system").expect("the notice's line");
        assert!(notice.preview.notice.is_some(), "the export carries the sentence to word");
        assert_eq!(notice.who, crate::extract::SELF, "you are the sentinel, not an English word");
        let media = lines.iter().find(|l| l.preview.kind == "image").expect("the photo's line");
        assert_eq!((media.preview.text.as_str(), media.preview.label), ("The waterfall", false));
    }

    /// The panel's Recents are the stickers you sent, each file once: the ones other people
    /// send must not push yours out. Backfill replays Web's weight rules oldest to newest.
    #[test]
    fn recents_are_the_stickers_you_sent() {
        let s = store();
        let chat_id = "5511999990002@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        sticker(&s, chat_id, "A", true, 100, "mine-1");
        sticker(&s, chat_id, "B", false, 200, "theirs");
        sticker(&s, chat_id, "C", true, 300, "mine-2");
        sticker(&s, chat_id, "D", true, 400, "mine-1");

        let recents = s.recent_stickers(10);
        let ids: Vec<String> = recents.iter().map(|s| s.message_id.clone()).collect();
        assert_eq!(
            ids,
            ["A", "C"],
            "reuse keeps the original msgId, as Web does"
        );
        assert_eq!(
            recents[0].ts, 400_000,
            "reuse moves the existing entry's timestamp"
        );
        assert_eq!(
            recents[0].weight,
            Some(1.9),
            "A decayed to .9 when C arrived, then gained 1"
        );
        assert_eq!(
            recents[1].weight,
            Some(0.9),
            "every other entry decays by .9 on a send"
        );
        assert_eq!(recents[0].id, recent_key(chat_id, "A", b"mine-1"));
        assert_ne!(
            recents[0].id, recents[1].id,
            "different files keep different tiles"
        );
    }

    #[test]
    fn a_new_recent_starts_at_one_and_each_later_reuse_gains_one() {
        let s = store();
        let chat_id = "5511999990002@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        sticker(&s, chat_id, "A", true, 100, "mine-1");
        assert!(s.record_recent_sticker(chat_id, "A", 100_000));
        assert_eq!(s.recent_stickers(10)[0].weight, Some(1.0));

        sticker(&s, chat_id, "C", true, 300, "mine-2");
        assert!(s.record_recent_sticker(chat_id, "C", 300_000));
        sticker(&s, chat_id, "D", true, 400, "mine-1");
        assert!(s.record_recent_sticker(chat_id, "D", 400_000));
        sticker(&s, chat_id, "E", true, 500, "mine-1");
        assert!(s.record_recent_sticker(chat_id, "E", 500_000));

        let recents = s.recent_stickers(10);
        assert_eq!(
            recents[0].message_id, "A",
            "neither reuse replaces the original msgId"
        );
        assert_eq!(recents[0].ts, 500_000);
        assert_eq!(recents[0].weight, Some(2.9));
        assert_eq!(
            recents[1].weight,
            Some(0.81),
            "two later sends decayed C: 1 -> .9 -> .81"
        );
    }

    #[test]
    fn recent_removal_obeys_its_timestamp_and_a_future_send_can_readd() {
        let s = store();
        let chat_id = "5511999990002@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        sticker(&s, chat_id, "A", true, 100, "mine-1");
        sticker(&s, chat_id, "C", true, 300, "mine-2");
        let recents = s.recent_stickers(10);
        let key = recents
            .iter()
            .find(|x| x.message_id == "A")
            .expect("A's recent row")
            .id
            .clone();

        s.remove_recent_sticker(&key, Some(99_999));
        assert!(
            s.recent_stickers(10).iter().any(|x| x.id == key),
            "an older removal leaves a newer entry"
        );
        s.remove_recent_sticker(&key, Some(100_000));
        assert!(
            !s.recent_stickers(10).iter().any(|x| x.id == key),
            "the timestamp boundary removes"
        );
        assert!(
            !s.recent_stickers(10).iter().any(|x| x.id == key),
            "opening the panel does not backfill it again"
        );

        sticker(&s, chat_id, "D", true, 400, "mine-1");
        assert!(s.record_recent_sticker(chat_id, "D", 400_000));
        assert!(
            s.recent_stickers(10)
                .iter()
                .any(|x| x.id == key && x.message_id == "D"),
            "a future send re-adds it"
        );
        s.remove_recent_sticker(&key, None);
        assert!(
            !s.recent_stickers(10).iter().any(|x| x.id == key),
            "no timestamp removes unconditionally"
        );
    }

    #[test]
    fn recents_are_capped_at_32_and_accept_url_safe_event_keys() {
        let s = store();
        let chat_id = "5511999990002@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        for n in 0..33 {
            sticker(
                &s,
                chat_id,
                &format!("S{n:02}"),
                true,
                n + 1,
                &format!("hash-{n:02}"),
            );
        }
        let recents = s.recent_stickers(120);
        assert_eq!(recents.len(), 32);
        assert_eq!(recents.first().map(|x| x.message_id.as_str()), Some("S32"));
        assert_eq!(recents.last().map(|x| x.message_id.as_str()), Some("S01"));

        use base64::Engine as _;
        let standard = base64::engine::general_purpose::STANDARD.encode([251, 255]);
        let url_safe = base64::engine::general_purpose::URL_SAFE_NO_PAD.encode([251, 255]);
        assert_eq!(standard, "+/8=");
        assert_eq!(url_safe, "-_8");
        assert_eq!(normalize_recent_key(&url_safe), standard);
        s.remove_recent_sticker(&url_safe, None);
    }

    /// A pin holds what a chat's preview holds — the line, the kind, and whether the line is a
    /// label — so the app can word it: a pinned photo reads "Foto" in a Portuguese window, and a
    /// pinned call is not left saying "Missed voice call" whatever the language it runs in.
    #[test]
    fn a_pin_carries_what_the_app_needs_to_word_it() {
        let s = store();
        let chat_id = "5511999990009@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let mut photo = message("P1", chat_id, 10);
        (photo.kind, photo.text) = ("image".into(), String::new());   // no caption: a label
        s.insert_message(chat_id, &photo);
        let mut call = message("C1", chat_id, 20);
        (call.kind, call.text) = ("call".into(), "Missed voice call".into());
        s.insert_message(chat_id, &call);
        apply_test_pin(&s, chat_id, "P1", "E1", true, Some(3_600), unix_now() * 1000);
        apply_test_pin(&s, chat_id, "C1", "E2", true, Some(3_600), unix_now() * 1000 + 1000);

        let pins = s.pins(chat_id);
        assert_eq!(pins.len(), 2);
        let photo_pin = pins.iter().find(|p| p.id == "P1").expect("the photo's pin");
        assert_eq!(
            (photo_pin.preview.text.as_str(), photo_pin.preview.kind.as_str(), photo_pin.preview.label),
            ("Photo", "image", true)
        );
        let call_pin = pins.iter().find(|p| p.id == "C1").expect("the call's pin");
        assert_eq!(
            (call_pin.preview.text.as_str(), call_pin.preview.kind.as_str(), call_pin.preview.label),
            ("Missed voice call", "call", false)
        );
    }

    #[test]
    fn a_pin_waits_for_its_parent_and_then_resolves() {
        let s = store();
        let chat_id = "5511999990020@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        assert!(apply_test_pin(&s, chat_id, "P1", "E1", true, Some(604_800), unix_now() * 1000));
        assert!(s.pins(chat_id).is_empty(), "an orphan is not a generic message preview");

        s.insert_message(chat_id, &message("P1", chat_id, 123));
        let pins = s.pins(chat_id);
        assert_eq!(pins.len(), 1);
        assert_eq!((pins[0].id.as_str(), pins[0].ts, pins[0].preview.text.as_str()), ("P1", 123, "hello"));
    }

    #[test]
    fn an_older_pin_replay_cannot_overwrite_a_newer_unpin() {
        let s = store();
        let chat_id = "5511999990021@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        s.insert_message(chat_id, &message("P1", chat_id, 123));
        let now = unix_now() * 1000;
        apply_test_pin(&s, chat_id, "P1", "E1", true, Some(604_800), now + 1000);
        apply_test_pin(&s, chat_id, "P1", "E2", false, None, now + 2000);
        assert!(!apply_test_pin(&s, chat_id, "P1", "E0", true, Some(604_800), now + 500));
        assert_eq!(pin_row(&s, chat_id, "P1").1, "E2");
        assert_eq!(pin_row(&s, chat_id, "P1").0, 2);
        assert!(s.pins(chat_id).is_empty());

        apply_test_pin(&s, chat_id, "P1", "E3", true, Some(604_800), now + 3000);
        assert_eq!(s.pins(chat_id).len(), 1, "a genuinely newer pin can reactivate the parent");
    }

    #[test]
    fn never_and_an_omitted_duration_are_not_the_same_expiry() {
        let s = store();
        let chat_id = "5511999990022@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let now = unix_now();
        apply_test_pin(&s, chat_id, "NEVER", "E1", true, Some(0), now * 1000);
        apply_test_pin(&s, chat_id, "DEFAULT", "E2", true, None, now * 1000 + 1000);
        assert_eq!(pin_row(&s, chat_id, "NEVER").2, 0);
        assert!(pin_row(&s, chat_id, "DEFAULT").2 > now);
    }

    #[test]
    fn expiry_leaves_a_tombstone_instead_of_deleting_the_event() {
        let s = store();
        let chat_id = "5511999990023@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        s.insert_message(chat_id, &message("P1", chat_id, 123));
        let now = unix_now();
        apply_test_pin(&s, chat_id, "P1", "E1", true, Some(1), (now - 10) * 1000);
        assert!(s.pins(chat_id).is_empty());
        assert!(s.expire_pins(now).contains(&chat_id.to_string()));
        assert_eq!(pin_row(&s, chat_id, "P1").0, 2);
        let count: i64 = s.db.query_row("SELECT COUNT(*) FROM pins WHERE chat_id = ?1", [chat_id], |r| r.get(0)).unwrap();
        assert_eq!(count, 1);
    }

    #[test]
    fn a_pin_resolves_its_parent_through_a_lid_pn_alias() {
        let s = store();
        let lid = "100000000000020@lid";
        let pn = "5511999990024@s.whatsapp.net";
        s.ensure_chat(lid, false);
        s.add_alias(pn, lid);
        s.insert_message(lid, &message("P1", lid, 123));
        let parent = PinKey::new(pn, false, "P1", "");
        let event = PinKey::new(pn, true, "E1", "");
        assert!(s.apply_pin(pn, &PinEvent::new(parent, event, true, Some(604_800), unix_now() * 1000, 0)));
        let pins = s.pins(lid);
        assert_eq!(pins.len(), 1);
        assert_eq!((pins[0].id.as_str(), pins[0].ts), ("P1", 123));
    }

    #[test]
    fn a_fifth_pin_trims_the_oldest_to_a_tombstone() {
        let s = store();
        let chat_id = "5511999990025@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let now = unix_now() * 1000;
        for i in 0..5 {
            let parent = format!("P{i}");
            let event = format!("E{i}");
            s.insert_message(chat_id, &message(&parent, chat_id, i));
            apply_test_pin(&s, chat_id, &parent, &event, true, Some(604_800), now + i * 1000);
        }
        assert_eq!(s.pins(chat_id).len(), 4);
        assert!(!s.pins(chat_id).iter().any(|pin| pin.id == "P0"));
        assert_eq!(pin_row(&s, chat_id, "P0").0, 2);
        let count: i64 = s.db.query_row("SELECT COUNT(*) FROM pins WHERE chat_id = ?1", [chat_id], |r| r.get(0)).unwrap();
        assert_eq!(count, 5, "the displaced event remains as a tombstone");
    }

    #[test]
    fn a_group_pin_rejects_a_same_id_from_another_participant() {
        let s = store();
        let group = "120363000000000003@g.us";
        let author = "100000000000003@lid";
        let other = "100000000000004@lid";
        s.ensure_chat(group, true);
        s.insert_message(group, &message("P1", author, 123));
        let parent = PinKey::new(group, false, "P1", other);
        let event = PinKey::new(group, true, "E1", other);
        assert!(s.apply_pin(group, &PinEvent::new(parent, event, true, Some(604_800), unix_now() * 1000, 0)));
        assert!(s.pins(group).is_empty(), "the id matches but the author does not");
    }

    #[test]
    fn the_same_operation_id_is_idempotent_across_alias_forms() {
        let s = store();
        let lid = "100000000000005@lid";
        let pn = "5511999990027@s.whatsapp.net";
        s.ensure_chat(lid, false);
        s.add_alias(pn, lid);
        s.insert_message(lid, &message("P1", lid, 123));
        let at = unix_now() * 1000;
        let first = PinEvent::new(PinKey::new(pn, false, "P1", ""), PinKey::new(pn, true, "E1", ""), true, Some(604_800), at, 0);
        let echo = PinEvent::new(PinKey::new(lid, false, "P1", ""), PinKey::new(lid, true, "E1", ""), true, Some(604_800), at, 0);
        assert!(s.apply_pin(pn, &first));
        assert!(!s.apply_pin(lid, &echo));
        let count: i64 = s.db.query_row("SELECT COUNT(*) FROM pins WHERE chat_id = ?1", [lid], |r| r.get(0)).unwrap();
        assert_eq!(count, 1);
        assert_eq!(s.pins(lid).len(), 1);
    }

    #[test]
    fn server_time_orders_an_event_whose_sender_time_is_missing() {
        let s = store();
        let chat_id = "5511999990028@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        s.insert_message(chat_id, &message("P1", chat_id, 123));
        let now = unix_now() * 1000;
        let first = PinEvent::new(PinKey::new(chat_id, false, "P1", ""), PinKey::new(chat_id, true, "E1", ""), true, Some(604_800), 0, now + 1000);
        let second = PinEvent::new(PinKey::new(chat_id, false, "P1", ""), PinKey::new(chat_id, true, "E2", ""), false, None, 0, now + 2000);
        assert!(s.apply_pin(chat_id, &first));
        assert!(s.apply_pin(chat_id, &second));
        assert_eq!(pin_row(&s, chat_id, "P1").1, "E2");
        assert!(s.pins(chat_id).is_empty());
    }

    #[test]
    fn equal_timestamps_have_a_stable_winner_and_duplicates_are_ignored() {
        let run = |first: &str, second: &str| -> String {
            let s = store();
            let chat_id = "5511999990029@s.whatsapp.net";
            s.ensure_chat(chat_id, false);
            let at = unix_now() * 1000;
            apply_test_pin(&s, chat_id, "P1", first, true, Some(604_800), at);
            apply_test_pin(&s, chat_id, "P1", second, true, Some(604_800), at);
            assert!(!apply_test_pin(&s, chat_id, "P1", second, true, Some(604_800), at));
            pin_row(&s, chat_id, "P1").1
        };
        assert_eq!(run("E1", "E2"), run("E2", "E1"));
    }

    #[test]
    fn merging_aliases_keeps_the_newer_unpin_tombstone() {
        let s = store();
        let from = "5511999990030@s.whatsapp.net";
        let into = "100000000000006@lid";
        s.ensure_chat(from, false);
        s.ensure_chat(into, false);
        s.insert_message(from, &message("P1", from, 123));
        s.insert_message(into, &message("P1", into, 123));
        let now = unix_now() * 1000;
        apply_test_pin(&s, from, "P1", "E1", true, Some(604_800), now + 1000);
        apply_test_pin(&s, into, "P1", "E2", false, None, now + 2000);
        s.add_alias(from, into);
        assert_eq!(pin_row(&s, into, "P1").1, "E2");
        assert_eq!(pin_row(&s, into, "P1").0, 2);
        assert!(s.pins(into).is_empty(), "the older active row must not resurrect the pin");
    }

    #[test]
    fn server_time_breaks_same_second_ties_for_display_and_trimming() {
        let s = store();
        let chat_id = "5511999990031@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let second = unix_now();
        for i in 0..5_i64 {
            let parent = format!("P{i}");
            // Reverse the ids so an id-only tie-break chooses the oldest row.
            let event = format!("E{}", 4 - i);
            s.insert_message(chat_id, &message(&parent, chat_id, i));
            let parent_key = PinKey::new(chat_id, false, parent.as_str(), "");
            let event_key = PinKey::new(chat_id, true, event.as_str(), "");
            let at_ms = second * 1000 + 100 + i;
            assert!(s.apply_pin(
                chat_id,
                &PinEvent::new(parent_key, event_key, true, Some(604_800), 0, at_ms),
            ));
        }

        let pins = s.pins(chat_id);
        assert_eq!(pins.len(), 4);
        assert_eq!(pins[0].id, "P4", "the newest server timestamp leads the banner");
        assert_eq!(pin_row(&s, chat_id, "P0").0, 2, "the oldest pin is trimmed");
        assert_eq!(pin_row(&s, chat_id, "P4").0, 1, "the newest pin survives");
    }

    #[test]
    fn mixed_timestamp_rows_use_operation_recency_for_display_and_trimming() {
        let s = store();
        let chat_id = "5511999990035@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let second = unix_now();
        for i in 0..5_i64 {
            let parent = format!("P{i}");
            let event = format!("E{i}");
            s.insert_message(chat_id, &message(&parent, chat_id, i));
            let (sender, server) = if i < 4 {
                (second * 1000 + 100 + i * 100, 0)
            } else {
                (0, second * 1000 + 900)
            };
            assert!(s.apply_pin(
                chat_id,
                &PinEvent::new(
                    PinKey::new(chat_id, false, parent.as_str(), ""),
                    PinKey::new(chat_id, true, event.as_str(), ""),
                    true,
                    Some(604_800),
                    sender,
                    server,
                ),
            ));
        }

        let pins = s.pins(chat_id);
        assert_eq!(pins.len(), 4);
        assert_eq!(pins[0].id, "P4", "sender-else-server time decides recency");
        assert_eq!(pin_row(&s, chat_id, "P0").0, 2);
        assert_eq!(pin_row(&s, chat_id, "P4").0, 1, "the newer server-only row is not trimmed");
    }

    #[test]
    fn an_echo_corrects_server_metadata_without_reapplying_the_operation() {
        let s = store();
        let chat_id = "5511999990032@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        s.insert_message(chat_id, &message("P1", chat_id, 123));
        let sent_at = unix_now() * 1000;
        let parent = PinKey::new(chat_id, false, "P1", "");
        let event = PinKey::new(chat_id, true, "E1", "");
        assert!(s.apply_pin(
            chat_id,
            &PinEvent::new(parent.clone(), event.clone(), true, Some(60), sent_at, 0),
        ));

        let echoed_at = sent_at + 5000;
        assert!(!s.apply_pin(
            chat_id,
            &PinEvent::new(parent, event, true, Some(60), sent_at, echoed_at),
        ));
        let (server, expires_at): (i64, i64) = s
            .db
            .query_row(
                "SELECT server_timestamp_ms, expires_at FROM pins WHERE chat_id = ?1 AND message_id = ?2",
                params![chat_id, "P1"],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .expect("the corrected pin row");
        assert_eq!(server, echoed_at);
        assert_eq!(expires_at, echoed_at / 1000 + 60);
        assert_eq!(s.pins(chat_id).len(), 1);
        let count: i64 = s.db.query_row("SELECT COUNT(*) FROM pins WHERE chat_id = ?1", [chat_id], |r| r.get(0)).unwrap();
        assert_eq!(count, 1, "the echo is metadata, not a second operation");
    }

    #[test]
    fn a_parent_without_a_chat_jid_is_not_a_resolvable_identity() {
        let s = store();
        let chat_id = "5511999990033@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let parent = PinKey::new("", false, "P1", "");
        let event = PinKey::new(chat_id, true, "E1", "");
        assert!(!s.apply_pin(chat_id, &PinEvent::new(parent, event, true, Some(604_800), unix_now() * 1000, 0)));
        let count: i64 = s.db.query_row("SELECT COUNT(*) FROM pins WHERE chat_id = ?1", [chat_id], |r| r.get(0)).unwrap();
        assert_eq!(count, 0);
    }

    #[test]
    fn identity_schema_reset_happens_once_and_normalized_rows_survive_reopen() {
        let unique = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .expect("the clock")
            .as_nanos();
        let path = std::env::temp_dir().join(format!("wafluent-identity-schema-{}-{unique}.db", std::process::id()));
        let pn = "5511999990106@s.whatsapp.net";
        let cus = "5511999990106@c.us";
        let lid = "100000000000106@lid";
        {
            let db = rusqlite::Connection::open(&path).expect("the legacy database");
            db.execute_batch(
                "CREATE TABLE names(jid TEXT PRIMARY KEY, push_name TEXT NOT NULL DEFAULT '', full_name TEXT NOT NULL DEFAULT '');
                 INSERT INTO names VALUES('legacy@lid', 'Old', 'Legacy');
                 CREATE TABLE aliases(alt TEXT PRIMARY KEY, chat_id TEXT NOT NULL);
                 INSERT INTO aliases VALUES('legacy-pn@c.us', 'legacy@lid');
                 CREATE TABLE numbers(lid TEXT PRIMARY KEY, number TEXT NOT NULL);
                 INSERT INTO numbers VALUES('legacy@lid', '123');
                 PRAGMA user_version = 1;",
            )
            .expect("the legacy identity tables");
        }
        {
            let s = Store::open(&path).expect("the reset database");
            for table in ["names", "aliases", "numbers"] {
                let rows: i64 = s.db.query_row(&format!("SELECT COUNT(*) FROM {table}"), [], |r| r.get(0)).unwrap();
                assert_eq!(rows, 0, "the unversioned {table} rows are discarded once");
            }
            let version: i64 =
                s.db.pragma_query_value(None, "user_version", |r| r.get(0))
                    .unwrap();
            assert_eq!(version, 4);
            s.add_alias(cus, lid);
            s.set_full_name(cus, "New", FullNameSource::AppState, 10);
            assert_eq!(s.person_name(pn, ""), "New");
        }
        {
            let s = Store::open(&path).expect("the reopened database");
            let version: i64 =
                s.db.pragma_query_value(None, "user_version", |r| r.get(0))
                    .unwrap();
            assert_eq!(version, 4, "reopening must not reset identity again");
            assert_eq!(s.person_name(pn, ""), "New");
            assert_eq!(s.canonical(cus), s.canonical(lid));
            let rows: i64 = s.db.query_row("SELECT COUNT(*) FROM names", [], |r| r.get(0)).unwrap();
            assert_eq!(rows, 1, "@c.us did not create a second name row");
        }
        for suffix in ["", "-wal", "-shm", "-journal"] {
            let _ = std::fs::remove_file(format!("{}{suffix}", path.display()));
        }
    }

    #[test]
    fn the_pin_schema_reset_happens_once_and_new_rows_survive_reopen() {
        let unique = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .expect("the clock")
            .as_nanos();
        let path = std::env::temp_dir().join(format!("wafluent-pin-schema-{}-{unique}.db", std::process::id()));
        let chat_id = "5511999990034@s.whatsapp.net";
        {
            let db = rusqlite::Connection::open(&path).expect("the legacy database");
            db.execute_batch(
                "CREATE TABLE pins(chat_id TEXT NOT NULL, message_id TEXT NOT NULL, pinned_at INTEGER NOT NULL,
                                   expires_at INTEGER NOT NULL, PRIMARY KEY(chat_id, message_id));
                 INSERT INTO pins VALUES('legacy-chat', 'legacy-message', 1, 2);
                 PRAGMA user_version = 0;",
            )
            .expect("the legacy pin table");
        }
        {
            let s = Store::open(&path).expect("the reset database");
            let old_rows: i64 = s.db.query_row("SELECT COUNT(*) FROM pins", [], |r| r.get(0)).unwrap();
            assert_eq!(old_rows, 0, "the old single-id rows are discarded once");
            let version: i64 =
                s.db.pragma_query_value(None, "user_version", |r| r.get(0))
                    .unwrap();
            assert_eq!(version, 4);
            s.ensure_chat(chat_id, false);
            s.insert_message(chat_id, &message("P1", chat_id, 123));
            assert!(apply_test_pin(&s, chat_id, "P1", "E1", true, Some(604_800), unix_now() * 1000));
        }
        {
            let s = Store::open(&path).expect("the reopened database");
            assert_eq!(
                s.pins(chat_id).len(),
                1,
                "version 4 keeps the new pin table"
            );
            assert_eq!(pin_row(&s, chat_id, "P1").1, "E1");
            let version: i64 =
                s.db.pragma_query_value(None, "user_version", |r| r.get(0))
                    .unwrap();
            assert_eq!(version, 4, "reopening must not reset the table again");
        }
        for suffix in ["", "-wal", "-shm", "-journal"] {
            let _ = std::fs::remove_file(format!("{}{suffix}", path.display()));
        }
    }

    #[test]
    fn sticker_schema_reset_replaces_unreleased_rows_and_happens_once() {
        let unique = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .expect("the clock")
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "wafluent-sticker-schema-{}-{unique}.db",
            std::process::id()
        ));
        {
            let db = rusqlite::Connection::open(&path).expect("the version-2 database");
            db.execute_batch(
                "CREATE TABLE media(old TEXT);
                 INSERT INTO media VALUES('old');
                 CREATE TABLE recent_stickers(old TEXT);
                 INSERT INTO recent_stickers VALUES('old');
                 CREATE TABLE favorite_stickers(old TEXT);
                 INSERT INTO favorite_stickers VALUES('old');
                 CREATE TABLE flags(key TEXT PRIMARY KEY);
                 INSERT INTO flags VALUES('recent_stickers_initialized_v1'), ('favorite_stickers_synced_v8');
                 PRAGMA user_version = 2;",
            )
            .expect("the old sticker tables");
        }
        {
            let s = Store::open(&path).expect("the version-4 database");
            for table in ["media", "recent_stickers", "favorite_stickers"] {
                let rows: i64 =
                    s.db.query_row(&format!("SELECT COUNT(*) FROM {table}"), [], |r| r.get(0))
                        .unwrap();
                assert_eq!(
                    rows, 0,
                    "unreleased {table} rows are replaced, not migrated"
                );
            }
            let columns: i64 =
                s.db.query_row(
                    "SELECT COUNT(*) FROM pragma_table_info('media') WHERE name IN
                 ('url','media_key_timestamp','sticker_sent_ts','animated','is_lottie','emojis',
                  'accessibility_label','is_avatar','is_ai_sticker','premium','reuploaded')",
                    [],
                    |r| r.get(0),
                )
                .unwrap();
            assert_eq!(columns, 11);
            assert!(
                !s.flag("recent_stickers_initialized_v2"),
                "the old v1 flag does not suppress backfill"
            );
            assert!(
                !s.flag(crate::STICKERS_SYNCED),
                "the old v8 flag does not suppress the replay"
            );
            let version: i64 =
                s.db.pragma_query_value(None, "user_version", |r| r.get(0))
                    .unwrap();
            assert_eq!(version, 4);
            s.insert_media(
                FAVORITES,
                "new",
                &Media {
                    media_type: "sticker",
                    direct_path: "/cdn/new".into(),
                    url: "https://example.invalid/new".into(),
                    ..Default::default()
                },
            );
            s.set_flag("recent_stickers_initialized_v2")
                .expect("the new flag");
        }
        {
            let s = Store::open(&path).expect("the reopened database");
            let version: i64 =
                s.db.pragma_query_value(None, "user_version", |r| r.get(0))
                    .unwrap();
            assert_eq!(version, 4, "reopening does not reset sticker tables again");
            let (media, _) = s.media(FAVORITES, "new").expect("the new row survives");
            assert_eq!(media.url, "https://example.invalid/new");
            assert!(s.flag("recent_stickers_initialized_v2"));
        }
        for suffix in ["", "-wal", "-shm", "-journal"] {
            let _ = std::fs::remove_file(format!("{}{suffix}", path.display()));
        }
    }

    #[test]
    fn channel_schema_reset_replaces_string_previews_and_happens_once() {
        let unique = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .expect("the clock")
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "wafluent-channel-schema-{}-{unique}.db",
            std::process::id()
        ));
        let id = "new@newsletter";
        {
            let db = rusqlite::Connection::open(&path).expect("the version-3 database");
            db.execute_batch(
                "CREATE TABLE channels(id TEXT PRIMARY KEY, data TEXT NOT NULL, seen_ts INTEGER NOT NULL DEFAULT 0, pos INTEGER NOT NULL DEFAULT 0);
                 INSERT INTO channels(id, data) VALUES('legacy@newsletter',
                   '{\"id\":\"legacy@newsletter\",\"name\":\"Legacy\",\"description\":\"\",\"followers\":1,\"verified\":false,\"followed\":true,\"muted\":false,\"lastTs\":1,\"preview\":\"Photo\",\"unread\":0}');
                 PRAGMA user_version = 3;",
            )
            .expect("the old string-preview channel row");
        }
        {
            let s = Store::open(&path).expect("the version-4 database");
            assert!(s.channels().is_empty(), "the old cache is dropped explicitly, not parsed row by row");
            let version: i64 = s.db.pragma_query_value(None, "user_version", |r| r.get(0)).unwrap();
            assert_eq!(version, 4);
            let channel = crate::protocol::ChannelDto {
                id: id.into(),
                name: "New".into(),
                description: String::new(),
                followers: 7,
                verified: false,
                avatar: None,
                followed: true,
                muted: false,
                last_ts: 20,
                preview: PreviewDto {
                    text: "Photo".into(),
                    kind: "image".into(),
                    label: true,
                    notice: None,
                },
                unread: 2,
            };
            s.set_channels(&[channel]);
            s.set_channel_muted(id, true);
            s.set_channel_seen(id, 123);
        }
        {
            let s = Store::open(&path).expect("the reopened database");
            let version: i64 = s.db.pragma_query_value(None, "user_version", |r| r.get(0)).unwrap();
            assert_eq!(version, 4, "reopening does not reset channels again");
            let rows = s.channels();
            assert_eq!(rows.len(), 1, "the structured row survives reopen");
            let channel = &rows[0];
            assert_eq!(channel.id, id);
            assert!(channel.muted);
            assert_eq!(s.channel_seen(id), 123);
            assert_eq!(
                (channel.preview.text.as_str(), channel.preview.kind.as_str(), channel.preview.label),
                ("Photo", "image", true),
                "the cache preserves what the app needs to localize the label"
            );
            let data: String = s.db.query_row("SELECT data FROM channels WHERE id = ?1", [id], |r| r.get(0)).unwrap();
            assert!(data.contains("\"preview\":{\"text\":\"Photo\",\"kind\":\"image\",\"label\":true}"));
        }
        for suffix in ["", "-wal", "-shm", "-journal"] {
            let _ = std::fs::remove_file(format!("{}{suffix}", path.display()));
        }
    }

    /// The media panel and search read their rows the way a page does: the same parts, from one
    /// pass instead of six statements a message.
    #[test]
    fn the_media_panel_and_search_carry_what_a_bubble_needs() {
        let s = store();
        let chat_id = "5511999990006@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let mut photo = message("P1", chat_id, 20);
        (photo.kind, photo.from_me, photo.text) = ("image".into(), true, "the beach".into());
        s.insert_message(chat_id, &photo);
        s.insert_media(
            chat_id,
            "P1",
            &Media {
                media_type: "image",
                direct_path: "/cdn/p1".into(),
                mimetype: "image/jpeg".into(),
                width: 640,
                height: 480,
                ..Default::default()
            },
        );
        s.insert_extra(chat_id, "P1", &[9, 8, 7], Some(&serde_json::json!({ "caption": 1 })));
        let mut doc = message("D1", chat_id, 10);
        (doc.kind, doc.text, doc.file_name) = ("document".into(), "the invoice".into(), "invoice.pdf".into());
        s.insert_message(chat_id, &doc);

        let (pictures, documents, links) = s.chat_media(chat_id);
        assert_eq!((pictures.len(), documents.len(), links.len()), (1, 1, 0));
        let media = pictures[0].media.as_ref().expect("the picture's attachment");
        assert_eq!((media.width, media.height), (640, 480));
        assert_eq!(pictures[0].thumb.as_deref(), Some("CQgH"));           // its preview, base64
        assert_eq!(pictures[0].extra.as_ref().and_then(|e| e["caption"].as_u64()), Some(1));
        assert_eq!(documents[0].file_name, "invoice.pdf");

        let hits = s.search(chat_id, "invoice");
        assert_eq!(hits.len(), 1);
        assert_eq!(hits[0].id, "D1");
        assert_eq!(hits[0].file_name, "invoice.pdf");
        assert_eq!(s.search(chat_id, "beach").len(), 1);
    }

    /// A page of a chat carries what every bubble needs — its attachment, its preview, its flags —
    /// read with the message rather than asked for once per row.
    #[test]
    fn a_page_carries_what_each_bubble_needs() {
        let s = store();
        let chat_id = "5511999990005@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let mut m = message("A", chat_id, 10);
        m.kind = "image".into();
        s.insert_message(chat_id, &m);
        s.insert_media(
            chat_id,
            "A",
            &Media {
                media_type: "image",
                direct_path: "/cdn/a".into(),
                mimetype: "image/jpeg".into(),
                width: 800,
                height: 600,
                ..Default::default()
            },
        );
        s.insert_extra(chat_id, "A", &[1, 2, 3], Some(&serde_json::json!({ "pages": 2 })));
        s.set_forwarded(chat_id, "A", 3);

        let page = s.messages(chat_id, 10);
        assert_eq!(page.len(), 1);
        let dto = &page[0];
        let media = dto.media.as_ref().expect("its attachment");
        assert_eq!((media.width, media.height, media.mime.as_str()), (800, 600, "image/jpeg"));
        assert_eq!(dto.thumb.as_deref(), Some("AQID"));           // the preview, base64
        assert_eq!(dto.extra.as_ref().and_then(|e| e["pages"].as_u64()), Some(2));
        assert_eq!(dto.forwarded, 3);
    }

    /// A sticker whose file hash the phone didn't send can't be compared with anything, so it
    /// is listed as it is instead of hiding every other one.
    #[test]
    fn a_sticker_without_a_hash_is_not_swallowed() {
        let s = store();
        let chat_id = "5511999990004@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        sticker(&s, chat_id, "A", true, 100, "");
        sticker(&s, chat_id, "B", true, 200, "");

        let recents: Vec<String> = s.recent_stickers(10).into_iter().map(|s| s.message_id).collect();
        assert_eq!(recents, ["B", "A"]);
    }

    /// A favourite's app-state link expires for good; the copy that came in a chat is what it
    /// can be fetched through, since that one has a message behind it.
    #[test]
    fn a_favourite_finds_its_copy_from_a_chat() {
        let s = store();
        let chat_id = "5511999990003@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        sticker(&s, chat_id, "A", false, 100, "the-same-sticker");
        s.set_favorite(
            "hash",
            &Media {
                media_type: "sticker",
                direct_path: "/cdn/expired".into(),
                media_key: b"key".to_vec(),
                file_enc_sha256: b"the-same-sticker".to_vec(),
                mimetype: "image/webp".into(),
                ..Default::default()
            },
            1_700_000_000,
        );

        let (chat, message_id, _) = s.sticker_copy(b"the-same-sticker").expect("the copy in the chat");
        assert_eq!((chat.as_str(), message_id.as_str()), (chat_id, "A"));
        assert!(s.sticker_copy(b"nobody-has-this").is_none());
    }

    /// A favourite whose key is a file's hash is re-filed when a message carrying that file
    /// arrives (the star came first, or the file came back from the phone's favourites tray).
    #[test]
    fn a_sticker_message_heals_the_favourite_keyed_by_its_hash() {
        use base64::Engine as _;
        let s = store();
        let chat_id = "5511999990003@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let hash = [7u8; 32];
        let key = base64::engine::general_purpose::STANDARD.encode(hash);
        s.set_favorite(
            &key,
            &Media {
                media_type: "sticker".into(),
                mimetype: "image/webp".into(),
                ..Default::default()
            },
            100,
        );
        let fresh = Media {
            media_type: "sticker".into(),
            direct_path: "/cdn/fresh".into(),
            file_sha256: hash.to_vec(),
            mimetype: "image/webp".into(),
            ..Default::default()
        };
        // An unrelated hash heals nothing.
        let other = Media {
            media_type: "sticker".into(),
            direct_path: "/cdn/fresh".into(),
            file_sha256: [9u8; 32].to_vec(),
            mimetype: "image/webp".into(),
            ..Default::default()
        };
        assert!(s.heal_favorite_from_copy(&other).is_empty());
        // The message carrying the favourite's file re-files it under the message's details.
        assert_eq!(s.heal_favorite_from_copy(&fresh), vec![key.clone()]);
        let (media, _) = s.media(FAVORITES, &key).expect("the favourite's row");
        assert_eq!(media.direct_path, "/cdn/fresh");
        assert_eq!(media.file_sha256, hash.to_vec());
    }

    #[test]
    fn favorite_audio_heals_without_aliasing_the_chats_file() {
        use base64::Engine as _;
        let s = store();
        let chat_id = "5511999990003@s.whatsapp.net";
        s.ensure_chat(chat_id, false);
        let hash = [7u8; 32];
        let key = base64::engine::general_purpose::STANDARD.encode(hash);
        let sticker = Media {
            media_type: "sticker",
            direct_path: "/cdn/sticker".into(),
            file_sha256: hash.to_vec(),
            mimetype: "image/webp".into(),
            ..Default::default()
        };
        let sound = Media {
            media_type: "sticker_audio",
            direct_path: "/cdn/sound".into(),
            media_key: vec![3; 32],
            file_sha256: vec![4; 32],
            file_enc_sha256: vec![5; 32],
            mimetype: "audio/ogg".into(),
            seconds: 2,
            ..Default::default()
        };
        s.set_favorite(&key, &sticker, 100);
        s.insert_media(chat_id, "M1", &sticker);
        s.insert_media(chat_id, &sound_key("M1"), &sound);
        assert_eq!(
            s.sticker_audio_copy_by_file_sha256(&hash),
            Some(sound.clone())
        );

        assert_eq!(
            s.heal_favorite_audio_from_copy(&sticker, &sound),
            vec![key.clone()]
        );
        let (stored, path) = s
            .media(FAVORITES, &sound_key(&key))
            .expect("the favorite's track");
        assert_eq!(stored, sound);
        assert_eq!(
            path, "",
            "the favorite fetches its own file instead of aliasing the chat's"
        );
        assert!(s.favorites()[0].has_audio);

        let unique = format!("wafluent-audio-{}-{}", std::process::id(), key.len());
        let chat_file = std::env::temp_dir().join(format!("{unique}-chat.ogg"));
        let favorite_file = std::env::temp_dir().join(format!("{unique}-favorite.ogg"));
        std::fs::write(&chat_file, b"chat").expect("the chat fixture");
        std::fs::write(&favorite_file, b"favorite").expect("the favorite fixture");
        s.set_media_path(
            chat_id,
            &sound_key("M1"),
            chat_file.to_string_lossy().as_ref(),
        );
        s.set_media_path(
            FAVORITES,
            &sound_key(&key),
            favorite_file.to_string_lossy().as_ref(),
        );
        assert!(
            s.heal_favorite_audio_from_copy(&sticker, &sound).is_empty(),
            "a present unchanged track needs no work"
        );
        s.remove_favorite(&key);
        assert!(
            !favorite_file.exists(),
            "unstarring removes the favorite-owned track"
        );
        assert!(
            chat_file.exists(),
            "unstarring never removes the chat's track"
        );
        let _ = std::fs::remove_file(chat_file);
        let _ = std::fs::remove_file(favorite_file);
    }

    #[test]
    fn unstarring_does_not_delete_a_file_still_referenced_by_a_chat() {
        use base64::Engine as _;
        let s = store();
        let chat_id = "5511999990003@s.whatsapp.net";
        let key = base64::engine::general_purpose::STANDARD.encode([7u8; 32]);
        let sticker = Media {
            media_type: "sticker",
            direct_path: "/cdn/sticker".into(),
            file_sha256: vec![7; 32],
            mimetype: "image/webp".into(),
            ..Default::default()
        };
        s.set_favorite(&key, &sticker, 100);
        s.insert_media(chat_id, "M1", &sticker);
        let unique = format!("wafluent-shared-{}-{}", std::process::id(), key.len());
        let file = std::env::temp_dir().join(format!("{unique}.webp"));
        std::fs::write(&file, b"sticker").expect("the shared fixture");
        let path = file.to_string_lossy().into_owned();
        s.set_media_path(FAVORITES, &key, &path);
        s.set_media_path(chat_id, "M1", &path); // a panel send reused the collection's file

        s.remove_favorite(&key);

        assert!(
            file.exists(),
            "unstarring removes ownership, not the chat's last local copy"
        );
        assert_eq!(s.media(chat_id, "M1").expect("the chat row").1, path);
        assert!(s.media(FAVORITES, &key).is_none());
        let _ = std::fs::remove_file(file);
    }

    #[test]
    fn media_upsert_keeps_same_content_but_not_a_different_file() {
        let s = store();
        let key = "sticker";
        let original = Media {
            media_type: "sticker",
            direct_path: "/cdn/old".into(),
            file_sha256: vec![7; 32],
            file_enc_sha256: vec![8; 32],
            mimetype: "image/webp".into(),
            ..Default::default()
        };
        s.insert_media(FAVORITES, key, &original);
        s.set_media_path(FAVORITES, key, "/cached/old");
        let refreshed = Media {
            direct_path: "/cdn/new".into(),
            ..original.clone()
        };
        s.upsert_media(FAVORITES, key, &refreshed);
        assert_eq!(s.media(FAVORITES, key).expect("the row").1, "/cached/old");

        s.set_media_path(FAVORITES, key, crate::media::GONE);
        let retry = Media {
            direct_path: "/cdn/retry".into(),
            ..refreshed
        };
        s.upsert_media(FAVORITES, key, &retry);
        assert_eq!(
            s.media(FAVORITES, key).expect("the row").1,
            "",
            "a new path retries a missing file"
        );

        s.set_media_path(FAVORITES, key, "/cached/old");
        let different = Media {
            file_sha256: vec![9; 32],
            ..retry
        };
        s.upsert_media(FAVORITES, key, &different);
        assert_eq!(
            s.media(FAVORITES, key).expect("the row").1,
            "",
            "different plaintext invalidates the old file"
        );
    }

    #[test]
    fn sparse_sticker_metadata_preserves_the_download_and_its_file() {
        let s = store();
        let key = "sticker";
        let original = Media {
            media_type: "sticker",
            direct_path: "/cdn/original".into(),
            media_key: vec![3; 32],
            file_sha256: vec![7; 32],
            file_enc_sha256: vec![8; 32],
            file_length: 123,
            mimetype: "image/webp".into(),
            width: 512,
            height: 256,
            seconds: 2,
            waveform: vec![1, 2, 3],
            url: "https://example.invalid/original".into(),
            media_key_timestamp: 1_000,
            sticker_sent_ts: 2_000,
            animated: true,
            is_lottie: true,
            emojis: vec!["😀".into()],
            accessibility_label: "a smiling sticker".into(),
            is_avatar: true,
            is_ai_sticker: true,
            premium: 7,
            reuploaded: true,
            ..Default::default()
        };
        s.insert_media(FAVORITES, key, &original);
        s.set_media_path(FAVORITES, key, "/cached/original");

        s.upsert_media(
            FAVORITES,
            key,
            &Media {
                media_type: "sticker".into(),
                ..Default::default()
            },
        );

        let (merged, path) = s.media(FAVORITES, key).expect("the merged row");
        assert_eq!(
            merged, original,
            "empty fields mean not supplied, not erased"
        );
        assert_eq!(
            path, "/cached/original",
            "a blob hash never compares equal to a text empty string"
        );

        s.upsert_media(
            FAVORITES,
            key,
            &Media {
                media_type: "sticker".into(),
                file_sha256: vec![9; 32],
                ..Default::default()
            },
        );
        let (replaced, path) = s.media(FAVORITES, key).expect("the different file");
        assert_eq!(path, "", "a different plaintext hash invalidates the old file");
        assert!(!replaced.animated && !replaced.is_lottie && !replaced.is_avatar && !replaced.is_ai_sticker);
        assert!(replaced.emojis.is_empty() && replaced.accessibility_label.is_empty());
        assert_eq!(replaced.premium, 0, "metadata belongs to the new hash, not the old file");
    }

    /// One person has two addresses (a number and a LID) and a name is kept under whichever
    /// was to hand, so a name is found from either.
    #[test]
    fn a_name_is_found_through_either_address() {
        let s = store();
        s.add_alias("100000000000001@lid", "5511999990001@s.whatsapp.net");
        s.set_push_name("100000000000001@lid", "Maya", PushNameSource::Live, 10);
        assert_eq!(s.person_name("5511999990001@s.whatsapp.net", ""), "Maya");

        s.add_alias("5511999990002@s.whatsapp.net", "100000000000002@lid");
        s.set_push_name("5511999990002@s.whatsapp.net", "Jonas", PushNameSource::Live, 10);
        assert_eq!(s.person_name("100000000000002@lid", ""), "Jonas");
    }

    /// Your address book wins over both their own name and their number, and a contact's
    /// name is never marked.
    #[test]
    fn a_saved_name_wins_and_is_not_marked() {
        let s = store();
        let jid = "5511999990003@s.whatsapp.net";
        s.upsert_chat(&chat(jid, "", false));
        s.set_push_name(jid, "maya.xx", PushNameSource::Live, 10);
        assert_eq!(s.person_label(jid, ""), "~maya.xx");

        s.set_full_name(jid, "Maya - Work", FullNameSource::AppState, 20);
        assert_eq!(s.person_name(jid, ""), "Maya - Work");
        assert_eq!(s.person_label(jid, ""), "Maya - Work");
        assert!(s.is_saved(jid));
    }

    #[test]
    fn contact_forms_share_one_normalized_identity() {
        let s = store();
        let pn = "5511999990100@s.whatsapp.net";
        let cus = "5511999990100@c.us";
        let lid = "100000000000100@lid";
        s.add_alias(cus, lid);
        assert_eq!(s.canonical(cus), s.canonical(pn));
        assert_eq!(s.canonical(lid), s.canonical(pn));

        s.set_full_name(cus, "André", FullNameSource::AppState, 10);
        assert_eq!(s.person_name(pn, ""), "André");
        assert_eq!(s.person_name(lid, ""), "André");
        assert_eq!(s.phone_jid(lid).as_deref(), Some(pn));
        assert_eq!(s.contact_number_jids(), vec![pn.to_string()]);
    }

    #[test]
    fn name_fallback_walks_chains_and_cycles_deterministically() {
        let s = store();
        let a = "100000000000101@lid";
        let b = "100000000000102@lid";
        let pn = "5511999990101@s.whatsapp.net";
        s.db
            .execute(
                "INSERT INTO aliases(alt, chat_id) VALUES(?1, ?2), (?3, ?4)",
                params![a, b, b, pn],
            )
            .expect("the legacy chain");
        s.set_push_name(a, "Maya", PushNameSource::Live, 10);
        assert_eq!(s.person_name(pn, ""), "Maya");
        assert_eq!(s.person_name(b, ""), "Maya");

        // Equal metadata is resolved by value and then address, not by SQL or HashMap order.
        s.set_full_name(a, "Zulu", FullNameSource::AppState, 10);
        s.set_full_name(pn, "Alpha", FullNameSource::AppState, 10);
        assert_eq!(s.person_name(a, ""), "Zulu");
        assert_eq!(s.person_name(b, ""), "Zulu");
        assert_eq!(s.person_name(pn, ""), "Zulu");

        s.db
            .execute("INSERT INTO aliases(alt, chat_id) VALUES(?1, ?2)", params![pn, a])
            .expect("the legacy cycle");
        assert_eq!(s.canonical(a), s.canonical(pn));
        assert_eq!(s.person_name(a, ""), "Zulu");
        assert_eq!(s.person_name(pn, ""), "Zulu");
    }

    #[test]
    fn chat_and_contact_dtos_follow_component_removal() {
        let s = store();
        let lid = "100000000000103@lid";
        let pn = "5511999990103@s.whatsapp.net";
        s.ensure_chat(lid, false);
        s.insert_message(lid, &message("M1", lid, 1));
        s.add_alias(lid, pn);
        s.set_full_name(lid, "Saved", FullNameSource::AppState, 10);
        s.set_full_name(pn, "Older alias", FullNameSource::AppState, 5);
        s.set_push_name(lid, "Old", PushNameSource::Live, 10);
        s.set_push_name(pn, "New", PushNameSource::Live, 20);

        // Full and push states are independent: the saved name wins display, while the DTO still
        // carries the newest pushname from the other address for the UI's contact form.
        let dto = s.chat(lid).expect("the chat DTO");
        assert_eq!(dto.name, "Saved");
        assert!(dto.saved);
        assert_eq!(dto.push_name.as_deref(), Some("New"));
        let contacts = s.contacts();
        assert_eq!(contacts.len(), 1, "two aliases are one contact");
        assert_eq!(contacts[0].name, "Saved");

        assert_eq!(s.remove_full_name(lid, 30), 2, "both alternates are tombstoned");
        let dto = s.chat(lid).expect("the removed chat DTO");
        assert_eq!(dto.name, "New");
        assert!(!dto.saved);
        assert_eq!(dto.push_name.as_deref(), Some("New"));
        assert_eq!(s.person_label(pn, ""), "~New");
        assert!(s.contacts().is_empty());
        let remaining: i64 = s.db.query_row("SELECT COUNT(*) FROM names WHERE full_name != ''", [], |r| r.get(0)).unwrap();
        assert_eq!(remaining, 0, "no alternate keeps the deleted full name");

        s.set_full_name(pn, "Older alias", FullNameSource::AppState, 5);
        assert!(s.contacts().is_empty(), "an old replay cannot resurrect the removal");
        assert_eq!(s.chat(lid).expect("the chat DTO").name, "New");
    }

    #[test]
    fn old_history_cannot_overwrite_newer_pushname_or_tombstone() {
        let s = store();
        let jid = "5511999990104@s.whatsapp.net";
        s.set_push_name(jid, "New", PushNameSource::Live, 200);
        s.set_push_name(jid, "Old", PushNameSource::History, 100);
        s.set_push_name(jid, "Untimed", PushNameSource::History, 0);
        assert_eq!(s.person_name(jid, ""), "New");

        s.set_push_name(jid, "History", PushNameSource::History, 300);
        s.set_push_name(jid, "Live", PushNameSource::Live, 300);
        assert_eq!(s.person_name(jid, ""), "Live", "live wins an equal-time source tie");

        s.set_push_name(jid, "", PushNameSource::Live, 400);
        assert_eq!(s.person_name(jid, "Cached old name"), format_phone("5511999990104"));
        s.set_push_name(jid, "Old live", PushNameSource::Live, 350);
        assert_eq!(s.person_name(jid, "Cached old name"), format_phone("5511999990104"));
        s.set_push_name(jid, "Latest", PushNameSource::Live, 500);
        assert_eq!(s.person_name(jid, ""), "Latest");
    }

    #[test]
    fn equal_time_full_name_uses_source_then_an_empty_tombstone() {
        let s = store();
        let jid = "100000000000105@lid";
        s.set_full_name(jid, "Phone", FullNameSource::AppState, 100);
        s.set_full_name(jid, "Local", FullNameSource::Local, 100);
        assert_eq!(s.person_name(jid, ""), "Local");
        s.set_full_name(jid, "", FullNameSource::AppState, 100);
        assert_eq!(s.person_name(jid, ""), "Local", "a lower-priority clear cannot erase local");
        s.set_full_name(jid, "", FullNameSource::Local, 100);
        assert!(!s.is_saved(jid), "an equal-time empty state wins as a tombstone");
        assert_eq!(s.person_name(jid, ""), pretty_jid(jid));
        s.set_full_name(jid, "Late replay", FullNameSource::AppState, 99);
        assert!(!s.is_saved(jid));
        s.set_full_name(jid, "Local", FullNameSource::Local, 200);
        assert!(s.is_saved(jid));
        assert_eq!(s.remove_full_name(jid, 200), 1);
        assert!(!s.is_saved(jid), "removal outranks local at the same timestamp");
    }

    #[test]
    fn untimed_full_sync_removal_does_not_erase_a_timed_name() {
        let s = store();
        let jid = "5511999990106@s.whatsapp.net";
        s.set_full_name(jid, "Timed name", FullNameSource::AppStateLive, 100);

        s.remove_full_name(jid, 0);
        assert!(s.is_saved(jid));
        assert_eq!(s.person_name(jid, ""), "Timed name");

        s.remove_full_name(jid, 200);
        assert!(!s.is_saved(jid));
        assert_ne!(s.person_name(jid, ""), "Timed name");
    }

    /// "+55∙∙∙∙∙∙∙∙18" is WhatsApp hiding a number, not a name: the saved name shows instead.
    #[test]
    fn a_masked_number_never_names_a_chat() {
        let s = store();
        assert!(is_masked_number("+55\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}18"));
        assert!(!is_masked_number("+5511999990004"));

        // A contact: your address-book name, not the mask WhatsApp sent.
        let jid = "100000000000004@lid";
        s.upsert_chat(&chat(jid, "+55\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}18", false));
        s.insert_message(jid, &message("A", jid, 1));
        s.set_full_name(jid, "Lucas - IASD", FullNameSource::AppState, 10);
        assert_eq!(s.chats()[0].name, "Lucas - IASD");

        // Someone you haven't saved: the name they chose.
        let stranger = "100000000000006@lid";
        s.upsert_chat(&chat(stranger, "+55\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}22", false));
        s.set_push_name(stranger, "Maya", PushNameSource::Live, 10);
        s.insert_message(stranger, &message("B", stranger, 2));
        assert_eq!(s.chat(stranger).map(|c| c.name), Some("Maya".to_string()));

        // Nobody we know anything about: the number stays hidden, as WhatsApp shows it.
        let unknown = "100000000000007@lid";
        s.upsert_chat(&chat(unknown, "+55\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}33", false));
        s.insert_message(unknown, &message("C", unknown, 3));
        assert_eq!(s.chat(unknown).map(|c| c.name), Some("+55\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}\u{2219}33".to_string()));
    }

    /// A group bubble carries its sender's picture, under whichever address it was cached;
    /// a 1:1 chat has one picture in its header and none beside the bubbles.
    #[test]
    fn a_group_message_carries_its_senders_picture() {
        let s = store();
        let group = "120363070161649448@g.us";
        s.ensure_chat(group, true);
        // Known here by their LID, pictured under their number.
        s.add_alias("100000000000008@lid", "5511999990008@s.whatsapp.net");
        s.set_avatar("5511999990008@s.whatsapp.net", "pic", "/pictures/maya.jpg", 1);
        s.insert_message(group, &message("A", "100000000000008@lid", 1));
        assert_eq!(s.messages(group, 10)[0].avatar.as_deref(), Some("/pictures/maya.jpg"));

        let jid = "5511999990009@s.whatsapp.net";
        s.set_avatar(jid, "pic", "/pictures/maya.jpg", 1);
        s.insert_message(jid, &message("B", "", 2));
        assert_eq!(s.messages(jid, 10)[0].avatar, None);
    }

    /// Someone in a group you haven't saved is marked "~Name" where they speak and in the
    /// chat list, instead of showing their number.
    #[test]
    fn a_group_member_you_havent_saved_is_marked() {
        let s = store();
        let group = "120363070161649448@g.us";
        s.ensure_chat(group, true);
        s.add_alias("100000000000005@lid", "5511999990005@s.whatsapp.net");
        s.set_push_name("5511999990005@s.whatsapp.net", "Maya Alves", PushNameSource::Live, 10);
        s.insert_message(group, &message("B", "100000000000005@lid", 2));

        let chats = s.chats();
        assert_eq!(chats[0].last_sender.as_deref(), Some("~Maya"));
        assert_eq!(s.messages(group, 10)[0].sender_name, "~Maya Alves");
    }

    /// An alias points at the chat that exists, whichever of the two addresses holds it: the
    /// half with a chat keeps its id and the other becomes its alias, so canonical() and
    /// chat_jids() never name a chat that isn't there.
    #[test]
    fn an_alias_points_at_the_chat_that_exists_in_either_direction() {
        let pn = "5511999990040@s.whatsapp.net";
        let lid = "100000000000040@lid";

        // Only the chat_id side has a chat: the alias is written as given.
        let s = store();
        s.ensure_chat(pn, false);
        s.insert_message(pn, &message("A", pn, 1));
        s.add_alias(lid, pn);
        assert_eq!(s.canonical(lid), pn);
        assert_eq!(s.canonical(pn), pn);
        assert_eq!(s.chat_jids(pn), vec![pn.to_string(), lid.to_string()]);
        assert_eq!(s.message(pn, "A").map(|m| m.id), Some("A".to_string()));

        // Only the alt side has a chat: the direction swaps and the existing chat survives.
        let s = store();
        s.ensure_chat(lid, false);
        s.insert_message(lid, &message("B", lid, 2));
        s.add_alias(lid, pn);
        assert_eq!(s.canonical(lid), lid, "the existing chat keeps its id");
        assert_eq!(s.canonical(pn), lid, "the absent side resolves to the survivor");
        assert_eq!(s.chat_jids(lid), vec![lid.to_string(), pn.to_string()]);
        assert_eq!(s.message(lid, "B").map(|m| m.id), Some("B".to_string()));
        assert!(s.chat(pn).is_none(), "no chat appears for the side that had none");

        // Both sides have a chat: they merge into the chat_id side, as before.
        let s = store();
        s.ensure_chat(pn, false);
        s.ensure_chat(lid, false);
        s.insert_message(pn, &message("A", pn, 1));
        s.insert_message(lid, &message("B", lid, 2));
        s.add_alias(lid, pn);
        assert_eq!(s.canonical(lid), pn);
        assert!(s.chat(lid).is_none(), "the merged half is gone");
        assert_eq!(s.message(pn, "A").map(|m| m.id), Some("A".to_string()));
        assert_eq!(s.message(pn, "B").map(|m| m.id), Some("B".to_string()), "the messages moved across");

        // Neither side has a chat yet: the mapping is kept for when the chat arrives.
        let s = store();
        s.add_alias(lid, pn);
        assert_eq!(s.canonical(lid), pn);
        assert_eq!(s.chat_jids(pn), vec![pn.to_string(), lid.to_string()]);
    }

    /// Regression: the alias used to be written before the merge, so when `alt` held the chat
    /// and `chat_id` did not, merge_chat returned early and the alias named an absent chat —
    /// canonical() resolved to a chat that isn't there, orphaning the existing chat's messages
    /// and pins behind it. The survivor is now chosen before anything is written.
    #[test]
    fn an_alias_never_points_at_a_chat_that_is_not_there() {
        let s = store();
        let lid = "100000000000041@lid";
        let pn = "5511999990041@s.whatsapp.net";
        s.ensure_chat(lid, false);
        s.insert_message(lid, &message("P1", lid, 123));
        assert!(apply_test_pin(&s, lid, "P1", "E1", true, Some(604_800), unix_now() * 1000));
        s.add_alias(lid, pn);

        assert_eq!(s.canonical(lid), lid, "the chat that exists keeps its id");
        assert_eq!(s.canonical(pn), lid, "the address without a chat resolves to the survivor");
        assert_eq!(s.chat_jids(lid), vec![lid.to_string(), pn.to_string()]);
        assert!(s.chat(pn).is_none(), "no chat is invented for the absent side");
        assert_eq!(s.message(lid, "P1").map(|m| m.id), Some("P1".to_string()), "the messages stay under the survivor");
        assert_eq!(s.message(pn, "P1").map(|m| m.id), None, "nothing is filed under the absent chat");
        assert_eq!(pin_row(&s, lid, "P1").0, 1, "the pin stays under the survivor");
        assert_eq!(s.pins(lid).len(), 1);
        let dangling: i64 = s
            .db
            .query_row(
                "SELECT COUNT(*) FROM aliases a WHERE NOT EXISTS (SELECT 1 FROM chats c WHERE c.id = a.chat_id)",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert_eq!(dangling, 0, "no alias names a chat that isn't there");
    }

    /// A history chunk that fails halfway must leave nothing behind: the closure's writes roll
    /// back instead of committing, and its error is handed back to the caller.
    #[test]
    fn a_failed_batch_rolls_back_every_write() {
        let s = store();
        let chat_id = "5511999990042@s.whatsapp.net";
        let result: Result<(), String> = s.batch(|s| {
            s.ensure_chat(chat_id, false);
            s.insert_message(chat_id, &message("A", chat_id, 1));
            Err("the chunk failed".to_string())
        });
        assert_eq!(result, Err("the chunk failed".to_string()));
        assert!(s.chat(chat_id).is_none(), "the chat the closure wrote is gone");
        let count: i64 = s.db.query_row("SELECT COUNT(*) FROM messages WHERE chat_id = ?1", [chat_id], |r| r.get(0)).unwrap();
        assert_eq!(count, 0, "the messages the closure wrote are gone");

        // A closure that succeeds still commits and hands its value back.
        let out = s.batch(|s| {
            s.ensure_chat(chat_id, false);
            s.insert_message(chat_id, &message("B", chat_id, 2));
            Ok(7)
        });
        assert_eq!(out.expect("the batch commits"), 7);
        assert!(s.chat(chat_id).is_some());
        assert_eq!(s.message(chat_id, "B").map(|m| m.id), Some("B".to_string()));
    }

    /// A batch that cannot begin says so and never runs the closure, instead of running it
    /// outside any transaction.
    #[test]
    fn a_batch_that_cannot_begin_propagates_the_error() {
        let s = store();
        s.db.execute_batch("BEGIN").expect("the outer transaction");
        let ran = std::cell::Cell::new(false);
        let result: Result<(), String> = s.batch(|_| {
            ran.set(true);
            Ok(())
        });
        assert!(result.is_err(), "a BEGIN inside a transaction fails: {result:?}");
        assert!(!ran.get(), "the closure never runs when the begin fails");
        s.db.execute_batch("ROLLBACK").expect("the outer rollback");
    }

    /// Writing both directions used to close a cycle (P->L and L->P) that a one-level
    /// canonical() could not escape; the reverse link is now recognized as redundant.
    #[test]
    fn two_way_aliases_never_form_a_cycle() {
        let s = store();
        let pn = "5511999990044@s.whatsapp.net";
        let lid = "100000000000044@lid";
        s.add_alias(pn, lid);
        s.add_alias(lid, pn);
        assert_eq!(s.canonical(pn), s.canonical(lid), "both directions resolve to one root");
        let pairs: Vec<(String, String)> = s
            .db
            .prepare("SELECT alt, chat_id FROM aliases")
            .and_then(|mut stmt| stmt.query_map([], |r| Ok((r.get(0)?, r.get(1)?))).map(|rows| rows.flatten().collect()))
            .unwrap_or_default();
        assert_eq!(pairs.len(), 1, "the reverse link was redundant, not a cycle: {pairs:?}");

        // A cycle an older build wrote still resolves, deterministically, to one id.
        let s = store();
        let a = "100000000000045@lid";
        let b = "5511999990045@s.whatsapp.net";
        s.db.execute("INSERT INTO aliases(alt, chat_id) VALUES(?1, ?2), (?2, ?1)", [a, b]).expect("the legacy cycle");
        let expected = a.min(b).to_string();
        assert_eq!(s.canonical(a), expected, "the cycle breaks at its smallest member");
        assert_eq!(s.canonical(b), expected, "the same id from the other side");
    }

    /// Linking two roots flattens everything that pointed at the absorbed one, so no chain
    /// (A->B->C) is left for canonical() to walk.
    #[test]
    fn linking_roots_flattens_the_chain() {
        let s = store();
        let a = "100000000000046@lid";
        let b = "5511999990046@s.whatsapp.net";
        let c = "100000000000047@lid";
        s.add_alias(a, b);
        s.add_alias(b, c);
        assert_eq!(s.canonical(a), c, "a points at the root directly, not through b");
        assert_eq!(s.canonical(b), c);
        let mut jids = s.chat_jids(c);
        jids.sort();
        let mut expected = vec![a.to_string(), b.to_string(), c.to_string()];
        expected.sort();
        assert_eq!(jids, expected);
        let chained: i64 = s
            .db
            .query_row(
                "SELECT COUNT(*) FROM aliases a WHERE EXISTS (SELECT 1 FROM aliases b WHERE b.alt = a.chat_id)",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert_eq!(chained, 0, "no alias targets another alias");
    }

    /// The same message id stored under both addresses with different content used to be
    /// resolved by UPDATE OR IGNORE + delete, silently dropping one side. The merge — and the
    /// alias write that would trigger it — is now aborted with everything left intact.
    #[test]
    fn different_messages_sharing_an_id_abort_the_merge() {
        let s = store();
        let pn = "5511999990048@s.whatsapp.net";
        let lid = "100000000000048@lid";
        s.ensure_chat(pn, false);
        s.ensure_chat(lid, false);
        let mut under_pn = message("M1", pn, 1);
        under_pn.text = "written under the number".into();
        let mut under_lid = message("M1", lid, 1);
        under_lid.text = "written under the LID".into();
        s.insert_message(pn, &under_pn);
        s.insert_message(lid, &under_lid);

        s.add_alias(lid, pn);

        assert!(s.chat(pn).is_some() && s.chat(lid).is_some(), "neither chat is deleted");
        assert_eq!(s.message(pn, "M1").map(|m| m.text), Some("written under the number".to_string()));
        assert_eq!(s.message(lid, "M1").map(|m| m.text), Some("written under the LID".to_string()), "neither message is lost");
        assert_eq!(s.canonical(lid), lid, "no alias was written");
        assert_eq!(s.canonical(pn), pn);
    }

    /// Identical duplicates are not a conflict — including the same message spelled in each
    /// address form's own sender — so the merge still happens and keeps one copy.
    #[test]
    fn identical_duplicates_still_merge() {
        let s = store();
        let pn = "5511999990049@s.whatsapp.net";
        let lid = "100000000000049@lid";
        s.ensure_chat(pn, false);
        s.ensure_chat(lid, false);
        let mut under_pn = message("M1", pn, 1);
        under_pn.text = "same words".into();
        let mut under_lid = message("M1", lid, 1);
        under_lid.text = "same words".into();
        s.insert_message(pn, &under_pn);
        s.insert_message(lid, &under_lid);

        s.add_alias(lid, pn);

        assert!(s.chat(lid).is_none(), "the duplicate half merged away");
        assert_eq!(s.canonical(lid), pn);
        assert_eq!(s.message(pn, "M1").map(|m| m.text), Some("same words".to_string()));
    }

    /// An alias written before either chat existed, followed by a chat created under the
    /// alias, used to leave canonical() naming a chat that isn't there; the next alias write
    /// re-roots the group at the address that has the chat, without forming a cycle.
    #[test]
    fn a_chat_created_under_an_alias_re_roots_the_group() {
        let s = store();
        let pn = "5511999990050@s.whatsapp.net";
        let lid = "100000000000050@lid";
        s.add_alias(pn, lid);
        s.ensure_chat(pn, false);
        s.insert_message(pn, &message("M1", pn, 1));

        s.add_alias(pn, lid);

        assert_eq!(s.canonical(pn), pn, "the address with the chat is the root now");
        assert_eq!(s.canonical(lid), pn);
        assert_eq!(s.chat_jids(pn), vec![pn.to_string(), lid.to_string()]);
        assert!(s.chat(lid).is_none());
        assert_eq!(s.message(pn, "M1").map(|m| m.id), Some("M1".to_string()), "the chat and its messages are intact");
    }

    /// A write that fails inside a batch cannot hand its error back through the closure's
    /// signature, so it is remembered and fails the whole chunk instead of committing it
    /// half-done.
    #[test]
    fn a_failed_write_inside_a_batch_rolls_back_and_reports() {
        let s = store();
        let chat_id = "5511999990051@s.whatsapp.net";
        s.db.execute_batch("DROP TABLE aliases").expect("drop the aliases table");
        let result: Result<(), String> = s.batch(|s| {
            s.ensure_chat(chat_id, false);
            s.add_alias("100000000000051@lid", chat_id);
            Ok(())
        });
        assert!(result.is_err(), "the failed alias write is reported: {result:?}");
        assert!(s.chat(chat_id).is_none(), "the whole chunk rolled back");
    }

    /// In a group the sender is part of a message's full key: the same id under two
    /// participants is two different messages, so the merge must abort. The 1:1 exception
    /// for address-form senders does not apply there.
    #[test]
    fn a_group_message_with_another_sender_aborts_the_merge() {
        let s = store();
        let g1 = "120363000000000060@g.us";
        let g2 = "120363000000000061@g.us";
        s.ensure_chat(g1, true);
        s.ensure_chat(g2, true);
        let mut first = message("M1", "100000000000060@lid", 1);
        first.text = "same words".into();
        let mut second = message("M1", "100000000000061@lid", 1);
        second.text = "same words".into();
        s.insert_message(g1, &first);
        s.insert_message(g2, &second);

        s.add_alias(g2, g1);

        assert!(s.chat(g1).is_some() && s.chat(g2).is_some(), "neither group is deleted");
        assert_eq!(s.message(g1, "M1").map(|m| m.sender), Some("100000000000060@lid".to_string()));
        assert_eq!(s.message(g2, "M1").map(|m| m.sender), Some("100000000000061@lid".to_string()), "both participants' messages survive");
        assert_eq!(s.canonical(g2), g2, "no alias was written");

        // The same pair with one sender and identical content: no conflict, merge proceeds.
        let s = store();
        s.ensure_chat(g1, true);
        s.ensure_chat(g2, true);
        let m = message("M1", "100000000000060@lid", 1);
        s.insert_message(g1, &m);
        s.insert_message(g2, &m);
        s.add_alias(g2, g1);
        assert!(s.chat(g2).is_none(), "identical rows still merge in a group");
        assert_eq!(s.canonical(g2), g1);
    }

    /// A dependent row sharing its primary key under both chats used to be resolved by
    /// UPDATE OR IGNORE + delete, silently dropping the source's row. Any shared key now
    /// aborts the merge — even an identical row, until per-table winner rules exist.
    #[test]
    fn a_shared_dependent_key_aborts_the_merge() {
        let pn = "5511999990052@s.whatsapp.net";
        let lid = "100000000000052@lid";

        // The same message id under both addresses, each with its own attachment row.
        let s = store();
        for chat in [pn, lid] {
            s.ensure_chat(chat, false);
            s.insert_message(chat, &message("M3", chat, 3));
            s.insert_media(
                chat,
                "M3",
                &Media {
                    media_type: "image",
                    direct_path: format!("/cdn/{chat}"),
                    file_sha256: b"hash".to_vec(),
                    file_enc_sha256: b"hash".to_vec(),
                    mimetype: "image/jpeg".into(),
                    ..Default::default()
                },
            );
        }
        s.add_alias(lid, pn);
        assert!(s.chat(pn).is_some() && s.chat(lid).is_some(), "neither chat is deleted");
        assert_eq!(s.canonical(lid), lid, "no alias was written");
        let media: i64 = s.db.query_row("SELECT COUNT(*) FROM media WHERE message_id = 'M3'", [], |r| r.get(0)).unwrap();
        assert_eq!(media, 2, "both attachment rows survive");
        assert!(s.message(pn, "M3").is_some() && s.message(lid, "M3").is_some(), "both messages survive");

        // A receipt sharing (message, user) under both aborts too — receipts are preflighted now.
        let s = store();
        for chat in [pn, lid] {
            s.ensure_chat(chat, false);
            s.insert_message(chat, &message("M3", chat, 3));
            s.db.execute("INSERT INTO receipts(chat_id, message_id, user, status, ts) VALUES(?1, 'M3', 'u1', 2, 1)", [chat]).expect("the receipt");
        }
        s.add_alias(lid, pn);
        assert!(s.chat(pn).is_some() && s.chat(lid).is_some(), "neither chat is deleted");
        assert_eq!(s.canonical(lid), lid, "no alias was written");
        let receipts: i64 = s.db.query_row("SELECT COUNT(*) FROM receipts WHERE message_id = 'M3'", [], |r| r.get(0)).unwrap();
        assert_eq!(receipts, 2, "both receipt rows survive");
    }

    /// With no shared key there is nothing to lose: dependent rows — receipts included — move
    /// with the merge instead of being left behind.
    #[test]
    fn dependent_rows_move_when_no_key_is_shared() {
        let s = store();
        let pn = "5511999990053@s.whatsapp.net";
        let lid = "100000000000053@lid";
        s.ensure_chat(pn, false);
        s.ensure_chat(lid, false);
        s.insert_message(pn, &message("M1", pn, 1));
        s.insert_message(lid, &message("M2", lid, 2));
        s.insert_media(
            lid,
            "M2",
            &Media {
                media_type: "image",
                direct_path: "/cdn/m2".into(),
                file_sha256: b"hash".to_vec(),
                file_enc_sha256: b"hash".to_vec(),
                mimetype: "image/jpeg".into(),
                ..Default::default()
            },
        );
        s.db.execute("INSERT INTO receipts(chat_id, message_id, user, status, ts) VALUES(?1, 'M2', 'u1', 3, 1)", [lid]).expect("the receipt");

        s.add_alias(lid, pn);

        assert!(s.chat(lid).is_none(), "the merge happened");
        assert_eq!(s.canonical(lid), pn);
        let media: i64 = s.db.query_row("SELECT COUNT(*) FROM media WHERE chat_id = ?1 AND message_id = 'M2'", [pn], |r| r.get(0)).unwrap();
        assert_eq!(media, 1, "the attachment moved");
        let receipts: i64 = s.db.query_row("SELECT COUNT(*) FROM receipts WHERE chat_id = ?1 AND message_id = 'M2'", [pn], |r| r.get(0)).unwrap();
        assert_eq!(receipts, 1, "the receipt moved too");
        let orphaned: i64 = s.db.query_row("SELECT COUNT(*) FROM receipts WHERE chat_id = ?1", [lid], |r| r.get(0)).unwrap();
        assert_eq!(orphaned, 0, "nothing was left behind");
    }

    /// A name write that fails inside a batch is remembered too, so the chunk cannot commit
    /// with the name missing.
    #[test]
    fn a_failed_name_write_inside_a_batch_rolls_back() {
        let s = store();
        let chat_id = "5511999990054@s.whatsapp.net";
        s.db.execute_batch("DROP TABLE names").expect("drop the names table");
        let result: Result<(), String> = s.batch(|s| {
            s.ensure_chat(chat_id, false);
            s.set_push_name("100000000000054@lid", "Maya", PushNameSource::Live, 1);
            Ok(())
        });
        assert!(result.is_err(), "the failed name write is reported: {result:?}");
        assert!(s.chat(chat_id).is_none(), "the whole chunk rolled back");
    }
}
