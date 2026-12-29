//! Attachment downloads: decrypted into <data>\media\<chat>\<message>.<ext>, three at a
//! time, each message fetched once.
//!
//! Newest request first: opening another chat (or scrolling) puts what is on screen now
//! ahead of whatever was queued before. Links older than a few weeks have expired on the
//! CDN (403/404/410); the phone is then asked to upload the file again, and the download
//! retried from the new path. Rate limits (429) back off and retry.

use std::collections::HashSet;
use std::path::Path;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use log::{info, warn};
use tokio::sync::{Notify, mpsc};
use whatsapp_rust::ErrorChainExt;
use whatsapp_rust::download::{ClientDownloadError, DownloadCause, DownloadLimits, DownloadParams, MediaType};
use whatsapp_rust::prelude::*;
use whatsapp_rust::wacore::error::BoxedErrorSource;
use whatsapp_rust::wacore::media_retry::MediaRetryResult;
use whatsapp_rust::{MediaReuploadError, MediaReuploadRequest};

use crate::Ctx;
use crate::extract::Media;
use crate::protocol::Event as Out;

const WORKERS: usize = 3;

/// Marks an attachment the phone no longer has, so it isn't asked again every launch.
pub(crate) const GONE: &str = "!gone";

pub struct Request {
    pub chat_id: String,
    pub message_id: String,
    /// "Retry download": also try attachments already known to be gone.
    pub force: bool,
}

#[derive(Default)]
struct Queue {
    stack: Mutex<Vec<Request>>,
    /// Queued or downloading: (chat, message).
    known: Mutex<HashSet<(String, String)>>,
    ready: Notify,
}

pub fn spawn(ctx: Ctx, client: Arc<Client>, mut rx: mpsc::UnboundedReceiver<Request>) {
    let queue = Arc::new(Queue::default());

    let feeder = Arc::clone(&queue);
    tokio::spawn(async move {
        while let Some(req) = rx.recv().await {
            let key = (req.chat_id.clone(), req.message_id.clone());
            if !lock(&feeder.known).insert(key) {
                continue; // already queued or downloading; its result reaches the UI anyway
            }
            lock(&feeder.stack).push(req);
            feeder.ready.notify_one();
        }
    });

    for _ in 0..WORKERS {
        let (ctx, client, queue) = (ctx.clone(), Arc::clone(&client), Arc::clone(&queue));
        tokio::spawn(async move {
            loop {
                let next = lock(&queue.stack).pop();
                let Some(req) = next else {
                    queue.ready.notified().await;
                    continue;
                };
                let result = fetch(&ctx, &client, &req).await;
                lock(&queue.known).remove(&(req.chat_id.clone(), req.message_id.clone()));
                match result {
                    Ok(path) => ctx.send(Out::Media { chat_id: req.chat_id, message_id: req.message_id, path }),
                    Err(reason) => {
                        warn!("media download failed for {}/{}: {reason}", req.chat_id, req.message_id);
                        ctx.send(Out::MediaFailed { chat_id: req.chat_id, message_id: req.message_id, reason });
                    }
                }
            }
        });
    }
}

fn lock<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|p| p.into_inner())
}

pub fn clear_cache(ctx: &Ctx) {
    let _ = std::fs::remove_dir_all(ctx.data_dir.join("media"));
}

/// Downloads now, outside the queue (a panel sticker about to be sent).
pub async fn fetch_now(
    ctx: &Ctx,
    client: &Arc<Client>,
    chat_id: &str,
    message_id: &str,
) -> Result<String, String> {
    fetch(
        ctx,
        client,
        &Request {
            chat_id: chat_id.into(),
            message_id: message_id.into(),
            force: false,
        },
    )
    .await
}

