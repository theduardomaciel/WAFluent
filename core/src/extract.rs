//! Turns a WhatsApp protobuf message into what the chat UI shows.

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use whatsapp_rust::prelude::*;

pub struct Content {
    pub kind: &'static str,
    pub text: String,
    pub file_name: String,
    /// Everything needed to download the attachment later (the message itself isn't kept).
    pub media: Option<Media>,
    /// The second file a sticker with sound carries: its track, downloaded on its own.
    pub audio: Option<Media>,
    /// Small JPEG preview the sender embedded: pictures, videos, map snapshots, link cards.
    pub thumb: Vec<u8>,
    /// What a kind needs beyond text: the map pin, contact numbers, poll options, link card...
    pub extra: Option<Value>,
}

/// CDN reference + display hints for an attachment.
#[derive(Default, Clone, Debug, PartialEq, Eq)]
pub struct Media {
    /// image | video | audio | sticker | document
    pub media_type: &'static str,
    pub direct_path: String,
    pub media_key: Vec<u8>,
    pub file_sha256: Vec<u8>,
    pub file_enc_sha256: Vec<u8>,
    pub file_length: u64,
    pub mimetype: String,
    pub width: u32,
    pub height: u32,
    pub seconds: u32,
    /// Voice notes: 64 amplitude samples, 0-100.
    pub waveform: Vec<u8>,
    /// Sticker metadata preserved for panel projections and sending the same artifact again.
    pub url: String,
    pub media_key_timestamp: i64,
    pub sticker_sent_ts: i64,
    pub animated: bool,
    pub is_lottie: bool,
    pub emojis: Vec<String>,
    pub accessibility_label: String,
    pub is_avatar: bool,
    pub is_ai_sticker: bool,
    pub premium: i32,
    /// The direct path came from a phone reupload, so its ciphertext hash may have changed.
    pub reuploaded: bool,
}

impl Content {
    fn new(kind: &'static str, text: impl Into<String>) -> Self {
        Self {
            kind,
            text: text.into(),
            file_name: String::new(),
            media: None,
            audio: None,
            thumb: Vec::new(),
            extra: None,
        }
    }

    fn with_thumb(mut self, thumb: &Option<Vec<u8>>) -> Self {
        self.thumb = bytes(thumb);
        self
    }

    fn with_extra(mut self, extra: Value) -> Self {
        self.extra = Some(extra);
        self
    }

    fn with_media(mut self, media: Media) -> Self {
        // Without a CDN path there is nothing to download. (No key: a channel's post, which isn't encrypted.)
        if !media.direct_path.is_empty() {
            self.media = Some(media);
        }
        self
    }
}

fn bytes(b: &Option<Vec<u8>>) -> Vec<u8> {
    b.clone().unwrap_or_default()
}

/// Recon: the fields a message carries, one level deep and with their contents left out, so a
/// shape we don't recognize can be identified from the log alone. A view-once text message that
/// every other client marks and ours sees as plain text is what this is for.
pub fn shape(message: &wa::Message) -> String {
    fn fields(value: &Value) -> Vec<String> {
        match value {
            Value::Object(map) => map.keys().cloned().collect(),
            _ => Vec::new(),
        }
    }
    let Ok(value) = serde_json::to_value(message) else { return "unreadable".into() };
    match value.as_object() {
        Some(top) => top
            .iter()
            .map(|(name, inner)| {
                let nested = fields(inner);
                if nested.is_empty() { name.clone() } else { format!("{name}[{}]", nested.join(",")) }
            })
            .collect::<Vec<_>>()
            .join(" "),
        None => "not an object".into(),
    }
}

/// Whether a downloaded sticker is an animation: an animated WebP carries an `ANIM` chunk right
/// after its header, so a look at the first few KB is enough.
pub fn animated_file(path: &str) -> bool {
    use std::io::Read;
    let Ok(mut file) = std::fs::File::open(path) else { return false };
    let mut head = [0u8; 8192];
    let Ok(read) = file.read(&mut head) else { return false };
    head[..read].windows(4).any(|w| w == b"ANIM")
}

/// One wrapper down, in the library's own order (`for_each_base_wrapper!`): device-sent,
/// disappearing, view-once, document with caption, album items, lottie and audio stickers,
/// @group mentions, spoilers, messages to Meta AI, edits.
fn wrapped(m: &wa::Message) -> Option<&wa::Message> {
    macro_rules! step {
        ($($field:ident),+ $(,)?) => {
            $(
                if let Some(inner) = m.$field.as_option().and_then(|w| w.message.as_option()) {
                    return Some(inner);
                }
            )+
        };
    }
    step!(
        device_sent_message,
        ephemeral_message,
        view_once_message,
        view_once_message_v2,
        view_once_message_v2_extension,
        document_with_caption_message,
        associated_child_message,
        lottie_sticker_message,
        audio_sticker_message,
        group_mentioned_message,
        spoiler_message,
        bot_invoke_message,
        bot_forwarded_message,
        question_message,
        question_reply_message,
        limit_sharing_message,
        edited_message,
    );
    None
}

/// The message inside the wrappers: the ones the library peels (`get_base_message`) and the
/// ones it leaves alone ([`wrapped`]).
pub fn base(message: &wa::Message) -> &wa::Message {
    let mut m = message.get_base_message();
    for _ in 0..4 {
        match wrapped(m) {
            Some(next) => m = next.get_base_message(),
            None => break,
        }
    }
    m
}

