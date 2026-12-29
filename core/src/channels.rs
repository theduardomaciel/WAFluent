//! Channels (WhatsApp's newsletters): the ones you follow, ones to find, and their posts.
//!
//! A channel isn't a chat (it has no row in `chats`), but its posts are kept in the message
//! table under its id, so the app shows them with the same bubbles and their pictures and
//! videos download through the same queue (they aren't encrypted: media.rs). What a post has
//! that a message doesn't, its server id and its reaction counts, rides in its extras as
//! {channel: {serverId, reactions: [[emoji, count]…]}}.
//!
//! WhatsApp answers the lists through its GraphQL door (`mex`). Two things the library's own
//! calls get wrong against the live service are done here instead: the followed list must
//! name both of its switches, and the directory must be asked with a country.

use std::sync::Arc;

use log::{info, warn};
use serde_json::{Value, json};
use whatsapp_rust::NewsletterMessage;
use whatsapp_rust::prelude::*;
use whatsapp_rust::wacore::types::message::EditAttribute;
use whatsapp_rust::wacore::iq::mex_operations::{
    fetch_all_newsletters_metadata as followed, fetch_newsletter_directory_list as directory, fetch_newsletter_directory_search_results as find,
};

use crate::protocol::{ChannelDto, Event as Out};
use crate::store::{self, StoredMessage};
use crate::{Ctx, extract};

/// The setting behind a channel's bell: whether its posts notify you (ON: they don't). WhatsApp
/// has it on for a channel until you turn it off.
const MUTE: &str = "MUTE_ADMIN_ACTIVITY";

/// Posts fetched at a time.
const PAGE: u32 = 30;

pub(crate) fn is_channel(id: &str) -> bool {
    id.ends_with("@newsletter")
}

/// The Channels page's lists: what's kept at once, then what WhatsApp says now.
pub(crate) fn load(ctx: &Ctx, client: &Arc<Client>) {
    let kept = ctx.db().channels();
    if !kept.is_empty() {
        ctx.send(Out::Channels { followed: kept, suggested: Vec::new(), fresh: false });
    }
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move {
        let mut variables = followed::Variables::default();
        variables.fetch_status_metadata = Some(false);
        variables.fetch_wamo_sub = Some(false);
        let request = whatsapp_rust::mex_operation!(followed).request(variables);
        let mine = match client.mex().execute(request).await {
            Ok(answer) => answer.data.map(|d| d["xwa2_newsletter_subscribed"].as_array().cloned().unwrap_or_default()).unwrap_or_default(),
            Err(e) => {
                warn!("channels: the followed list failed: {e:?}");
                crate::toast(&ctx, false, "toast.channelsCouldNotLoad", &[]);
                return;
            }
        };
        let mut list = Vec::new();
        if let Some(first) = mine.first() {
            info!("channels: {} followed, as WhatsApp lists them", mine.len());
            let _ = first;
        }
        for value in &mine {
            let Some(mut channel) = parse(&ctx, value, true).await else { continue };
            // The followed list leaves the follower count out: the channel is asked for it.
            if channel.followers == 0 {
                channel.followers = match followers(&client, &channel.id).await {
                    Some(count) => count,
                    None => ctx.db().channel(&channel.id).map_or(0, |kept| kept.followers),
                };
            }
            // Its newest posts: the line under its name, and how many are new since you looked.
            if let Ok(jid) = channel.id.parse::<Jid>()
                && let Ok(posts) = fetch(&client, &jid, 10, None).await
            {
                let db = ctx.db();
                let seen = db.channel_seen(&channel.id);
                for post in &posts {
                    keep(&db, &channel.id, post);
                }
                channel.unread = posts.iter().filter(|p| p.timestamp as i64 > seen && p.message.is_some()).count() as u32;
                refresh_preview(&db, &mut channel);
            }
            list.push(channel);
        }
        list.sort_by_key(|c| std::cmp::Reverse(c.last_ts));
        ctx.db().set_channels(&list);
        info!("channels: {} followed", list.len());
        ctx.send(Out::Channels { followed: list.clone(), suggested: Vec::new(), fresh: true });

        // Ones to follow, from WhatsApp's directory for your country.
        let variables = json!({ "fetch_status_metadata": false, "input": { "limit": 12, "view": "RECOMMENDED", "filters": { "country_codes": [country(&client)] } } });
        match client.mex().execute(whatsapp_rust::mex_operation!(directory).raw_request(variables)).await {
            Ok(answer) => {
                let found = answer.data.map(|d| d["xwa2_newsletters_directory_list"]["result"].as_array().cloned().unwrap_or_default()).unwrap_or_default();
                let mut suggested = Vec::new();
                for value in found.iter().filter(|v| !list.iter().any(|c| Some(c.id.as_str()) == v["id"].as_str())).take(8) {
                    suggested.extend(parse(&ctx, value, false).await);
                }
                info!("channels: {} suggested", suggested.len());
                ctx.send(Out::Channels { followed: list, suggested, fresh: true });
            }
            Err(e) => warn!("channels: the directory failed: {e:?}"),
        }
    });
}