async fn fetch(ctx: &Ctx, client: &Arc<Client>, req: &Request) -> Result<String, String> {
    let (mut media, cached) = ctx.db().media(&req.chat_id, &req.message_id).ok_or("no attachment")?;
    if cached == GONE && !req.force {
        // A favourite's link is gone for good (app state, and no message to ask the phone
        // about); the copy that came in a chat is the way back.
        return match recover_sticker(ctx, client, req, &media).await {
            Some(path) => Ok(path),
            None => Err("no longer on your phone".into()),
        };
    }
    if !cached.is_empty() && cached != GONE && Path::new(&cached).exists() {
        return Ok(cached);
    }

    let mut reuploaded = false;
    let mut rate_limited = 0u32;
    let bytes = loop {
        match download(client, &media).await {
            Ok(bytes) => break bytes,
            Err(e) => {
                // The CDN rejected the reference (401/403/404/410): the direct path has expired.
                let expired = matches!(e, ClientDownloadError::ReferenceRejected(_));
                let detail = format!("{e}");
                if expired
                    && !reuploaded
                    && !crate::channels::is_channel(&req.chat_id)
                    && !crate::store::is_sticker_collection(&req.chat_id)
                {
                    reuploaded = true;
                    match reupload(ctx, client, req, &media.media_key).await {
                        Ok(path) => {
                            accept_reupload(&mut media, path);
                            continue;
                        }
                        Err(Reupload::Gone) => {
                            if let Some(path) = recover_sticker(ctx, client, req, &media).await {
                                return Ok(path);
                            }
                            ctx.db().set_media_path(&req.chat_id, &req.message_id, GONE);
                            return Err("no longer on your phone".into());
                        }
                        Err(Reupload::NoAnswer) => {
                            if let Some(path) = recover_sticker(ctx, client, req, &media).await {
                                return Ok(path);
                            }
                            return Err("expired, and your phone didn't send it again".into());
                        }
                    }
                }
                // Rate limits (429) back off and retry.
                let throttled = e.http_status() == Some(429) || e.sources().any(|c| c.to_string().contains("rate-overlimit"));
                if throttled && rate_limited < 4 {
                    rate_limited += 1;
                    tokio::time::sleep(Duration::from_secs(2u64.pow(rate_limited))).await; // 2, 4, 8, 16 s
                    continue;
                }
                if let Some(path) = recover_sticker(ctx, client, req, &media).await {
                    return Ok(path);
                }
                // The CDN answered but the file failed validation: the reference is dead (an
                // expired link serves an error page that decrypts to garbage). Remember it so
                // the next ask goes straight to copy recovery instead of trying every host again.
                if crate::store::is_sticker_collection(&req.chat_id)
                    && detail.contains("media_validation: true")
                {
                    ctx.db().set_media_path(&req.chat_id, &req.message_id, GONE);
                }
                return Err(detail);
            }
        }
    };

    save(ctx, &req.chat_id, &req.message_id, &media, &bytes)
}

/// Keeps the decrypted file where the app stores attachments, and records it on the message.
fn save(ctx: &Ctx, chat_id: &str, message_id: &str, media: &Media, bytes: &[u8]) -> Result<String, String> {
    let dir = ctx.data_dir.join("media").join(file_safe(chat_id));
    std::fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
    let detected = crate::media_sniff::detect(bytes);
    let declared = media.mimetype.split(';').next().unwrap_or("").trim();
    let agrees = detected.mime.is_some_and(|mime| declared.eq_ignore_ascii_case(mime));
    if detected.mime.is_some() && !agrees && !crate::media_sniff::category_matches(media.media_type, detected.category) {
        warn!(
            "received {}/{} declares {} as {}, but its bytes look like {:?}",
            chat_id,
            message_id,
            media.mimetype,
            media.media_type,
            detected.mime
        );
    }
    let extension = crate::media_sniff::extension(&media.mimetype, media.media_type, detected);
    let path = dir.join(format!("{}.{}", file_safe(message_id), extension));
    std::fs::write(&path, bytes).map_err(|e| e.to_string())?;
    if media.file_sha256.is_empty() {
        use sha2::Digest;
        ctx.db().set_file_sha256(chat_id, message_id, &sha2::Sha256::digest(bytes));
    }
    let path = path.to_string_lossy().into_owned();
    ctx.db().set_media_path(chat_id, message_id, &path);
    Ok(path)
}