/// Whether the phone sent this sticker with sound. Those arrive inside a future-proof message of
/// their own, and the sticker within is shaped like any other, so the wrapper is the only place
/// that says the file is more than a picture — which is why the walk has to look at every level
/// on the way down, not at what is left at the bottom.
pub fn audio_sticker(message: &wa::Message) -> bool {
    let mut m = message;
    for _ in 0..8 {
        if m.audio_sticker_message.as_option().is_some() {
            return true;
        }
        match wrapped(m) {
            Some(next) => m = next,
            None => break,
        }
    }
    false
}

/// `None` for messages with nothing to show (reactions, edits, revokes, key
/// distribution, ...). Those are protocol traffic, not chat bubbles.
pub fn content(message: &wa::Message) -> Option<Content> {
    let m = base(message);

    // View once: linked devices never get the file; WhatsApp says to open it on the phone.
    // A message can say so two ways: wrapped in a view-once message (what older clients send),
    // or with the flag on the payload itself — newer ones do that, text messages included.
    let flagged = m.image_message.as_option().and_then(|i| i.view_once).unwrap_or(false)
        || m.video_message.as_option().and_then(|v| v.view_once).unwrap_or(false)
        || m.audio_message.as_option().and_then(|a| a.view_once).unwrap_or(false)
        || m.extended_text_message.as_option().and_then(|t| t.view_once).unwrap_or(false);
    if message.is_view_once() || flagged {
        let what = if m.video_message.is_set() {
            "video"
        } else if m.audio_message.is_set() {
            "voice message"
        } else if m.image_message.is_set() {
            "photo"
        } else {
            "text"
        };
        return Some(Content::new("viewonce", what));
    }

    if let Some(text) = m.conversation.as_deref().filter(|t| !t.is_empty()) {
        return Some(Content::new("text", text));
    }
    if let Some(ext) = m.extended_text_message.as_option() {
        if let Some(text) = ext.text.as_deref() {
            let mut content = Content::new("text", text);
            // Link preview card, when the sender's app made one.
            let url = ext.matched_text.clone().unwrap_or_default();
            let title = ext.title.clone().unwrap_or_default();
            if !url.is_empty() && (!title.is_empty() || ext.jpeg_thumbnail.is_some()) {
                content = content.with_thumb(&ext.jpeg_thumbnail).with_extra(json!({
                    "link": { "url": url, "title": title, "description": ext.description.clone().unwrap_or_default() }
                }));
            }
            return Some(content);
        }
    }
    if let Some(img) = m.image_message.as_option() {
        return Some(Content::new("image", img.caption.clone().unwrap_or_default()).with_thumb(&img.jpeg_thumbnail).with_media(Media {
            media_type: "image",
            direct_path: img.direct_path.clone().unwrap_or_default(),
            media_key: bytes(&img.media_key),
            file_sha256: bytes(&img.file_sha256),
            file_enc_sha256: bytes(&img.file_enc_sha256),
            file_length: img.file_length.unwrap_or(0),
            mimetype: img.mimetype.clone().unwrap_or_default(),
            width: img.width.unwrap_or(0),
            height: img.height.unwrap_or(0),
            ..Default::default()
        }));
    }
    if let Some(vid) = m.video_message.as_option().or_else(|| m.ptv_message.as_option()) {
        let kind = if vid.gif_playback == Some(true) { "gif" } else { "video" };
        let mut content = Content::new(kind, vid.caption.clone().unwrap_or_default()).with_thumb(&vid.jpeg_thumbnail);
        if m.ptv_message.is_set() {
            content = content.with_extra(json!({ "note": true }));   // round video message
        }
        return Some(content.with_media(Media {
            media_type: "video",
            direct_path: vid.direct_path.clone().unwrap_or_default(),
            media_key: bytes(&vid.media_key),
            file_sha256: bytes(&vid.file_sha256),
            file_enc_sha256: bytes(&vid.file_enc_sha256),
            file_length: vid.file_length.unwrap_or(0),
            mimetype: vid.mimetype.clone().unwrap_or_default(),
            width: vid.width.unwrap_or(0),
            height: vid.height.unwrap_or(0),
            seconds: vid.seconds.unwrap_or(0),
            ..Default::default()
        }));
    }
    if let Some(audio) = m.audio_message.as_option() {
        let kind = if audio.ptt == Some(true) { "voice" } else { "audio" };
        return Some(Content::new(kind, "").with_media(Media {
            media_type: "audio",
            direct_path: audio.direct_path.clone().unwrap_or_default(),
            media_key: bytes(&audio.media_key),
            file_sha256: bytes(&audio.file_sha256),
            file_enc_sha256: bytes(&audio.file_enc_sha256),
            file_length: audio.file_length.unwrap_or(0),
            mimetype: audio.mimetype.clone().unwrap_or_default(),
            seconds: audio.seconds.unwrap_or(0),
            waveform: bytes(&audio.waveform),
            ..Default::default()
        }));
    }
    if let Some(doc) = m.document_message.as_option() {
        let file_name = doc.file_name.clone().or_else(|| doc.title.clone()).unwrap_or_default();
        let mut content = Content::new("document", doc.caption.clone().unwrap_or_default()).with_thumb(&doc.jpeg_thumbnail).with_extra(json!({
            "pages": doc.page_count.unwrap_or(0),
        })).with_media(Media {
            media_type: "document",
            direct_path: doc.direct_path.clone().unwrap_or_default(),
            media_key: bytes(&doc.media_key),
            file_sha256: bytes(&doc.file_sha256),
            file_enc_sha256: bytes(&doc.file_enc_sha256),
            file_length: doc.file_length.unwrap_or(0),
            mimetype: doc.mimetype.clone().unwrap_or_default(),
            ..Default::default()
        });
        content.file_name = file_name;
        return Some(content);
    }
    if let Some(st) = m.sticker_message.as_option() {
        let mut content = Content::new("sticker", "")
            .with_extra(json!({
                "animated": st.is_animated == Some(true),
                "audio": audio_sticker(message),
                "lottie": st.is_lottie == Some(true),
            }))
            .with_media(Media {
                media_type: "sticker",
                direct_path: st.direct_path.clone().unwrap_or_default(),
                media_key: bytes(&st.media_key),
                file_sha256: bytes(&st.file_sha256),
                file_enc_sha256: bytes(&st.file_enc_sha256),
                file_length: st.file_length.unwrap_or(0),
                mimetype: st.mimetype.clone().unwrap_or_default(),
                width: st.width.unwrap_or(0),
                height: st.height.unwrap_or(0),
                url: st.url.clone().unwrap_or_default(),
                media_key_timestamp: st.media_key_timestamp.unwrap_or(0),
                sticker_sent_ts: st.sticker_sent_ts.unwrap_or(0),
                animated: st.is_animated == Some(true),
                is_lottie: st.is_lottie == Some(true),
                emojis: st
                    .emojis
                    .as_deref()
                    .unwrap_or_default()
                    .split_whitespace()
                    .map(str::to_string)
                    .collect(),
                accessibility_label: st.accessibility_label.clone().unwrap_or_default(),
                is_avatar: st.is_avatar == Some(true),
                is_ai_sticker: st.is_ai_sticker == Some(true),
                premium: st.premium.unwrap_or(0),
                ..Default::default()
            });
        // A sticker with sound keeps the track in a second encrypted file inside the sticker
        // message itself — never in the WebP, whose only chunks are the frames and the pack's
        // EXIF — so it is fetched and played on its own, and downloading one is downloading two.
        if let Some(wa::message::sticker_message::Audio::AudioMessage(audio)) = &st.audio
            && !audio.direct_path.as_ref().is_none_or(String::is_empty)
        {
            content.audio = Some(Media {
                media_type: "sticker_audio",
                direct_path: audio.direct_path.clone().unwrap_or_default(),
                media_key: bytes(&audio.media_key),
                file_sha256: bytes(&audio.file_sha256),
                file_enc_sha256: bytes(&audio.file_enc_sha256),
                file_length: audio.file_length.unwrap_or(0),
                mimetype: audio.mimetype.clone().unwrap_or_default(),
                seconds: audio.seconds.unwrap_or(0),
                url: audio.url.clone().unwrap_or_default(),
                media_key_timestamp: audio.media_key_timestamp.unwrap_or(0),
                ..Default::default()
            });
        }
        return Some(content);
    }
    if let Some(loc) = m.location_message.as_option() {
        let label = loc.name.clone().or_else(|| loc.address.clone()).unwrap_or_default();
        return Some(Content::new("location", label).with_thumb(&loc.jpeg_thumbnail).with_extra(json!({
            "lat": loc.degrees_latitude.unwrap_or(0.0),
            "lng": loc.degrees_longitude.unwrap_or(0.0),
            "name": loc.name.clone().unwrap_or_default(),
            "address": loc.address.clone().unwrap_or_default(),
            "url": loc.url.clone().unwrap_or_default(),
        })));
    }
    if let Some(contact) = m.contact_message.as_option() {
        let name = contact.display_name.clone().unwrap_or_default();
        return Some(Content::new("contact", name).with_extra(json!({ "contacts": [card(contact)] })));
    }
    if let Some(poll) = m
        .poll_creation_message
        .as_option()
        .or_else(|| m.poll_creation_message_v2.as_option())
        .or_else(|| m.poll_creation_message_v3.as_option())
        .or_else(|| m.poll_creation_message_v5.as_option())
        .or_else(|| m.poll_creation_message_v6.as_option())
    {
        let options: Vec<String> = poll.options.iter().filter_map(|o| o.option_name.clone()).collect();
        let multi = poll.selectable_options_count.unwrap_or(0) != 1;
        let hide_voters = poll.hide_participant_name.unwrap_or(false);
        return Some(Content::new("poll", poll.name.clone().unwrap_or_default()).with_extra(json!({ "options": options, "multi": multi, "hideVoters": hide_voters })));
    }
    if let Some(inner) = m.poll_creation_message_v4.as_option().and_then(|w| w.message.as_option()) {
        return content(inner);
    }
    if let Some(live) = m.live_location_message.as_option() {
        let label = live.caption.clone().filter(|c| !c.is_empty()).unwrap_or_else(|| "Live location".into());
        return Some(Content::new("location", label).with_thumb(&live.jpeg_thumbnail).with_extra(json!({
            "lat": live.degrees_latitude.unwrap_or(0.0),
            "lng": live.degrees_longitude.unwrap_or(0.0),
            "name": "Live location",
            "address": live.caption.clone().unwrap_or_default(),
            "live": true,
        })));
    }
    if let Some(contacts) = m.contacts_array_message.as_option() {
        let label = contacts.display_name.clone().filter(|n| !n.is_empty()).unwrap_or_else(|| format!("{} contacts", contacts.contacts.len()));
        let cards: Vec<Value> = contacts.contacts.iter().map(card).collect();
        return Some(Content::new("contact", label).with_extra(json!({ "contacts": cards })));
    }
    if let Some(invite) = m.group_invite_message.as_option() {
        let name = invite.group_name.clone().unwrap_or_default();
        return Some(Content::new("text", format!("👥 Invitation to join the group \"{name}\"")));
    }
    if let Some(event) = m.event_message.as_option() {
        let name = event.name.clone().unwrap_or_default();
        let state = if event.is_canceled == Some(true) { " (cancelled)" } else { "" };
        return Some(Content::new("text", format!("📅 {name}{state}")));
    }
    if let Some(call) = m.call_log_messsage.as_option() {
        use wa::message::call_log_message::CallOutcome;
        let video = call.is_video == Some(true);
        let result = match call.call_outcome {
            Some(CallOutcome::MISSED) | Some(CallOutcome::SILENCED_BY_DND) | Some(CallOutcome::SILENCED_UNKNOWN_CALLER) => "missed",
            Some(CallOutcome::FAILED) => "failed",
            Some(CallOutcome::REJECTED) => "rejected",
            Some(CallOutcome::ACCEPTED_ELSEWHERE) => "elsewhere",
            _ => "connected",
        };
        // The details draw the call's card in the chat, and go to the Calls page (store::calls reads them back).
        let details = json!({ "call": { "video": video, "result": result, "duration": call.duration_secs.unwrap_or(0).max(0) } });
        return Some(Content::new("call", call_title(video, result == "missed")).with_extra(details));
    }
    if let Some(pack) = m.sticker_pack_message.as_option() {
        return Some(Content::new("text", format!("💟 Sticker pack: {}", pack.name.clone().unwrap_or_default())));
    }
    // Business messages: their text, without the buttons.
    let business = m
        .buttons_message
        .as_option()
        .and_then(|b| b.content_text.clone())
        .or_else(|| m.interactive_message.as_option().and_then(|i| i.body.as_option()).and_then(|b| b.text.clone()))
        .or_else(|| m.interactive_response_message.as_option().and_then(|i| i.body.as_option()).and_then(|b| b.text.clone()))
        .or_else(|| m.list_message.as_option().and_then(|l| l.description.clone().or_else(|| l.title.clone())))
        .or_else(|| m.list_response_message.as_option().and_then(|l| l.title.clone()))
        .or_else(|| m.template_button_reply_message.as_option().and_then(|t| t.selected_display_text.clone()));
    if let Some(text) = business.filter(|t| !t.is_empty()) {
        return Some(Content::new("text", text));
    }

    // Reactions, protocol messages (revoke/edit/app-state keys), sender-key
    // distribution and the like have no bubble of their own.
    None
}