/// The line under a channel's name, in the same structured shape an ordinary chat row carries.
fn refresh_preview(db: &store::Store, channel: &mut ChannelDto) {
    if let Some((ts, preview)) = db.channel_preview(&channel.id) {
        channel.last_ts = ts;
        channel.preview = preview;
    }
}

/// A newest-page read also brings its kept row up to date, without replacing the followed list.
fn refresh_open_channel(db: &store::Store, chat_id: &str) -> Option<ChannelDto> {
    let mut channel = db.channel(chat_id)?;
    refresh_preview(db, &mut channel);
    channel.unread = 0;
    db.update_channel(&channel);
    Some(channel)
}

/// Publish the row refreshed by a newest-page read; `fresh: false` keeps the current suggestions.
fn publish_open_channel(ctx: &Ctx, chat_id: &str) {
    let followed = {
        let db = ctx.db();
        if refresh_open_channel(&db, chat_id).is_none() {
            return;
        }
        db.channels()
    };
    ctx.send(Out::Channels { followed, suggested: Vec::new(), fresh: false });
}

/// Channels whose name matches (the page's search box).
pub(crate) fn search(ctx: &Ctx, client: &Arc<Client>, query: String) {
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move {
        let variables = json!({ "fetch_status_metadata": false, "input": { "limit": 20, "search_text": query } });
        let mut results = Vec::new();
        match client.mex().execute(whatsapp_rust::mex_operation!(find).raw_request(variables)).await {
            Ok(answer) => {
                let found = answer.data.map(|d| d["xwa2_newsletters_directory_search"]["result"].as_array().cloned().unwrap_or_default()).unwrap_or_default();
                let mine: Vec<String> = ctx.db().channels().into_iter().map(|c| c.id).collect();
                for value in &found {
                    let is_mine = value["id"].as_str().is_some_and(|id| mine.iter().any(|m| m == id));
                    results.extend(parse(&ctx, value, is_mine).await);
                }
            }
            Err(e) => warn!("channels: search failed: {e:?}"),
        }
        ctx.send(Out::ChannelSearch { query, results });
    });
}

/// How many follow a channel (the one-channel query, with every switch named: WhatsApp rejects it otherwise).
async fn followers(client: &Client, id: &str) -> Option<u64> {
    use whatsapp_rust::wacore::iq::mex_operations::fetch_newsletter as one;
    let variables = json!({
        "fetch_creation_time": false, "fetch_full_image": false, "fetch_pinned_messages": false, "fetch_status_metadata": false,
        "fetch_viewer_metadata": false, "fetch_wamo_sub": false,
        "input": { "key": id, "type": "JID", "view_role": "GUEST" },
    });
    match client.mex().execute(whatsapp_rust::mex_operation!(one).raw_request(variables)).await {
        Ok(answer) => {
            let count = &answer.data?["xwa2_newsletter"]["thread_metadata"]["subscribers_count"];
            count.as_u64().or_else(|| count.as_str().and_then(|s| s.parse().ok()))
        }
        Err(e) => {
            warn!("channels: the follower count failed: {e:?}");
            None
        }
    }
}

