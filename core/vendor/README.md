# Vendored crates

## whatsapp-rust 0.9.0

The published crate (src, manifest without its example and test targets) plus one patch, marked
"WAFluent patch" at each of its call sites: the new `src/wafluent_hooks.rs`, its `pub mod` line in
`src/lib.rs`, and the calls that give it something to say. Three things reach the app through it — a
call-link call as WhatsApp describes it (`on_link_call`, so someone entering your link rings you),
what a channel says that is not a post (`on_channel_note`, so a reaction made on the phone shows),
and a look at the call stanzas nobody can parse, by structure and never by value (`wafluent_core`
log lines) — and two input fixes a link call needs to work at all: a participant listed with id 0
means "none yet" rather than an invalid snapshot, without which a join is never acknowledged and the
call ends, and the relay block's own transaction id is dropped, without which the snapshot carrying
the relay is rejected and a link call with someone in it never connects. On top of that, WhatsApp's
own messages about a call-link call come from the call's JID (`<call id>@call`) with no participant,
which only the server can stamp and which upstream drops; `call_sender_ok` and
`group_sender_authorized` count those as the creator's, built on 0.9.0's own
`voip::direct_ingress::is_call_service_sender` where upstream applies it and adding the check the
waiting-room path does not make.

The app-state half of the 0.7.0 patch is **gone, not ported**: 0.9.0 decodes and dispatches
`favoriteSticker`, `favorites` and `call_log` itself, as native events, so `on_sticker_mutation`,
`on_favorites`, `on_call_log`, `dispatch` and `mutation_kinds` were deleted together with their call
in `client/app_state.rs`. Also not ported: the newsletter post make-up diagnostics (the logging
`shape` over each post), which 0.9.0's own `forwards_count` / `views_count` / `responses_count`
replaced, and the newsletter guest-fetch patch, which native `get_messages` replaced.

The call sites, all found with `/WAFluent patch/ src`:

| file | function | what it adds |
|---|---|---|
| `src/voip/call_ingress.rs` | `ingest_stanza_observed` | `link_call(nr)`, the group-style stanza's shape into the log, and `settle_pids` on the parsed `GroupUpdate` and on `call.group` |
| `src/voip/call_ingress.rs` | `apply_waiting_room_update` | `group_sender_authorized` where upstream checks the creator alone |
| `src/voip/call_link_pending.rs` | `pending_call_link_control_candidate`, `buffer_pending_call_link_update` | `call_sender_ok` where upstream compares the sender to the creator |
| `src/voip/call_link.rs` | `join_registration` | `settle_pids` on the admitted join's snapshot, and the join answer's shape into the log |
| `src/voip/facade.rs` | `start_group_call` | `settle_pids` on the group offer ack's snapshot |
| `src/message/special.rs` | `handle_newsletter_message` | `channel_note` for a channel stanza that is not a post |

The four call helpers in `wafluent_hooks.rs` are gated on `voip-control` rather than `voip-runtime`,
because that is the feature that brings `crate::voip` — and so `is_call_service_sender` — into
existence; `shape` and `channel_note` are ungated, since a newsletter stanza exists in every build.

To update: copy the new release's `src`, `Cargo.toml`, `LICENSE` and `README.md` here, drop the
`[[example]]`/`[[test]]` targets from the manifest, and re-apply the patch — the hooks file, its
`pub mod` line, and each call site above. An upgrade is the moment to check what upstream has taken
over: 0.9.0 took the whole app-state half and `is_call_service_sender`, which is what left
`from_the_call` and half of `group_sender_authorized` with nothing to do.