/// A notice in the middle of the chat ("Missed voice call", "Ali added Sara"). It has no words of
/// its own: a notice is the app's voice, so the core says which sentence it is and who it names,
/// and the app, which knows the language it runs in, says it.
pub fn system(notice: Value) -> Content {
    Content::new("system", String::new()).with_extra(notice)
}

/// The argument a notice carries where it names you. The app words it ("You", "Você"): written by
/// the core it would stay English whichever language the app runs in.
pub const SELF: &str = "self";

/// Where a notice names somebody it can't name (a group change from a participant it doesn't know).
/// The app has a word for that too, and this way it is in its language.
pub const SOMEONE: &str = "someone";

/// What a notice says: which sentence (an id the app has words for) and its arguments, named so
/// that neither side has to remember an order. A value is a name, a list of names (an array) or a
/// number (a timer's seconds), and `SELF` stands where it names you.
pub fn notice(key: &str, args: Value) -> Value {
    json!({ "notice": { "key": key, "args": args } })
}

/// A shared contact: its name and the phone numbers in its vCard.
fn card(contact: &wa::message::ContactMessage) -> Value {
    let vcard = contact.vcard.as_deref().unwrap_or("");
    let phones: Vec<String> = vcard
        .lines()
        .filter(|l| l.to_ascii_uppercase().contains("TEL"))
        .filter_map(|l| l.rsplit_once(':').map(|(_, n)| n.trim().to_string()))
        .filter(|n| !n.is_empty())
        .collect();
    json!({ "name": contact.display_name.clone().unwrap_or_default(), "phones": phones })
}