/// The two-letter country of your own number ("GB"), for the directory.
fn country(client: &Client) -> String {
    let digits = client.persistence_manager().get_device_snapshot().pn.as_ref().map(|j| j.user.to_string()).unwrap_or_default();
    store::phone_region(&digits).unwrap_or_else(|| "US".into())
}

/// One channel from WhatsApp's JSON, its picture fetched (once per picture) into the avatar cache.
async fn parse(ctx: &Ctx, value: &Value, is_followed: bool) -> Option<ChannelDto> {
    let id = value["id"].as_str()?.to_string();
    let thread = &value["thread_metadata"];
    let number = |v: &Value| v.as_u64().or_else(|| v.as_str().and_then(|s| s.parse().ok())).unwrap_or(0);
    let kept = ctx.db().channel(&id);
    let picture_id = thread["picture"]["id"].as_str().or_else(|| thread["preview"]["id"].as_str()).unwrap_or("").to_string();
    let path = thread["preview"]["direct_path"].as_str().or_else(|| thread["picture"]["direct_path"].as_str()).map(str::to_string);
    let dir = ctx.data_dir.join("avatars");
    let file = dir.join(format!("channel_{}_{}.jpg", safe(&id), safe(&picture_id)));
    let avatar = if file.exists() {
        Some(file.to_string_lossy().into_owned())
    } else if let Some(path) = path {
        let url = format!("https://pps.whatsapp.net{path}");
        let bytes = tokio::task::spawn_blocking(move || crate::avatars::download(&url)).await.ok().and_then(Result::ok);
        bytes.and_then(|b| {
            std::fs::create_dir_all(&dir).ok()?;
            std::fs::write(&file, b).ok()?;
            Some(file.to_string_lossy().into_owned())
        })
    } else {
        None
    };
    Some(ChannelDto {
        name: thread["name"]["text"].as_str().unwrap_or("").to_string(),
        description: thread["description"]["text"].as_str().unwrap_or("").to_string(),
        followers: number(&thread["subscribers_count"]),
        verified: thread["verification"].as_str() == Some("VERIFIED"),
        avatar,
        followed: is_followed,
        // As the phone has it (a channel is muted until you unmute it); what's kept when WhatsApp doesn't say.
        muted: match value["viewer_metadata"]["settings"].as_array().and_then(|all| all.iter().find(|one| one["type"].as_str() == Some(MUTE))) {
            Some(setting) => setting["value"].as_str() != Some("OFF"),
            None => kept.as_ref().is_none_or(|k| k.muted),
        },
        last_ts: kept.as_ref().map_or(0, |k| k.last_ts),
        preview: kept.as_ref().map(|k| k.preview.clone()).unwrap_or_default(),
        unread: 0,
        id,
    })
}

fn safe(s: &str) -> String {
    s.chars().map(|c| if c.is_ascii_alphanumeric() { c } else { '_' }).collect()
}

fn post_id(post: &NewsletterMessage) -> String {
    post.message_id.as_ref().map(|id| id.to_string()).filter(|id| !id.is_empty()).unwrap_or_else(|| format!("post-{}", post.server_id))
}

