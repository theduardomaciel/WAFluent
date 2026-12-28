//! WAFluent patch: what 0.9.0 still leaves to the app. A call-link call as WhatsApp describes it
//! (`on_link_call`, so someone entering your link rings you), what a channel says that is not a
//! post (`on_channel_note`, so a reaction you made on the phone shows), and the two input fixes a
//! link call needs to work at all: participant id 0 means "none yet" (`settle_pids`), and
//! WhatsApp's own messages about a call — sent from the call's JID, which only the server can
//! stamp — count as the creator's (`group_sender_authorized`, `call_sender_ok`, on top of
//! `voip::direct_ingress::is_call_service_sender`).
//!
//! The app-state half this file used to carry — favourite stickers, favourite chats, the call
//! history — is gone: 0.9.0 dispatches those collections itself, as native events. See
//! core/vendor/README.md for the call sites, which are what the patch is.

use std::sync::OnceLock;
use wacore::types::group_call::GroupCallUpdate;
use wacore::voip_control::registry::CallRegistry;
use wacore_binary::{Jid, NodeRef};

/// Something a channel sent that isn't a post: so far, a reaction of yours made on another device.
pub struct ChannelNote {
    pub chat: String,
    /// The post it's about (0: not said).
    pub server_id: u64,
    /// The reaction in it ("" taken back), when there is one.
    pub reaction: Option<String>,
    /// What the stanza is made of: tags and attribute names, no values.
    pub made: String,
}

static CHANNEL_NOTE: OnceLock<Box<dyn Fn(ChannelNote) + Send + Sync>> = OnceLock::new();

pub fn on_channel_note(sink: impl Fn(ChannelNote) + Send + Sync + 'static) {
    let _ = CHANNEL_NOTE.set(Box::new(sink));
}

pub(crate) fn channel_note(node: &NodeRef<'_>, chat: String) {
    let Some(sink) = CHANNEL_NOTE.get() else { return };
    let server_id = node.get_attr("server_id").map(|v| v.as_str()).and_then(|s| s.parse().ok()).unwrap_or(0);
    let reaction = node.get_optional_child("reaction").map(|r| r.get_attr("code").map(|v| v.as_str().into_owned()).unwrap_or_default());
    sink(ChannelNote { chat, server_id, reaction, made: shape(node) });
}

/// A call-link call as WhatsApp describes it in a `<call>` stanza: which link, and who's in it
/// (each as their LID and, when given, their number).
pub struct LinkCall {
    pub call_id: String,
    pub token: String,
    pub video: bool,
    pub people: Vec<(String, Option<String>)>,
}

type LinkCallSink = Box<dyn Fn(LinkCall) + Send + Sync>;
static LINK_CALLS: OnceLock<LinkCallSink> = OnceLock::new();

/// Receive call-link calls that are going on (set once, at startup): how the app learns that
/// someone has entered a link of yours, to ring you.
pub fn on_link_call(sink: impl Fn(LinkCall) + Send + Sync + 'static) {
    let _ = LINK_CALLS.set(Box::new(sink));
}

/// Called for every `<call>` stanza: hands over the ones that describe a call-link call.
#[cfg(feature = "voip-control")]
pub(crate) fn link_call(node: &NodeRef<'_>) {
    fn find<'a, 'b>(node: &'b NodeRef<'a>, wanted: &dyn Fn(&NodeRef<'a>) -> bool, out: &mut Vec<&'b NodeRef<'a>>) {
        if wanted(node) {
            out.push(node);
        }
        for child in node.children().unwrap_or_default() {
            find(child, wanted, out);
        }
    }
    let Some(sink) = LINK_CALLS.get() else { return };
    let mut infos = Vec::new();
    find(node, &|n| &*n.tag == "group_info" && n.get_attr("link-token").is_some(), &mut infos);
    let Some(info) = infos.first() else { return };
    let text = |n: &NodeRef<'_>, key: &str| n.get_attr(key).map(|v| v.to_string());
    let (Some(token), Some(call_id)) = (text(info, "link-token"), text(info, "call-id")) else { return };
    let mut users = Vec::new();
    find(info, &|n| &*n.tag == "user" && n.get_attr("state").is_some_and(|s| *s == "connected"), &mut users);
    sink(LinkCall {
        call_id,
        token,
        video: text(info, "media").as_deref() == Some("video"),
        people: users.iter().filter_map(|u| Some((text(u, "jid")?, text(u, "user_pn")))).collect(),
    });
}

/// WhatsApp lists a device that has just joined a call-link call with participant id 0 until
/// its real one is given out; upstream takes 0 for an invalid snapshot and drops the whole
/// message (so the join is never acknowledged and the call ends). Here 0 means "none yet".
#[cfg(feature = "voip-control")]
pub(crate) fn settle_pids(update: &mut GroupCallUpdate) {
    for device in update.participants.iter_mut().flat_map(|p| p.devices.iter_mut()) {
        if device.pid == Some(0) {
            device.pid = None;
        }
    }
    // The relay block counts its own transactions (2 when the group's is at 10); upstream
    // wants the two equal and drops the snapshot that carries the relay, so a link call with
    // someone in it never connected. The number isn't used for anything else.
    if let Some(relay) = update.relay.as_mut() {
        relay.transaction_id = None;
    }
    log::info!(
        target: "wafluent_core",
        "call: snapshot {} of a group-style call: {} people, participant ids {:?}, relay: {}",
        update.transaction_id,
        update.participants.len(),
        update.participants.iter().flat_map(|p| p.devices.iter().map(|d| d.pid)).collect::<Vec<_>>(),
        update.relay.is_some()
    );
}

/// Whether a stanza about a call may be taken from this sender: the call's creator, as upstream
/// has it, or WhatsApp itself.
#[cfg(feature = "voip-control")]
pub(crate) fn call_sender_ok(sender: &Jid, creator: &Jid, call_id: &str) -> bool {
    sender.to_non_ad() == creator.to_non_ad() || crate::voip::direct_ingress::is_call_service_sender(sender, call_id)
}

/// [`call_sender_ok`] for a call that's registered: also the generation and creator must match.
/// WhatsApp's own messages about a call-link call (the roster and relay after a join, the waiting
/// room, the end) come from the call's JID (`<call id>@call`) with no participant, which only the
/// server can stamp; upstream drops them, so a joined link never connects.
#[cfg(feature = "voip-control")]
pub(crate) fn group_sender_authorized(
    registry: &CallRegistry,
    call_id: &str,
    generation: u64,
    creator: &Jid,
    sender: &Jid,
) -> bool {
    registry.group_creator_authorized_if_current(call_id, generation, creator, sender)
        || (crate::voip::direct_ingress::is_call_service_sender(sender, call_id)
            && registry.group_creator_authorized_if_current(call_id, generation, creator, creator))
}

/// A stanza's structure for the log: tags, attribute names and content sizes, never values.
pub(crate) fn shape(node: &NodeRef<'_>) -> String {
    let attrs: Vec<String> = node.attrs_iter().map(|(name, _)| name.to_string()).collect();
    let inside = match node.children() {
        Some(children) if !children.is_empty() => format!("[{}]", children.iter().map(shape).collect::<Vec<_>>().join(" ")),
        _ => node.content_bytes().map(|b| format!("#{}", b.len())).unwrap_or_default(),
    };
    format!("{}({}){}", &*node.tag, attrs.join(","), inside)
}