/// What a call's card in a chat is headed: "Video call", "Missed voice call".
pub fn call_title(video: bool, missed: bool) -> &'static str {
    match (missed, video) {
        (true, true) => "Missed video call",
        (true, false) => "Missed voice call",
        (false, true) => "Video call",
        (false, false) => "Voice call",
    }
}

/// The full address of a message, rather than only its id. Pin events and their parents have
/// different keys, and either side of a LID/PN alias can be the form that arrives first.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct PinKey {
    pub remote_jid: String,
    pub from_me: bool,
    pub id: String,
    pub participant: String,
}

impl PinKey {
    pub fn new(remote_jid: impl Into<String>, from_me: bool, id: impl Into<String>, participant: impl Into<String>) -> Self {
        Self { remote_jid: remote_jid.into(), from_me, id: id.into(), participant: participant.into() }
    }

    pub fn from_wa(key: &wa::MessageKey) -> Self {
        Self {
            remote_jid: key.remote_jid.clone().unwrap_or_default(),
            from_me: key.from_me.unwrap_or(false),
            id: key.id.clone().unwrap_or_default(),
            participant: key.participant.clone().unwrap_or_default(),
        }
    }

    pub fn to_json(&self) -> String {
        serde_json::to_string(self).unwrap_or_default()
    }

    pub fn from_json(value: &str) -> Option<Self> {
        serde_json::from_str(value).ok()
    }
}

/// The target and metadata carried by a live pin control. Its outer event key is supplied by
/// the transport envelope, which is not part of `wa::Message` itself.
#[derive(Clone, Debug)]
pub struct PinControl {
    pub parent: PinKey,
    pub pinned: bool,
    /// `None` means the sender did not say; `Some(0)` is an explicit Never pin.
    pub duration: Option<u32>,
    pub sender_timestamp_ms: i64,
    pub server_timestamp_ms: i64,
}