/// Keeps one post (or brings its text and reaction counts up to date). False: nothing to show in it.
/// A revocation has no body in v0.9, but its envelope is still a post and becomes a deleted row.
fn keep(db: &store::Store, chat_id: &str, post: &NewsletterMessage) -> bool {
    let revoked = post.edit == EditAttribute::AdminRevoke;
    let content = if revoked { None } else { post.message.as_ref().and_then(extract::content) };
    if content.is_none() && !revoked {
        return false;
    }
    let id = post_id(post);
    let previous = if revoked { db.post_channel(chat_id, &id) } else { None };
    let mut extra = content.as_ref().and_then(|c| c.extra.clone()).unwrap_or_else(|| json!({}));
    // A revocation omits its counters; an omitted counter is not zero, so the last known one stays.
    let forwards = post
        .forwards_count
        .or_else(|| previous.as_ref().and_then(|channel| channel["forwards"].as_u64()))
        .unwrap_or(0);
    let reactions = if post.reactions.is_empty() {
        previous
            .as_ref()
            .and_then(|channel| channel.get("reactions"))
            .cloned()
            .unwrap_or_else(|| json!([]))
    } else {
        json!(post.reactions.iter().map(|r| json!([r.code, r.count])).collect::<Vec<_>>())
    };
    extra["channel"] = json!({
        "serverId": post.server_id,
        "forwards": forwards,
        "reactions": reactions,
    });
    let stored = StoredMessage {
        id: id.clone(),
        from_me: false,
        sender: String::new(),
        push_name: String::new(),
        ts: (if revoked { post.original_timestamp.unwrap_or(post.timestamp) } else { post.timestamp }) as i64,
        kind: content.as_ref().map_or("deleted", |c| c.kind).to_string(),
        text: content.as_ref().map_or_else(String::new, |c| c.text.clone()),
        file_name: content.as_ref().map_or_else(String::new, |c| c.file_name.clone()),
        status: 0,
    };
    if db.insert_message(chat_id, &stored) {
        if let Some(content) = &content {
            if let Some(media) = &content.media {
                db.insert_media(chat_id, &id, media);
            }
            db.insert_extra(chat_id, &id, &content.thumb, Some(&extra));
        } else {
            db.insert_extra(chat_id, &id, &[], Some(&extra));
        }
    } else {
        // Your own reaction isn't in WhatsApp's answer: what's kept stays, including across revocation.
        if let Some(mine) = db.post_mine(chat_id, &id) {
            extra["channel"]["mine"] = json!(mine);
        }
        if revoked {
            db.set_deleted(chat_id, &id);
            db.insert_extra(chat_id, &id, &[], Some(&extra));
        } else {
            db.update_post(chat_id, &id, &stored.text, &extra);
        }
    }
    true
}

/// A channel's posts: the newest page, or (`older`) the page before the oldest one kept.
/// Answered like a chat's: `messages`, or `olderMessages`.
pub(crate) fn posts(ctx: &Ctx, client: &Arc<Client>, chat_id: String, older: bool) {
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move {
        let Ok(jid) = chat_id.parse::<Jid>() else { return };
        let before = if older { ctx.db().oldest_post(&chat_id) } else { None };
        if older && before.is_none() {
            ctx.send(Out::OlderMessages { chat_id, messages: Vec::new(), complete: true });
            return;
        }
        let fetched = match fetch(&client, &jid, PAGE, before).await {
            Ok(posts) => posts,
            Err(e) => {
                warn!("channels: posts failed: {e}");
                if older {
                    ctx.send(Out::OlderMessages { chat_id, messages: Vec::new(), complete: false });
                } else {
                    crate::toast(&ctx, false, "toast.channelUpdatesCouldNotLoad", &[]);
                }
                return;
            }
        };
        let forwards: u64 = fetched.iter().map(|p| p.forwards_count.unwrap_or(0)).sum();
        info!("channels: {} posts ({}); {} forwards on them", fetched.len(), if older { "older" } else { "newest" }, forwards);
        let messages = {
            let db = ctx.db();
            let ids: Vec<String> = fetched.iter().filter(|post| keep(&db, &chat_id, post)).map(post_id).collect();
            if older {
                let mut found: Vec<_> = ids.iter().filter_map(|id| db.message(&chat_id, id)).map(|m| db.to_dto(&chat_id, m)).collect();
                found.sort_by_key(|m| m.ts);
                found
            } else {
                db.set_channel_seen(&chat_id, store::unix_now());
                db.messages(&chat_id, 300)
            }
        };
        if older {
            ctx.send(Out::OlderMessages { chat_id, messages, complete: fetched.len() < PAGE as usize / 2 });
        } else {
            ctx.send(Out::Messages { chat_id: chat_id.clone(), messages });
            // This page can be newer than the last list load; older pages never refresh the row.
            publish_open_channel(&ctx, &chat_id);
            // Reaction counts as they change, while it's open (WhatsApp sends them for a few minutes).
            let _ = client.newsletter().subscribe_live_updates(jid).await;
        }
    });
}

