//! Sticker-collection mutations and first-party packs.
//!
//! Favorites and recent removal are app-state `Set` mutations in RegularLow v7. The payload
//! builders below mirror the captured Web actions; vendor 0.9 supplies the generic schema-driven
//! sender, so no generated protobuf or vendor wire code is changed here.

use std::sync::Arc;

use log::{info, warn};
use whatsapp_rust::prelude::*;
use whatsapp_rust::schemas;

use crate::extract::Media;
use crate::protocol::Event as Out;
use crate::store::Store;
use crate::{Ctx, media, store, toast};

mod packs;
pub use packs::{discover, load_pack, load_store};

fn normalized_filehash(key: &str) -> Option<String> {
    let key = store::normalize_recent_key(key);
    store::sticker_file_hash(&key).map(|_| key)
}

/// The sticker row named by the panel, or another chat copy of the same plaintext file.
fn media_for(db: &Store, chat_id: &str, message_id: &str, key: &str) -> Option<Media> {
    let hash = store::sticker_file_hash(key)?;
    let direct = db
        .media(chat_id, message_id)
        .map(|(media, _)| media)
        .filter(|media| {
            media.media_type == "sticker"
                && (media.file_sha256.is_empty() || media.file_sha256 == hash)
        });
    let mut media = direct.or_else(|| db.sticker_copy_by_file_sha256(&hash))?;
    if media.file_sha256.is_empty() {
        media.file_sha256 = hash;
    }
    Some(media)
}

fn own_device_id(client: &Client) -> Option<u32> {
    let own = client.persistence_manager().get_device_snapshot();
    own.pn
        .as_ref()
        .or(own.lid.as_ref())
        .map(|jid| u32::from(jid.device))
}

/// The captured `generateFavoriteSyncMutation` value. Web does not put URL, file length, Lottie,
/// animation or emoji fields in this action. Its audio field is absent from waproto 0.9 and is
/// deliberately not invented here; audio is preserved through the chat-copy `#sound` row.
fn favorite_value(
    media: Option<&Media>,
    favorite: bool,
    device_id: u32,
    timestamp_ms: i64,
) -> Result<wa::SyncActionValue, String> {
    if favorite {
        let media = media.ok_or_else(|| "the sticker has no media details".to_string())?;
        if media.direct_path.is_empty()
            || media.media_key.is_empty()
            || media.file_enc_sha256.is_empty()
            || media.file_sha256.len() != 32
            || media.mimetype.is_empty()
            || media.width == 0
            || media.height == 0
        {
            return Err("the sticker's favorite media details are incomplete".into());
        }
    }
    let mut action = wa::sync_action_value::StickerAction::default();
    if let Some(media) = media {
        action.file_enc_sha256 = Some(media.file_enc_sha256.clone());
        action.media_key = Some(media.media_key.clone());
        action.mimetype = (!media.mimetype.is_empty()).then(|| media.mimetype.clone());
        action.height = (media.height != 0).then_some(media.height);
        action.width = (media.width != 0).then_some(media.width);
        action.direct_path = (!media.direct_path.is_empty()).then(|| media.direct_path.clone());
    } else {
        // Web's decodeB64(null -> "") produces present, empty byte fields on removal.
        action.file_enc_sha256 = Some(Vec::new());
        action.media_key = Some(Vec::new());
    }
    action.is_favorite = Some(favorite);
    action.device_id_hint = Some(device_id);
    let mut value = wa::SyncActionValue::default();
    value.sticker_action = MessageField::some(action);
    value.timestamp = Some(timestamp_ms);
    Ok(value)
}

/// The captured `generateRemoveStickerMutation` value: the entry timestamp inside the action,
/// and a fresh mutation timestamp outside it.
fn remove_recent_value(entry_timestamp_ms: i64, mutation_timestamp_ms: i64) -> wa::SyncActionValue {
    let mut action = wa::sync_action_value::RemoveRecentStickerAction::default();
    action.last_sticker_sent_ts = Some(entry_timestamp_ms);
    let mut value = wa::SyncActionValue::default();
    value.remove_recent_sticker_action = MessageField::some(action);
    value.timestamp = Some(mutation_timestamp_ms);
    value
}

fn failed(ctx: &Ctx, error: &str) {
    warn!("sticker mutation failed: {error}");
    toast(ctx, false, "toast.stickerCouldNotSync", &[]);
}

/// Star or unstar a sticker, applying the local collection only after WhatsApp accepts the write.
pub async fn set_favorite(
    ctx: &Ctx,
    client: &Arc<Client>,
    chat_id: String,
    message_id: String,
    key: String,
    favorite: bool,
) {
    let Some(key) = normalized_filehash(&key) else {
        failed(
            ctx,
            "a favorite needs the sticker's base64 SHA-256 file hash",
        );
        return;
    };
    let (media, sound) = {
        let db = ctx.db();
        let media = media_for(&db, &chat_id, &message_id, &key);
        let sound = if favorite {
            db.media(&chat_id, &store::sound_key(&message_id))
                .map(|(track, _)| track)
                .filter(|track| track.media_type == "sticker_audio")
                .or_else(|| {
                    store::sticker_file_hash(&key)
                        .and_then(|hash| db.sticker_audio_copy_by_file_sha256(&hash))
                })
        } else {
            None
        };
        (media, sound)
    };
    let Some(device_id) = own_device_id(client) else {
        failed(ctx, "the linked account has no self device ID");
        return;
    };
    let timestamp_ms = whatsapp_rust::wacore::time::now_millis();
    let value = match favorite_value(media.as_ref(), favorite, device_id, timestamp_ms) {
        Ok(value) => value,
        Err(error) => {
            failed(ctx, &error);
            return;
        }
    };
    if let Err(error) = client
        .send_app_state_action(&schemas::FAVORITE_STICKER, &[&key], &value)
        .await
    {
        failed(ctx, &error.to_string());
        return;
    }

    if favorite {
        let Some(mut media) = media else {
            failed(
                ctx,
                "the sticker media disappeared before it could be filed",
            );
            return;
        };
        media.media_key_timestamp = timestamp_ms;
        let audio_healed = {
            let db = ctx.db();
            db.set_favorite(&key, &media, timestamp_ms / 1000);
            sound
                .as_ref()
                .map(|track| db.heal_favorite_audio_from_copy(&media, track))
                .unwrap_or_default()
        };
        if !media.direct_path.is_empty() {
            let _ = ctx.media.send(media::Request {
                chat_id: store::FAVORITES.into(),
                message_id: key.clone(),
                force: false,
            });
        }
        for healed in audio_healed {
            let _ = ctx.media.send(media::Request {
                chat_id: store::FAVORITES.into(),
                message_id: store::sound_key(&healed),
                force: false,
            });
        }
    } else {
        ctx.db().remove_favorite(&key);
    }
    info!(
        "sticker favorite={favorite} synced: {}",
        &key[..key.len().min(12)]
    );
    ctx.send(Out::StickersChanged);
}