impl PinControl {
    pub fn with_event(self, event: PinKey) -> PinEvent {
        let Self { parent, pinned, duration, sender_timestamp_ms, server_timestamp_ms } = self;
        PinEvent { parent, event, pinned, duration, sender_timestamp_ms, server_timestamp_ms }
    }
}

/// One pin or unpin operation, with both the parent message and the operation itself addressed.
#[derive(Clone, Debug)]
pub struct PinEvent {
    pub parent: PinKey,
    pub event: PinKey,
    pub pinned: bool,
    pub duration: Option<u32>,
    pub sender_timestamp_ms: i64,
    pub server_timestamp_ms: i64,
}

impl PinEvent {
    pub fn new(
        parent: PinKey,
        event: PinKey,
        pinned: bool,
        duration: Option<u32>,
        sender_timestamp_ms: i64,
        server_timestamp_ms: i64,
    ) -> Self {
        Self { parent, event, pinned, duration, sender_timestamp_ms, server_timestamp_ms }
    }
}

/// Protocol traffic that changes an existing message.
pub enum Control {
    /// "Delete for everyone": the message with this id is gone.
    Revoke(String),
    /// The message with this id was edited to this content.
    Edit(String, Content),
    /// A message was pinned or unpinned. The parent key is the target; the event key is added
    /// by the caller from the outer message envelope or history row.
    Pin(PinControl),
}

/// Someone turned disappearing messages on (seconds) or off (0) in a 1:1 chat.
pub fn ephemeral_setting(message: &wa::Message) -> Option<u32> {
    use wa::message::protocol_message::Type;
    let pm = base(message).protocol_message.as_option()?;
    (pm.r#type == Some(Type::EPHEMERAL_SETTING)).then(|| pm.ephemeral_expiration.unwrap_or(0))
}

/// The timer a message was sent with (seconds; 0 none).
pub fn expiration(message: &wa::Message) -> u32 {
    context_info(message).and_then(|c| c.expiration).unwrap_or(0)
}

/// Which sentence a disappearing-messages notice is. The app has the words for all three, and the
/// timer's own length travels with it as the number it is, for the app to word too.
pub fn ephemeral_key(seconds: u32, previous: u32) -> &'static str {
    if seconds == 0 {
        "notice.timerOff"
    } else if previous > 0 {
        "notice.timerUpdated"
    } else {
        "notice.timerOn"
    }
}

/// Marks an outgoing message to disappear after `seconds` (the chat's timer), the way the
/// phone does: in its context info. 0 leaves it alone.
pub fn with_expiration(mut m: wa::Message, seconds: u32) -> wa::Message {
    if seconds == 0 {
        return m;
    }
    if let Some(text) = m.conversation.take() {
        m.extended_text_message = MessageField::some({
            let mut message = wa::message::ExtendedTextMessage::default();
            message.text = Some(text);
            message
        });
    }
    macro_rules! stamp {
        ($($field:ident),*) => {$(
            if let Some(x) = m.$field.as_option_mut() {
                x.context_info.get_or_insert_default().expiration = Some(seconds);
            }
        )*};
    }
    stamp!(extended_text_message, image_message, video_message, audio_message, document_message, sticker_message,
           location_message, contact_message, contacts_array_message, poll_creation_message, poll_creation_message_v3);
    m
}

pub fn control(message: &wa::Message) -> Option<Control> {
    use wa::message::pin_in_chat_message::Type as PinType;
    use wa::message::protocol_message::Type;
    let m = base(message);
    if let Some(pm) = m.protocol_message.as_option() {
        let id = pm.key.as_option()?.id.clone().filter(|id| !id.is_empty())?;
        return match pm.r#type {
            Some(Type::REVOKE) => Some(Control::Revoke(id)),
            Some(Type::MESSAGE_EDIT) => pm.edited_message.as_option().and_then(content).map(|c| Control::Edit(id, c)),
            _ => None,
        };
    }
    if let Some(pin) = m.pin_in_chat_message.as_option() {
        let parent = PinKey::from_wa(pin.key.as_option()?);
        if parent.id.is_empty() {
            return None;
        }
        let (pinned, duration) = match pin.r#type {
            Some(PinType::PIN_FOR_ALL) => (true, pin_duration(message)),
            Some(PinType::UNPIN_FOR_ALL) => (false, None),
            _ => return None,
        };
        return Some(Control::Pin(PinControl {
            parent,
            pinned,
            duration,
            sender_timestamp_ms: pin.sender_timestamp_ms.unwrap_or(0),
            server_timestamp_ms: 0,
        }));
    }
    None
}

/// How long a pin lasts: the pin message's add-on duration (on the message or its wrapper).
/// Missing and explicitly zero are different: zero is WhatsApp's Never duration.
fn pin_duration(message: &wa::Message) -> Option<u32> {
    let of = |m: &wa::Message| m.message_context_info.as_option().and_then(|c| c.message_add_on_duration_in_secs);
    of(message)
        .or_else(|| message.device_sent_message.as_option().and_then(|d| d.message.as_option()).and_then(of))
        .or_else(|| of(base(message)))
}

/// The secret a poll's votes are encrypted with; the poll message carries it.
pub fn message_secret(message: &wa::Message) -> Option<Vec<u8>> {
    let secret = |m: &wa::Message| m.message_context_info.as_option().and_then(|c| c.message_secret.clone());
    secret(message)
        .or_else(|| message.device_sent_message.as_option().and_then(|d| d.message.as_option()).and_then(secret))
        .or_else(|| secret(base(message)))
        .filter(|s| !s.is_empty())
}

/// An encrypted poll vote: which poll, the ciphertext, when it was cast (ms).
pub struct PollVote {
    pub poll_id: String,
    pub payload: Vec<u8>,
    pub iv: Vec<u8>,
    pub ts: i64,
}