/// A page of posts, asked the way a visitor's client does (the server is asked, naming the
/// channel).
async fn fetch(client: &Client, jid: &Jid, count: u32, before: Option<u64>) -> Result<Vec<NewsletterMessage>, String> {
    match tokio::time::timeout(std::time::Duration::from_secs(20), client.newsletter().get_messages(jid.clone(), count, before)).await {
        Ok(Ok(posts)) => Ok(posts),
        Ok(Err(e)) => Err(format!("{e:?}")),
        Err(_) => Err("no answer".into()),
    }
}

/// follow | unfollow | mute | unmute. The lists are sent again afterwards.
pub(crate) fn action(ctx: &Ctx, client: &Arc<Client>, chat_id: String, action: String) {
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move {
        let Ok(jid) = chat_id.parse::<Jid>() else { return };
        let done = match action.as_str() {
            "follow" => client.newsletter().join(&jid).await.map(|_| "toast.following"),
            "unfollow" => client.newsletter().leave(&jid).await.map(|_| "toast.unfollowed"),
            "mute" | "unmute" => {
                // WhatsApp's own setting, so the phone follows; kept here either way.
                match client.newsletter().set_admin_mute(&jid, action == "mute").await {
                    Ok(()) => info!("channels: {action} synced"),
                    Err(e) => warn!("channels: {action} wasn't synced (kept on this PC): {e:?}"),
                }
                ctx.db().set_channel_muted(&chat_id, action == "mute");
                Ok(if action == "mute" { "toast.channelMuted" } else { "toast.channelUnmuted" })
            }
            _ => return,
        };
        match done {
            Ok(text) => {
                if action == "unfollow" {
                    ctx.db().forget_channel(&chat_id);
                }
                crate::toast(&ctx, true, text, &[]);
                load(&ctx, &client);
            }
            Err(e) => {
                warn!("channels: {action} failed: {e:?}");
                crate::toast(&ctx, false, "toast.couldNotChannelAction", &[("action", &format!("channel.{action}"))]);
            }
        }
    });
}

/// Your reaction to a post ("" takes it back): one per post, so it replaces the one you had.
/// The post's counts change here at once; WhatsApp's own follow while the channel is open.
pub(crate) fn react(ctx: &Ctx, client: &Arc<Client>, chat_id: String, message_id: String, emoji: String) {
    let (ctx, client) = (ctx.clone(), Arc::clone(client));
    tokio::spawn(async move {
        let Ok(jid) = chat_id.parse::<Jid>() else { return };
        let Some(server_id) = ctx.db().post_server_id(&chat_id, &message_id) else { return };
        match client.newsletter().send_reaction_raw(&jid, server_id, &emoji).await {
            Ok(_) => {
                info!("channels: reaction sent");
                let dto = {
                    let db = ctx.db();
                    db.set_post_mine(&chat_id, &message_id, &emoji);
                    db.message(&chat_id, &message_id).map(|m| db.to_dto(&chat_id, m))
                };
                if let Some(message) = dto {
                    ctx.send(Out::MessageUpdated { chat_id, message });
                }
            }
            Err(e) => {
                warn!("channels: reaction failed: {e:?}");
                crate::toast(&ctx, false, "toast.reactionCouldNotBeSent", &[]);
            }
        }
    });
}

/// A channel sent something that isn't a post. A reaction in it is yours, made on another
/// device (other people's only arrive as counts): the post shows it as yours here too.
pub(crate) fn note(ctx: &Ctx, note: whatsapp_rust::wafluent_hooks::ChannelNote) {
    info!("channels: a note: {}", note.made);
    let Some(emoji) = note.reaction else { return };
    let dto = {
        let db = ctx.db();
        let Some(id) = db.post_by_server_id(&note.chat, note.server_id) else { return };
        if db.post_mine(&note.chat, &id).unwrap_or_default() == emoji {
            return; // the one made here, coming back
        }
        db.set_post_mine(&note.chat, &id, &emoji);
        db.message(&note.chat, &id).map(|m| db.to_dto(&note.chat, m))
    };
    if let Some(message) = dto {
        ctx.send(Out::MessageUpdated { chat_id: note.chat, message });
    }
}