/// A panel sticker has no message of its own for the phone to reupload. When its CDN link expires,
/// a matching chat copy can supply the bytes; the panel collection keeps its own saved file.
async fn recover_sticker(
    ctx: &Ctx,
    client: &Arc<Client>,
    req: &Request,
    media: &Media,
) -> Option<String> {
    if !crate::store::is_sticker_collection(&req.chat_id) {
        return None;
    }
    // Match a chat copy by encrypted hash, plaintext hash, or the panel key itself (base64 SHA-256).
    let mut plain: Vec<Vec<u8>> = Vec::new();
    if !media.file_sha256.is_empty() {
        plain.push(media.file_sha256.clone());
    } else if let Some(hash) = crate::store::sticker_file_hash(&req.message_id) {
        plain.push(hash);
    }
    let (chat, message, path) = (if media.file_enc_sha256.is_empty() {
        None
    } else {
        ctx.db().sticker_copy(&media.file_enc_sha256)
    })
    .or_else(|| plain.iter().find_map(|h| ctx.db().sticker_copy_by_plain_hash(h)))?;
    let bytes = if !path.is_empty() && Path::new(&path).exists() {
        std::fs::read(&path).ok()?
    } else {
        let copy = Request { chat_id: chat.clone(), message_id: message.clone(), force: false };
        std::fs::read(Box::pin(fetch(ctx, client, &copy)).await.ok()?).ok()?
    };
    let saved = save(ctx, &req.chat_id, &req.message_id, media, &bytes).ok()?;
    info!(
        "panel sticker {}/{} recovered from its copy in {chat}",
        req.chat_id, req.message_id
    );
    Some(saved)
}

/// The retry is already in flight: the store write alone would not change the params built from
/// this in-memory row, so mark it here as well as in `set_direct_path`.
fn accept_reupload(media: &mut Media, direct_path: String) {
    media.direct_path = direct_path;
    media.reuploaded = true;
}

fn params(media: &Media) -> Result<DownloadParams, ClientDownloadError> {
    let media_type = match media.media_type {
        "image" => MediaType::Image,
        "video" => MediaType::Video,
        // A sticker's sound is an audio file and is keyed as one: WhatsApp derives the decryption
        // key from the kind, so filing it under the sticker's own kind (or falling through to a
        // document) decrypts it to bytes whose hash is wrong — which is what "media_validation"
        // in the log meant for every track before this.
        "audio" | "sticker_audio" => MediaType::Audio,
        "sticker" => MediaType::Sticker,
        _ => MediaType::Document,
    };
    let params = if media.media_key.is_empty() {
        // A channel's post: the file is on the CDN as it is.
        DownloadParams::plaintext(
            &media.direct_path,
            &media.file_sha256,
            media.file_length,
            media_type,
        )
    } else if media.reuploaded {
        // The phone's new ciphertext need not match the message's old encrypted hash. The media
        // key HMAC and plaintext hash still authenticate the downloaded file.
        DownloadParams::reupload(
            &media.direct_path,
            &media.media_key,
            &media.file_sha256,
            media.file_length,
            media_type,
        )
    } else {
        DownloadParams::encrypted(
            &media.direct_path,
            &media.media_key,
            &media.file_sha256,
            &media.file_enc_sha256,
            media.file_length,
            media_type,
        )
    };
    params.map_err(|e| {
        ClientDownloadError::Preparation(BoxedErrorSource::new(DownloadCause::from(e)))
    })
}

async fn download(client: &Client, media: &Media) -> Result<Vec<u8>, ClientDownloadError> {
    client
        .download(&params(media)?, DownloadLimits::default())
        .await
}

enum Reupload {
    /// The phone doesn't have the file any more, or turned the request down.
    Gone,
    /// No answer (phone offline, not linked...); a later retry may work.
    NoAnswer,
}