pub fn poll_vote(message: &wa::Message) -> Option<PollVote> {
    let update = base(message).poll_update_message.as_option()?;
    let poll_id = update.poll_creation_message_key.as_option()?.id.clone().filter(|id| !id.is_empty())?;
    let vote = update.vote.as_option()?;
    Some(PollVote {
        poll_id,
        payload: vote.enc_payload.clone()?,
        iv: vote.enc_iv.clone()?,
        ts: update.sender_timestamp_ms.unwrap_or(0),
    })
}

/// A reaction: (id of the message reacted to, emoji). An empty emoji removes it.
pub fn reaction(message: &wa::Message) -> Option<(String, String)> {
    let r = base(message).reaction_message.as_option()?;
    let id = r.key.as_option()?.id.clone().filter(|id| !id.is_empty())?;
    Some((id, r.text.clone().unwrap_or_default()))
}

/// The message a reply quotes: its id, who wrote it and what it showed.
pub struct Quote {
    pub id: String,
    pub sender: String,
    pub kind: &'static str,
    pub text: String,
    pub file_name: String,
}

/// How many times it has been forwarded (0: not forwarded). WhatsApp shows "Forwarded",
/// and "Forwarded many times" from 5 on.
pub fn forwarding_score(message: &wa::Message) -> u32 {
    let Some(info) = context_info(message) else { return 0 };
    match info.forwarding_score {
        Some(n) if n > 0 => n,
        _ if info.is_forwarded == Some(true) => 1,
        _ => 0,
    }
}

/// `Some` when the message is a reply (swipe / "Reply" on another message).
pub fn quote(message: &wa::Message) -> Option<Quote> {
    let info = context_info(message)?;
    let id = info.stanza_id.clone().filter(|id| !id.is_empty())?;
    let quoted = info.quoted_message.as_option().and_then(content);
    Some(Quote {
        id,
        sender: info.participant.clone().unwrap_or_default(),
        kind: quoted.as_ref().map_or("", |c| c.kind),
        text: quoted.as_ref().map(|c| c.text.clone()).unwrap_or_default(),
        file_name: quoted.map(|c| c.file_name).unwrap_or_default(),
    })
}

/// The reply/forward details every kind of message can carry.
fn context_info(message: &wa::Message) -> Option<&wa::ContextInfo> {
    let m = base(message);
    m.extended_text_message.as_option().and_then(|x| x.context_info.as_option())
        .or_else(|| m.image_message.as_option().and_then(|x| x.context_info.as_option()))
        .or_else(|| m.video_message.as_option().and_then(|x| x.context_info.as_option()))
        .or_else(|| m.audio_message.as_option().and_then(|x| x.context_info.as_option()))
        .or_else(|| m.document_message.as_option().and_then(|x| x.context_info.as_option()))
        .or_else(|| m.sticker_message.as_option().and_then(|x| x.context_info.as_option()))
        .or_else(|| m.location_message.as_option().and_then(|x| x.context_info.as_option()))
        .or_else(|| m.contact_message.as_option().and_then(|x| x.context_info.as_option()))
        .or_else(|| m.poll_creation_message.as_option().and_then(|x| x.context_info.as_option()))
        .or_else(|| m.poll_creation_message_v3.as_option().and_then(|x| x.context_info.as_option()))
}