/// Remove a recent sticker with the same timestamp boundary as Web's incoming mutation handler.
pub async fn remove_recent(ctx: &Ctx, client: &Arc<Client>, key: String) {
    let Some(key) = normalized_filehash(&key) else {
        failed(
            ctx,
            "recent removal needs the sticker's base64 SHA-256 file hash",
        );
        return;
    };
    let Some(entry_timestamp_ms) = ctx.db().recent_sticker_timestamp(&key) else {
        ctx.send(Out::StickersChanged);
        return;
    };
    let value = remove_recent_value(
        entry_timestamp_ms,
        whatsapp_rust::wacore::time::now_millis(),
    );
    if let Err(error) = client
        .send_app_state_action(&schemas::REMOVE_RECENT_STICKER, &[&key], &value)
        .await
    {
        failed(ctx, &error.to_string());
        return;
    }
    ctx.db()
        .remove_recent_sticker(&key, Some(entry_timestamp_ms));
    info!("recent sticker removed: {}", &key[..key.len().min(12)]);
    ctx.send(Out::StickersChanged);
}

#[cfg(test)]
mod tests {
    use super::*;

    fn media() -> Media {
        Media {
            media_type: "sticker",
            direct_path: "/cdn/sticker.enc".into(),
            media_key: vec![7; 32],
            file_sha256: vec![8; 32],
            file_enc_sha256: vec![9; 32],
            file_length: 123,
            mimetype: "image/webp".into(),
            width: 512,
            height: 512,
            url: "https://example.invalid/sticker".into(),
            animated: true,
            is_lottie: true,
            emojis: vec!["😀".into()],
            ..Default::default()
        }
    }

    #[test]
    fn favorite_mutation_matches_the_captured_web_fields() {
        let value =
            favorite_value(Some(&media()), true, 7, 1_700_000_000_123).expect("complete media");
        assert_eq!(value.timestamp, Some(1_700_000_000_123));
        let action = value.sticker_action.as_option().expect("stickerAction");
        assert_eq!(action.file_enc_sha256.as_deref(), Some(&[9u8; 32][..]));
        assert_eq!(action.media_key.as_deref(), Some(&[7u8; 32][..]));
        assert_eq!(action.mimetype.as_deref(), Some("image/webp"));
        assert_eq!((action.width, action.height), (Some(512), Some(512)));
        assert_eq!(action.direct_path.as_deref(), Some("/cdn/sticker.enc"));
        assert_eq!(action.is_favorite, Some(true));
        assert_eq!(action.device_id_hint, Some(7));
        assert_eq!(
            action.url, None,
            "Web's favorite builder does not carry URL"
        );
        assert_eq!(action.file_length, None);
        assert_eq!(action.is_lottie, None);
    }

    #[test]
    fn unstar_is_a_set_with_false_and_star_rejects_incomplete_media() {
        let value = favorite_value(None, false, 3, 1234).expect("removal needs no download fields");
        let action = value.sticker_action.as_option().expect("stickerAction");
        assert_eq!(action.is_favorite, Some(false));
        assert_eq!(action.device_id_hint, Some(3));
        assert_eq!(action.file_enc_sha256.as_deref(), Some(&[][..]));
        assert_eq!(action.media_key.as_deref(), Some(&[][..]));
        assert_eq!(action.direct_path, None);

        let incomplete = Media {
            media_type: "sticker",
            file_sha256: vec![8; 32],
            ..Default::default()
        };
        assert!(favorite_value(Some(&incomplete), true, 3, 1234).is_err());
    }

    #[test]
    fn remove_recent_uses_the_entry_timestamp_inside_the_action() {
        let value = remove_recent_value(1_700_000_000_000, 1_700_000_000_500);
        assert_eq!(value.timestamp, Some(1_700_000_000_500));
        let action = value
            .remove_recent_sticker_action
            .as_option()
            .expect("removeRecentStickerAction");
        assert_eq!(action.last_sticker_sent_ts, Some(1_700_000_000_000));
    }

    #[test]
    fn vendor_schemas_are_regular_low_version_seven() {
        for schema in [&schemas::FAVORITE_STICKER, &schemas::REMOVE_RECENT_STICKER] {
            assert_eq!(schema.collection.as_str(), "regular_low");
            assert_eq!(schema.version, 7);
        }
        assert_eq!(schemas::FAVORITE_STICKER.name, "favoriteSticker");
        assert_eq!(schemas::REMOVE_RECENT_STICKER.name, "removeRecentSticker");
    }
}