/// A post arrived live (a channel you follow): the app is told to read the channel again.
pub(crate) fn live(ctx: &Ctx, chat_id: &str) {
    ctx.send(Out::ChannelChanged { chat_id: chat_id.to_string() });
}

/// Reaction counts changed on posts of a channel that's open.
pub(crate) fn counts(ctx: &Ctx, chat_id: &str, changes: &[(u64, Vec<(String, u64)>)]) {
    let mut updated = Vec::new();
    {
        let db = ctx.db();
        for (server_id, reactions) in changes {
            if let Some(id) = db.set_post_reactions(chat_id, *server_id, reactions)
                && let Some(m) = db.message(chat_id, &id)
            {
                updated.push(db.to_dto(chat_id, m));
            }
        }
    }
    for message in updated {
        ctx.send(Out::MessageUpdated { chat_id: chat_id.to_string(), message });
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::protocol::PreviewDto;
    use whatsapp_rust::NewsletterMessageType;

    fn store() -> store::Store {
        store::Store::open(std::path::Path::new(":memory:")).expect("an in-memory store")
    }

    fn channel(id: &str) -> ChannelDto {
        ChannelDto {
            id: id.into(),
            name: String::new(),
            description: String::new(),
            followers: 0,
            verified: false,
            avatar: None,
            followed: true,
            muted: false,
            last_ts: 0,
            preview: PreviewDto::default(),
            unread: 0,
        }
    }

    fn stored(id: &str, kind: &str, text: &str, file_name: &str, ts: i64) -> StoredMessage {
        StoredMessage {
            id: id.into(),
            from_me: false,
            sender: String::new(),
            push_name: String::new(),
            ts,
            kind: kind.into(),
            text: text.into(),
            file_name: file_name.into(),
            status: 0,
        }
    }

    fn envelope(edit: EditAttribute, server_id: u64) -> NewsletterMessage {
        NewsletterMessage::builder()
            .server_id(server_id)
            .timestamp(200)
            .message_type(NewsletterMessageType::Text)
            .edit(edit)
            .is_sender(false)
            .original_timestamp(100)
            .is_wamo_sub(false)
            .build()
    }

    #[test]
    fn a_channel_preview_keeps_the_shared_presentation() {
        let db = store();
        let id = "channel@newsletter";
        let cases = [
            ("image", "", "", "Photo", true),
            ("video", "Caption", "", "Caption", false),
            ("sticker", "", "", "Sticker", true),
            ("voice", "", "", "Voice message", true),
            ("document", "", "", "Document", true),
            ("document", "", "report.pdf", "report.pdf", false),
            ("deleted", "", "", "This message was deleted", true),
            ("poll", "Lunch?", "", "Lunch?", false),
        ];
        for (index, (kind, text, file_name, expected, label)) in cases.into_iter().enumerate() {
            let ts = index as i64 + 1;
            assert!(db.insert_message(id, &stored(&format!("P{index}"), kind, text, file_name, ts)));
            let mut dto = channel(id);
            refresh_preview(&db, &mut dto);
            assert_eq!(dto.last_ts, ts);
            assert_eq!(
                (dto.preview.text.as_str(), dto.preview.kind.as_str(), dto.preview.label),
                (expected, kind, label),
                "the channel keeps the kind and label semantics for {kind}"
            );
        }
    }

    #[test]
    fn a_newest_page_refreshes_one_kept_row_without_replacing_the_list() {
        let db = store();
        let id = "channel@newsletter";
        let other_id = "other@newsletter";
        let mut first = channel(id);
        first.unread = 4;
        let mut other = channel(other_id);
        other.name = "Other".into();
        other.unread = 3;
        db.set_channels(&[first, other]);
        assert!(db.insert_message(id, &stored("P1", "poll", "Lunch?", "", 10)));

        let updated = refresh_open_channel(&db, id).expect("the kept row is refreshed");
        assert_eq!(updated.unread, 0);
        assert_eq!(updated.last_ts, 10);
        assert_eq!((updated.preview.kind.as_str(), updated.preview.text.as_str()), ("poll", "Lunch?"));
        let rows = db.channels();
        assert_eq!(rows.len(), 2, "a single-row update does not delete its neighbours");
        assert_eq!(rows.iter().find(|row| row.id == other_id).map(|row| row.unread), Some(3));
        assert_eq!(db.channel(id).map(|row| row.last_ts), Some(10));
        assert!(refresh_open_channel(&db, "suggested@newsletter").is_none());
        assert_eq!(db.channels().len(), 2, "a suggested channel is not inserted into the followed cache");
    }

    #[test]
    fn a_channel_preview_uses_the_chat_mention_normalization() {
        let db = store();
        let id = "channel@newsletter";
        let jid = "5511999990000@s.whatsapp.net";
        db.set_full_name(jid, "Alice", store::FullNameSource::AppState, 1);
        assert!(db.insert_message(id, &stored("P1", "text", "Hi @5511999990000", "", 10)));
        let (_, preview) = db.channel_preview(id).expect("the channel preview");
        assert_eq!(preview.text, "Hi @Alice");
        assert_eq!((preview.kind.as_str(), preview.label), ("text", false));
    }

    #[test]
    fn a_revoked_envelope_becomes_a_deleted_post_and_preview() {
        let db = store();
        let id = "channel@newsletter";
        assert!(keep(&db, id, &envelope(EditAttribute::AdminRevoke, 42)));
        let stored = db.message(id, "post-42").expect("the revoked envelope is kept");
        assert_eq!((stored.kind.as_str(), stored.text.as_str(), stored.ts), ("deleted", "", 100));
        assert_eq!(db.oldest_post(id), Some(42), "the envelope still anchors pagination");
        let mut dto = channel(id);
        refresh_preview(&db, &mut dto);
        assert_eq!(dto.last_ts, 100);
        assert_eq!(
            (dto.preview.kind.as_str(), dto.preview.label),
            ("deleted", true),
            "the app can word the deleted label"
        );
    }

    #[test]
    fn revoking_a_stored_post_removes_its_media_and_keeps_channel_metadata() {
        let db = store();
        let chat_id = "channel@newsletter";
        let id = "post-42";
        assert!(db.insert_message(chat_id, &stored(id, "image", "caption", "", 100)));
        db.insert_media(
            chat_id,
            id,
            &extract::Media {
                media_type: "image",
                direct_path: "/cdn/post-42".into(),
                mimetype: "image/jpeg".into(),
                ..Default::default()
            },
        );
        db.insert_extra(
            chat_id,
            id,
            &[9, 8, 7],
            Some(&json!({"channel": {"serverId": 42, "forwards": 17, "reactions": [["like", 3]], "mine": "mine"}})),
        );
        assert_eq!(db.post_mine(chat_id, id).as_deref(), Some("mine"));

        assert!(keep(&db, chat_id, &envelope(EditAttribute::AdminRevoke, 42)));
        let stored = db.message(chat_id, id).expect("the deleted row remains");
        assert_eq!((stored.kind.as_str(), stored.text.as_str(), stored.ts), ("deleted", "", 100));
        assert!(db.media(chat_id, id).is_none(), "the revoked post's media is removed");
        let dto = db.to_dto(chat_id, stored);
        let extra = dto.extra.expect("the channel metadata is rebuilt");
        assert_eq!(extra["channel"]["serverId"], 42);
        assert_eq!(extra["channel"]["forwards"], 17, "an omitted revocation counter is not zero");
        assert_eq!(extra["channel"]["reactions"], json!([["like", 3]]));
        assert_eq!(extra["channel"]["mine"], "mine");
        assert_eq!(db.oldest_post(chat_id), Some(42));
    }

    #[test]
    fn an_empty_envelope_without_a_revocation_is_still_ignored() {
        let db = store();
        let id = "channel@newsletter";
        assert!(!keep(&db, id, &envelope(EditAttribute::Empty, 42)));
        assert!(db.message(id, "post-42").is_none());
    }
}