/// A stored message rebuilt for sending again from its CDN reference (no upload): marked
/// forwarded when `score` > 0 (how many times it has been forwarded, this time included),
/// or plain (your own message forwarded, a sticker or GIF picked from the panel).
pub fn forwarded(
    kind: &str,
    text: &str,
    file_name: &str,
    media: Option<&Media>,
    audio: Option<&Media>,
    score: u32,
    animated: bool,
) -> Option<wa::Message> {
    let context = if score > 0 {
        MessageField::some({
            let mut info = wa::ContextInfo::default();
            info.is_forwarded = Some(true);
            info.forwarding_score = Some(score);
            info
        })
    } else {
        MessageField::none()
    };
    let caption = (!text.is_empty()).then(|| text.to_string());
    let mut m = wa::Message::default();
    let some = |b: &Vec<u8>| (!b.is_empty()).then(|| b.clone());
    match (kind, media) {
        ("text", _) => {
            m.extended_text_message = MessageField::some({
                let mut message = wa::message::ExtendedTextMessage::default();
                message.text = Some(text.to_string());
                message.context_info = context;
                message
            })
        }
        ("image", Some(x)) => {
            m.image_message = MessageField::some({
                let mut message = wa::message::ImageMessage::default();
                message.direct_path = Some(x.direct_path.clone());
                message.media_key = some(&x.media_key);
                message.file_sha256 = some(&x.file_sha256);
                message.file_enc_sha256 = some(&x.file_enc_sha256);
                message.file_length = Some(x.file_length);
                message.mimetype = Some(x.mimetype.clone());
                message.width = Some(x.width);
                message.height = Some(x.height);
                message.caption = caption;
                message.context_info = context;
                message
            })
        }
        ("video" | "gif", Some(x)) => {
            m.video_message = MessageField::some({
                let mut message = wa::message::VideoMessage::default();
                message.direct_path = Some(x.direct_path.clone());
                message.media_key = some(&x.media_key);
                message.file_sha256 = some(&x.file_sha256);
                message.file_enc_sha256 = some(&x.file_enc_sha256);
                message.file_length = Some(x.file_length);
                message.mimetype = Some(x.mimetype.clone());
                message.width = Some(x.width);
                message.height = Some(x.height);
                message.seconds = Some(x.seconds);
                message.gif_playback = Some(kind == "gif");
                message.caption = caption;
                message.context_info = context;
                message
            })
        }
        ("voice" | "audio", Some(x)) => {
            m.audio_message = MessageField::some({
                let mut message = wa::message::AudioMessage::default();
                message.direct_path = Some(x.direct_path.clone());
                message.media_key = some(&x.media_key);
                message.file_sha256 = some(&x.file_sha256);
                message.file_enc_sha256 = some(&x.file_enc_sha256);
                message.file_length = Some(x.file_length);
                message.mimetype = Some(x.mimetype.clone());
                message.seconds = Some(x.seconds);
                message.ptt = Some(kind == "voice");
                message.waveform = some(&x.waveform);
                message.context_info = context;
                message
            })
        }
        ("document", Some(x)) => {
            m.document_message = MessageField::some({
                let mut message = wa::message::DocumentMessage::default();
                message.direct_path = Some(x.direct_path.clone());
                message.media_key = some(&x.media_key);
                message.file_sha256 = some(&x.file_sha256);
                message.file_enc_sha256 = some(&x.file_enc_sha256);
                message.file_length = Some(x.file_length);
                message.mimetype = Some(x.mimetype.clone());
                message.file_name = (!file_name.is_empty()).then(|| file_name.to_string());
                message.caption = caption;
                message.context_info = context;
                message
            })
        }
        ("sticker", Some(x)) => {
            m.sticker_message = MessageField::some({
                let mut message = wa::message::StickerMessage::default();
                // Without this WhatsApp takes an animated sticker for a still one.
                message.is_animated = (animated || x.animated).then_some(true);
                message.direct_path = Some(x.direct_path.clone());
                message.media_key = some(&x.media_key);
                message.file_sha256 = some(&x.file_sha256);
                message.file_enc_sha256 = some(&x.file_enc_sha256);
                message.file_length = Some(x.file_length);
                message.mimetype = Some(x.mimetype.clone());
                message.width = Some(x.width);
                message.height = Some(x.height);
                message.url = (!x.url.is_empty()).then(|| x.url.clone());
                message.media_key_timestamp =
                    (x.media_key_timestamp != 0).then_some(x.media_key_timestamp);
                message.sticker_sent_ts = (x.sticker_sent_ts != 0).then_some(x.sticker_sent_ts);
                message.is_lottie = x.is_lottie.then_some(true);
                message.emojis = (!x.emojis.is_empty()).then(|| x.emojis.join(" "));
                message.accessibility_label =
                    (!x.accessibility_label.is_empty()).then(|| x.accessibility_label.clone());
                message.is_avatar = x.is_avatar.then_some(true);
                message.is_ai_sticker = x.is_ai_sticker.then_some(true);
                message.premium = (x.premium != 0).then_some(x.premium);
                if let Some(track) = audio {
                    let mut sound = wa::message::AudioMessage::default();
                    sound.direct_path = Some(track.direct_path.clone());
                    sound.media_key = some(&track.media_key);
                    sound.file_sha256 = some(&track.file_sha256);
                    sound.file_enc_sha256 = some(&track.file_enc_sha256);
                    sound.file_length = Some(track.file_length);
                    sound.mimetype = Some(track.mimetype.clone());
                    sound.seconds = Some(track.seconds);
                    sound.url = (!track.url.is_empty()).then(|| track.url.clone());
                    sound.media_key_timestamp =
                        (track.media_key_timestamp != 0).then_some(track.media_key_timestamp);
                    message.audio = Some(wa::message::sticker_message::Audio::AudioMessage(
                        Box::new(sound),
                    ));
                }
                message.context_info = context;
                message
            })
        }
        _ if !text.is_empty() => {
            m.extended_text_message = MessageField::some({
                let mut message = wa::message::ExtendedTextMessage::default();
                message.text = Some(text.to_string());
                message.context_info = context;
                message
            })
        }
        _ => return None,
    }
    if kind == "sticker" && audio.is_some() {
        let mut proof = wa::message::FutureProofMessage::default();
        proof.message = MessageField::some(m);
        let mut wrapped = wa::Message::default();
        wrapped.audio_sticker_message = MessageField::some(proof);
        return Some(wrapped);
    }
    Some(m)
}