/// Asks the phone to upload an expired attachment again; the new CDN path is stored. 1:1 chats are
/// known by number and by LID; if the phone doesn't find the message under one, the other is tried.
///
/// The receipt and its answer are the library's (`Client::media_reupload`): 0.9 addresses it to the
/// account's own LID, where 0.7 used this device's `number:device@…`, which never reached the phone
/// — every request timed out, and this file built the stanza by hand to get round it. The library
/// also settles the phone's `server-error` ACK before waiting for the `mediaretry` notification,
/// and shares one request between callers that ask for the same message.
async fn reupload(ctx: &Ctx, client: &Client, req: &Request, media_key: &[u8]) -> Result<String, Reupload> {
    let (message, jids) = {
        let db = ctx.db();
        (db.message(&req.chat_id, &req.message_id), db.chat_jids(&req.chat_id))
    };
    let message = message.ok_or(Reupload::Gone)?;
    // WhatsApp's media key is 32 bytes; anything else is not the key of a file that can be fetched.
    let Ok(media_key) = <[u8; 32]>::try_from(media_key) else { return Err(Reupload::Gone) };
    let is_group = req.chat_id.ends_with("@g.us");
    let participant: Option<Jid> = (is_group && !message.from_me).then(|| message.sender.parse().ok()).flatten();

    let mut refused = false;
    for jid in jids.iter().filter_map(|j| j.parse::<Jid>().ok()) {
        // Not an id the wire can address (a malformed one): there is nothing to ask the phone about.
        let Some(target) = crate::actions::msg_ref(&jid, &req.message_id, participant.as_ref(), message.from_me) else {
            continue;
        };
        let request = MediaReuploadRequest { target, media_key: &media_key };
        match client.media_reupload().request(&request).await {
            Ok(MediaRetryResult::Success { direct_path, .. }) => {
                info!("phone re-uploaded {}/{}", req.chat_id, req.message_id);
                ctx.db().set_direct_path(&req.chat_id, &req.message_id, &direct_path);
                return Ok(direct_path);
            }
            // A receipt the phone turned down: it doesn't have the file any more.
            Err(MediaReuploadError::Rejected { code, .. }) => {
                warn!("re-upload of {}/{} under {jid} refused (code {code:?})", req.chat_id, req.message_id);
                refused = true;
            }
            Ok(other) => {
                warn!("re-upload of {}/{} under {jid}: {other:?}", req.chat_id, req.message_id);
                refused = true;
            }
            // The phone never answered (offline, not linked): asking under its other id now would
            // only wait again.
            Err(error @ (MediaReuploadError::Timeout { .. } | MediaReuploadError::Cancelled { .. })) => {
                warn!("re-upload of {}/{} under {jid}: {error}", req.chat_id, req.message_id);
                return Err(Reupload::NoAnswer);
            }
            // A store or transport failure says nothing about the file: another id may still work.
            Err(error) => warn!("re-upload of {}/{} under {jid} failed: {error}", req.chat_id, req.message_id),
        }
    }
    Err(if refused { Reupload::Gone } else { Reupload::NoAnswer })
}

fn file_safe(s: &str) -> String {
    s.chars().map(|c| if c.is_ascii_alphanumeric() || c == '-' || c == '.' { c } else { '_' }).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use whatsapp_rust::download::Downloadable as _;

    fn sticker(reuploaded: bool) -> Media {
        Media {
            media_type: "sticker",
            direct_path: "/reuploaded/sticker.enc".into(),
            media_key: vec![7; 32],
            file_sha256: vec![8; 32],
            file_enc_sha256: vec![9; 32],
            file_length: 123,
            mimetype: "image/webp".into(),
            reuploaded,
            ..Default::default()
        }
    }

    #[test]
    fn reupload_keeps_authentication_but_not_the_old_ciphertext_hash() {
        let params = params(&sticker(true)).expect("valid reupload metadata");
        assert!(!params.requires_encrypted_hash());
        assert_eq!(params.file_enc_sha256(), None);
        assert_eq!(params.direct_path(), Some("/reuploaded/sticker.enc"));
        assert_eq!(params.media_key(), Some(&[7u8; 32][..]));
        assert_eq!(params.file_sha256(), Some(&[8u8; 32][..]));
        assert_eq!(params.file_length(), Some(123));
    }

    #[test]
    fn the_in_flight_retry_uses_the_reuploaded_params() {
        let mut media = sticker(false);
        accept_reupload(&mut media, "/reuploaded/sticker.enc".into());
        let params = params(&media).expect("the active row changed with the store write");
        assert!(media.reuploaded);
        assert!(!params.requires_encrypted_hash());
        assert_eq!(params.file_enc_sha256(), None);
    }

    #[test]
    fn ordinary_download_still_requires_the_encrypted_hash() {
        let params = params(&sticker(false)).expect("valid encrypted metadata");
        assert!(params.requires_encrypted_hash());
        assert_eq!(params.file_enc_sha256(), Some(&[9u8; 32][..]));
    }

    #[test]
    fn lottie_uses_its_real_file_extension() {
        let detected = crate::media_sniff::detect(&[0x1f, 0x8b]);
        assert_eq!(crate::media_sniff::extension("application/was", "sticker", detected), "tgs");
    }
}