/// What a sent reply carries as its `quotedMessage`: enough for the other side to
/// draw the quote (kind, caption/text, file name), without the attachment itself.
pub fn quoted_message(kind: &str, text: &str, file_name: &str, mime: &str, seconds: u32) -> wa::Message {
    let text_opt = (!text.is_empty()).then(|| text.to_string());
    let mime_opt = (!mime.is_empty()).then(|| mime.to_string());
    let mut m = wa::Message::default();
    match kind {
        "image" => {
            m.image_message = MessageField::some({
                let mut message = wa::message::ImageMessage::default();
                message.caption = text_opt;
                message.mimetype = mime_opt;
                message
            })
        }
        "video" | "gif" => {
            m.video_message = MessageField::some({
                let mut message = wa::message::VideoMessage::default();
                message.caption = text_opt;
                message.mimetype = mime_opt;
                message.seconds = Some(seconds);
                message.gif_playback = Some(kind == "gif");
                message
            })
        }
        "voice" | "audio" => {
            m.audio_message = MessageField::some({
                let mut message = wa::message::AudioMessage::default();
                message.mimetype = mime_opt;
                message.seconds = Some(seconds);
                message.ptt = Some(kind == "voice");
                message
            })
        }
        "document" => {
            m.document_message = MessageField::some({
                let mut message = wa::message::DocumentMessage::default();
                message.file_name = (!file_name.is_empty()).then(|| file_name.to_string());
                message.caption = text_opt;
                message.mimetype = mime_opt;
                message
            })
        }
        "sticker" => m.sticker_message = MessageField::some({
            let mut message = wa::message::StickerMessage::default();
            message.mimetype = mime_opt;
            message
        }),
        "location" => m.location_message = MessageField::some({
            let mut message = wa::message::LocationMessage::default();
            message.name = text_opt;
            message
        }),
        "contact" => m.contact_message = MessageField::some({
            let mut message = wa::message::ContactMessage::default();
            message.display_name = text_opt;
            message
        }),
        _ => m.conversation = Some(text.to_string()),
    }
    m
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sticker(direct_path: &str) -> wa::Message {
        let mut st = wa::message::StickerMessage::default();
        st.direct_path = Some(direct_path.to_string());
        st.is_animated = Some(true);
        let mut m = wa::Message::default();
        m.sticker_message = MessageField::some(st);
        m
    }

    /// A sticker the phone sends with sound arrives wrapped, and the wrapper is the only place
    /// that says so: the sticker inside is shaped like any other.
    #[test]
    fn an_audio_sticker_is_a_sticker_with_its_media_and_says_it_has_sound() {
        let mut proof = wa::message::FutureProofMessage::default();
        proof.message = MessageField::some(sticker("https://example.invalid/audio.webp"));
        let mut m = wa::Message::default();
        m.audio_sticker_message = MessageField::some(proof);

        let content = content(&m).expect("an audio sticker is a message to show");
        assert_eq!(content.kind, "sticker");
        assert_eq!(content.extra.and_then(|e| e["audio"].as_bool()), Some(true));
        assert_eq!(content.media.expect("downloadable").direct_path, "https://example.invalid/audio.webp");
    }

    #[test]
    fn a_sticker_without_sound_says_nothing_about_audio() {
        let content = content(&sticker("https://example.invalid/plain.webp")).expect("a sticker");
        assert_eq!(content.extra.and_then(|e| e["audio"].as_bool()), Some(false));
        assert_eq!(audio_sticker(&sticker("x")), false);
    }

    #[test]
    fn sticker_metadata_survives_extraction_and_resend() {
        let mut st = wa::message::StickerMessage::default();
        st.direct_path = Some("/cdn/sticker".into());
        st.media_key = Some(vec![7; 32]);
        st.file_sha256 = Some(vec![8; 32]);
        st.file_enc_sha256 = Some(vec![9; 32]);
        st.file_length = Some(123);
        st.mimetype = Some("application/was".into());
        st.width = Some(512);
        st.height = Some(512);
        st.url = Some("https://example.invalid/sticker".into());
        st.media_key_timestamp = Some(1234);
        st.sticker_sent_ts = Some(5678);
        st.is_animated = Some(true);
        st.is_lottie = Some(true);
        st.emojis = Some("😀 😃".into());
        st.accessibility_label = Some("A cat".into());
        st.is_avatar = Some(true);
        st.is_ai_sticker = Some(true);
        st.premium = Some(7);
        let mut incoming = wa::Message::default();
        incoming.sticker_message = MessageField::some(st);
        let content = content(&incoming).expect("the sticker");
        let media = content.media.expect("its media");
        assert_eq!(media.url, "https://example.invalid/sticker");
        assert_eq!(media.media_key_timestamp, 1234);
        assert_eq!(media.sticker_sent_ts, 5678);
        assert!(media.animated && media.is_lottie && media.is_avatar && media.is_ai_sticker);
        assert_eq!(media.emojis, ["😀", "😃"]);
        assert_eq!(media.accessibility_label, "A cat");
        assert_eq!(media.premium, 7);
        assert_eq!(
            content.extra.and_then(|e| e["lottie"].as_bool()),
            Some(true)
        );

        let audio = Media {
            media_type: "sticker_audio",
            direct_path: "/cdn/sound".into(),
            media_key: vec![3; 32],
            file_sha256: vec![4; 32],
            file_enc_sha256: vec![5; 32],
            file_length: 45,
            mimetype: "audio/ogg".into(),
            seconds: 2,
            url: "https://example.invalid/sound".into(),
            media_key_timestamp: 99,
            ..Default::default()
        };
        let sent = forwarded("sticker", "", "", Some(&media), Some(&audio), 0, false)
            .expect("the sticker can be sent again");
        let proof = sent
            .audio_sticker_message
            .as_option()
            .expect("the audio-sticker wrapper");
        let inner = proof.message.as_option().expect("the wrapped message");
        let sticker = inner
            .sticker_message
            .as_option()
            .expect("the inner sticker");
        assert_eq!(
            sticker.url.as_deref(),
            Some("https://example.invalid/sticker")
        );
        assert_eq!(sticker.media_key_timestamp, Some(1234));
        assert_eq!(sticker.sticker_sent_ts, Some(5678));
        assert_eq!(sticker.emojis.as_deref(), Some("😀 😃"));
        assert_eq!(sticker.accessibility_label.as_deref(), Some("A cat"));
        assert_eq!(sticker.premium, Some(7));
        assert_eq!(sticker.is_animated, Some(true));
        assert_eq!(sticker.is_lottie, Some(true));
        assert_eq!(sticker.is_avatar, Some(true));
        assert_eq!(sticker.is_ai_sticker, Some(true));
        let Some(wa::message::sticker_message::Audio::AudioMessage(track)) = &sticker.audio else {
            panic!("the inner track is preserved");
        };
        assert_eq!(track.direct_path.as_deref(), Some("/cdn/sound"));
        assert_eq!(track.media_key_timestamp, Some(99));
        assert_eq!(track.seconds, Some(2));
    }
}
