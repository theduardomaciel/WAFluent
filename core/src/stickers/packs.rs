//! First-party sticker-pack HTTP, wire parsing, storage and response caching.
//!
//! Shapes come from captured `WAWebFetchFirstPartyStickerPacksAction`. Every category returns a
//! JSON array. Store returns metadata, single-pack uses element zero, and discovery additionally
//! maps each element's `stickers`. No live response is assumed in tests.

use std::collections::VecDeque;
use std::sync::{Arc, LazyLock, Mutex};

use log::warn;
use serde::Deserialize;
use serde_json::Value;
use whatsapp_rust::prelude::*;

use crate::extract::Media;
use crate::protocol::{Event as Out, StickerDto, StickerPackDto};
use crate::store::Store;
use crate::{Ctx, store};

const ENDPOINT: &str = "https://static.whatsapp.net/sticker";
const MAX_BODY_BYTES: u64 = 8 * 1024 * 1024;
const MAX_PACKS: usize = 100;
const MAX_ITEMS_PER_PACK: usize = 100;
const MAX_DISCOVERY_PACKS: u32 = 20;
const CACHE_ENTRIES: usize = 4;

#[derive(Debug, Deserialize)]
struct PackWire {
    #[serde(default, rename = "sticker-pack-id")]
    id: Option<String>,
    #[serde(default)]
    name: Option<String>,
    #[serde(default)]
    publisher: Option<String>,
    #[serde(default)]
    description: Option<String>,
    #[serde(default, rename = "file-size", deserialize_with = "de_u64_opt")]
    file_size: Option<u64>,
    #[serde(default, rename = "image-data-hash")]
    image_data_hash: Option<String>,
    #[serde(default, deserialize_with = "de_i32")]
    animated: i32,
    #[serde(default, deserialize_with = "de_i32")]
    lottie: i32,
    #[serde(default, deserialize_with = "de_i32")]
    premium: i32,
    #[serde(default, rename = "preview-image-ids", deserialize_with = "de_strings")]
    preview_image_ids: Vec<String>,
    #[serde(default, rename = "tray-image-id")]
    tray_image_id: Option<String>,
    // Captured Web carries this field but does not decode it here. Keep it out of the DTO rather
    // than guessing at its encoding; tray-image-id/preview IDs/first item are the tray fallback.
    #[serde(default, rename = "tray-image-preview")]
    _tray_image_preview: Option<Value>,
    #[serde(default)]
    stickers: Vec<ItemWire>,
}

#[derive(Debug, Deserialize)]
struct ItemWire {
    #[serde(default)]
    mimetype: Option<String>,
    #[serde(default)]
    width: Option<u32>,
    #[serde(default)]
    height: Option<u32>,
    #[serde(default, deserialize_with = "de_strings")]
    emojis: Vec<String>,
    #[serde(default, rename = "file-hash")]
    file_hash: Option<String>,
    #[serde(default, rename = "direct-path")]
    direct_path: Option<String>,
    #[serde(default, rename = "media-key")]
    media_key: Option<String>,
    #[serde(default)]
    url: Option<String>,
    #[serde(default, rename = "enc-file-hash")]
    enc_file_hash: Option<String>,
    #[serde(default, rename = "file-size", deserialize_with = "de_u64_opt")]
    file_size: Option<u64>,
    #[serde(default, rename = "accessibility-text")]
    accessibility_text: Option<String>,
}

fn de_i32<'de, D>(deserializer: D) -> Result<i32, D::Error>
where
    D: serde::Deserializer<'de>,
{
    let value = Value::deserialize(deserializer)?;
    let parsed = match value {
        Value::Null => 0,
        Value::Bool(value) => i32::from(value),
        Value::Number(value) => value
            .as_i64()
            .and_then(|value| i32::try_from(value).ok())
            .ok_or_else(|| serde::de::Error::custom("integer is outside the i32 range"))?,
        Value::String(value) if value.is_empty() => 0,
        Value::String(value) => value
            .parse()
            .map_err(|_| serde::de::Error::custom("expected an integer or integer string"))?,
        _ => return Err(serde::de::Error::custom("expected an integer")),
    };
    Ok(parsed)
}

fn de_u64_opt<'de, D>(deserializer: D) -> Result<Option<u64>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    match Value::deserialize(deserializer)? {
        Value::Null => Ok(None),
        Value::Number(value) => value
            .as_u64()
            .map(Some)
            .ok_or_else(|| serde::de::Error::custom("expected an unsigned integer")),
        Value::String(value) if value.is_empty() => Ok(None),
        Value::String(value) => value
            .parse()
            .map(Some)
            .map_err(|_| serde::de::Error::custom("expected an unsigned integer string")),
        _ => Err(serde::de::Error::custom("expected an unsigned integer")),
    }
}

fn de_strings<'de, D>(deserializer: D) -> Result<Vec<String>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    match Value::deserialize(deserializer)? {
        Value::Null => Ok(Vec::new()),
        Value::Array(values) => Ok(values
            .into_iter()
            .filter_map(|value| value.as_str().map(str::to_string))
            .collect()),
        Value::String(value) => Ok(vec![value]),
        _ => Err(serde::de::Error::custom("expected a string array")),
    }
}

fn decode_b64(value: Option<&str>, field: &str) -> Result<Vec<u8>, String> {
    use base64::Engine as _;
    use base64::engine::general_purpose::{STANDARD, URL_SAFE, URL_SAFE_NO_PAD};
    let Some(value) = value.filter(|value| !value.is_empty()) else {
        return Ok(Vec::new());
    };
    STANDARD
        .decode(value)
        .or_else(|_| URL_SAFE.decode(value))
        .or_else(|_| URL_SAFE_NO_PAD.decode(value))
        .map_err(|_| format!("pack item has invalid base64 in {field}"))
}

fn valid_pack_id(id: &str) -> Result<(), String> {
    if id.is_empty()
        || id.len() > 128
        || id.chars().any(|c| c.is_control() || c == '/' || c == '\\')
    {
        return Err("invalid sticker pack id".into());
    }
    Ok(())
}

fn parse_array(body: &[u8]) -> Result<Vec<PackWire>, String> {
    let packs: Vec<PackWire> = serde_json::from_slice(body).map_err(|error| error.to_string())?;
    if packs.is_empty() {
        return Err("the sticker endpoint returned an empty array".into());
    }
    if packs.len() > MAX_PACKS {
        return Err(format!(
            "the sticker endpoint returned more than {MAX_PACKS} packs"
        ));
    }
    if packs
        .iter()
        .any(|pack| pack.stickers.len() > MAX_ITEMS_PER_PACK)
    {
        return Err(format!(
            "a sticker pack returned more than {MAX_ITEMS_PER_PACK} items"
        ));
    }
    Ok(packs)
}

fn item_media(item: &ItemWire, pack: &PackWire) -> Result<(String, Media), String> {
    let raw_hash = item
        .file_hash
        .as_deref()
        .ok_or_else(|| "pack item has no file-hash".to_string())?;
    let file_sha256 = decode_b64(Some(raw_hash), "file-hash")?;
    if file_sha256.len() != 32 {
        return Err("pack item file-hash is not a SHA-256".into());
    }
    let key = store::normalize_recent_key(raw_hash);
    let mimetype = item.mimetype.clone().unwrap_or_else(|| {
        if pack.lottie == 1 {
            "application/was".into()
        } else {
            "image/webp".into()
        }
    });
    Ok((
        key,
        Media {
            media_type: "sticker",
            direct_path: item.direct_path.clone().unwrap_or_default(),
            media_key: decode_b64(item.media_key.as_deref(), "media-key")?,
            file_sha256,
            file_enc_sha256: decode_b64(item.enc_file_hash.as_deref(), "enc-file-hash")?,
            file_length: item.file_size.unwrap_or(0),
            mimetype,
            width: item.width.unwrap_or(0),
            height: item.height.unwrap_or(0),
            url: item.url.clone().unwrap_or_default(),
            media_key_timestamp: 0,
            animated: pack.animated == 1,
            is_lottie: pack.lottie == 1,
            emojis: item.emojis.clone(),
            accessibility_label: item.accessibility_text.clone().unwrap_or_default(),
            premium: pack.premium,
            ..Default::default()
        },
    ))
}

fn pack_dto(db: &Store, pack: &PackWire, include_items: bool) -> Result<StickerPackDto, String> {
    let id = pack.id.as_deref().unwrap_or_default();
    valid_pack_id(id)?;
    let collection = store::pack_collection(id);
    let mut stickers = Vec::new();
    if include_items {
        for item in &pack.stickers {
            let (key, media) = item_media(item, pack)?;
            db.upsert_sticker_media(&collection, &key, &media);
            let path = db.media(&collection, &key).and_then(|(_, path)| {
                (!path.is_empty()
                    && path != crate::media::GONE
                    && std::path::Path::new(&path).exists())
                .then_some(path)
            });
            stickers.push(StickerDto {
                chat_id: collection.clone(),
                message_id: key.clone(),
                width: media.width,
                height: media.height,
                path,
                id: key,
                ts: 0,
                weight: None,
                animated: media.animated,
                lottie: media.is_lottie,
                has_audio: false,
                pack_id: Some(id.to_string()),
                emojis: media.emojis.clone(),
            });
        }
    }
    Ok(StickerPackDto {
        id: id.to_string(),
        name: pack.name.clone().unwrap_or_default(),
        publisher: pack.publisher.clone().unwrap_or_default(),
        description: pack.description.clone(),
        file_size: pack.file_size.unwrap_or(0),
        image_data_hash: pack.image_data_hash.clone(),
        animated: pack.animated == 1,
        lottie: pack.lottie == 1,
        premium: pack.premium,
        preview_image_ids: pack.preview_image_ids.clone(),
        tray_image_id: pack.tray_image_id.clone(),
        stickers,
    })
}

fn parse_response(db: &Store, body: &[u8], kind: &str) -> Result<Vec<StickerPackDto>, String> {
    let wire = parse_array(body)?;
    match kind {
        "store" => wire.iter().map(|pack| pack_dto(db, pack, false)).collect(),
        "pack" => pack_dto(db, &wire[0], true).map(|pack| vec![pack]),
        "discovery" => wire.iter().map(|pack| pack_dto(db, pack, true)).collect(),
        _ => Err(format!("unknown sticker pack response kind {kind}")),
    }
}

fn percent_encode(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    for byte in value.bytes() {
        if byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'.' | b'_' | b'~') {
            out.push(char::from(byte));
        } else {
            out.push_str(&format!("%{byte:02X}"));
        }
    }
    out
}

fn url(params: &[(&str, &str)]) -> String {
    let mut url = format!("{ENDPOINT}?lottie=1");
    for (key, value) in params {
        url.push('&');
        url.push_str(&percent_encode(key));
        url.push('=');
        url.push_str(&percent_encode(value));
    }
    url
}

fn store_url(locale: &str, country: &str) -> String {
    url(&[
        ("cat", "sticker_store_data"),
        ("id", "all"),
        ("lg", locale),
        ("country", country),
    ])
}

fn pack_url(id: &str, locale: &str) -> String {
    url(&[("cat", "sticker_pack_data"), ("id", id), ("lg", locale)])
}

fn discovery_url(locale: &str, country: &str, pack_count: u32, sticker_count: u32) -> String {
    let packs = pack_count.to_string();
    let stickers = sticker_count.to_string();
    url(&[
        ("cat", "suggest_sticker_packs"),
        ("lg", locale),
        ("country", country),
        ("pack_num_limit", &packs),
        ("num_in_pack", &stickers),
    ])
}

fn normalize_locale(locale: &str) -> String {
    let ascii: String = locale
        .trim()
        .chars()
        .map(|c| if c == '_' { '-' } else { c })
        .filter(|c| c.is_ascii_alphanumeric() || *c == '-')
        .collect();
    let mut parts = ascii.split('-').filter(|part| !part.is_empty());
    let Some(language) = parts.next() else {
        return "en".into();
    };
    let mut normalized = language.to_lowercase();
    for part in parts {
        normalized.push('-');
        if part.len() == 2 && part.chars().all(|c| c.is_ascii_alphabetic()) {
            normalized.push_str(&part.to_uppercase());
        } else {
            normalized.push_str(part);
        }
    }
    normalized.truncate(35);
    normalized
}

fn phone_country(client: &Client) -> String {
    let own = client.persistence_manager().get_device_snapshot();
    own.pn
        .as_ref()
        .or(own.lid.as_ref())
        .and_then(|jid| store::phone_region(jid.user.as_str()))
        .unwrap_or_else(|| "default".into())
}

#[derive(Default)]
struct ResponseCache {
    entries: VecDeque<(String, Vec<StickerPackDto>)>,
}

impl ResponseCache {
    fn get(&mut self, key: &str) -> Option<Vec<StickerPackDto>> {
        let index = self
            .entries
            .iter()
            .position(|(candidate, _)| candidate == key)?;
        let entry = self.entries.remove(index)?;
        let packs = entry.1.clone();
        self.entries.push_back(entry);
        Some(packs)
    }

    fn put(&mut self, key: String, packs: Vec<StickerPackDto>) {
        if let Some(index) = self
            .entries
            .iter()
            .position(|(candidate, _)| candidate == &key)
        {
            self.entries.remove(index);
        }
        self.entries.push_back((key, packs));
        while self.entries.len() > CACHE_ENTRIES {
            self.entries.pop_front();
        }
    }
}

static CACHE: LazyLock<Mutex<ResponseCache>> =
    LazyLock::new(|| Mutex::new(ResponseCache::default()));

fn lock<T>(mutex: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    mutex
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

fn fetch_json(url: &str) -> Result<Vec<u8>, String> {
    let mut response = ureq::get(url).call().map_err(|error| error.to_string())?;
    response
        .body_mut()
        .with_config()
        .limit(MAX_BODY_BYTES)
        .read_to_vec()
        .map_err(|error| error.to_string())
}

async fn execute(ctx: &Ctx, request_id: String, kind: &'static str, url: String) {
    let cached = lock(&CACHE).get(&url);
    if let Some(packs) = cached {
        ctx.send(Out::StickerPacks {
            request_id: request_id.clone(),
            kind,
            packs,
            cached: true,
        });
    }
    let work_ctx = ctx.clone();
    let work_url = url.clone();
    let result = tokio::task::spawn_blocking(move || -> Result<Vec<StickerPackDto>, String> {
        let body = fetch_json(&work_url)?;
        let db = work_ctx.db();
        parse_response(&db, &body, kind)
    })
    .await;
    match result {
        Ok(Ok(packs)) => {
            lock(&CACHE).put(url, packs.clone());
            ctx.send(Out::StickerPacks {
                request_id,
                kind,
                packs,
                cached: false,
            });
        }
        Ok(Err(error)) => {
            warn!("sticker pack {kind} request failed: {error}");
            ctx.send(Out::StickerPacksFailed {
                request_id,
                kind,
                reason: error,
            });
        }
        Err(error) => {
            warn!("sticker pack {kind} task failed: {error}");
            ctx.send(Out::StickerPacksFailed {
                request_id,
                kind,
                reason: error.to_string(),
            });
        }
    }
}

pub async fn load_store(ctx: &Ctx, client: &Arc<Client>, request_id: String, locale: String) {
    let locale = normalize_locale(&locale);
    let country = phone_country(client);
    execute(ctx, request_id, "store", store_url(&locale, &country)).await;
}

pub async fn load_pack(
    ctx: &Ctx,
    _client: &Arc<Client>,
    request_id: String,
    id: String,
    locale: String,
) {
    if let Err(error) = valid_pack_id(&id) {
        ctx.send(Out::StickerPacksFailed {
            request_id,
            kind: "pack",
            reason: error,
        });
        return;
    }
    let locale = normalize_locale(&locale);
    execute(ctx, request_id, "pack", pack_url(&id, &locale)).await;
}

pub async fn discover(
    ctx: &Ctx,
    client: &Arc<Client>,
    request_id: String,
    locale: String,
    pack_count: u32,
    sticker_count: u32,
) {
    let locale = normalize_locale(&locale);
    let country = phone_country(client);
    let pack_count = pack_count.clamp(1, MAX_DISCOVERY_PACKS);
    let sticker_count = sticker_count.clamp(1, MAX_ITEMS_PER_PACK as u32);
    execute(
        ctx,
        request_id,
        "discovery",
        discovery_url(&locale, &country, pack_count, sticker_count),
    )
    .await;
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::Engine as _;
    use serde_json::json;

    fn fixture() -> Vec<u8> {
        let encode = |byte| base64::engine::general_purpose::STANDARD.encode([byte; 32]);
        serde_json::to_vec(&json!([{
            "sticker-pack-id": "P1",
            "name": "Cats",
            "publisher": "WhatsApp",
            "description": "A pack",
            "file-size": "1234",
            "image-data-hash": "image-hash",
            "animated": 1,
            "lottie": 0,
            "premium": "7",
            "preview-image-ids": ["preview", 4],
            "tray-image-id": "tray",
            "tray-image-preview": {"not":"decoded"},
            "stickers": [{
                "mimetype": "image/webp",
                "width": 512,
                "height": 512,
                "emojis": ["😀", 4, "😃"],
                "file-hash": encode(8),
                "direct-path": "/cdn/sticker",
                "media-key": encode(7),
                "url": "https://example.invalid/sticker",
                "enc-file-hash": encode(9),
                "file-size": 123,
                "accessibility-text": "A cat"
            }]
        }]))
        .expect("the fixture")
    }

    fn dto(id: &str) -> StickerPackDto {
        StickerPackDto {
            id: id.into(),
            name: String::new(),
            publisher: String::new(),
            description: None,
            file_size: 0,
            image_data_hash: None,
            animated: false,
            lottie: false,
            premium: 0,
            preview_image_ids: Vec::new(),
            tray_image_id: None,
            stickers: Vec::new(),
        }
    }

    #[test]
    fn urls_match_the_three_captured_categories() {
        assert_eq!(
            store_url("pt-BR", "BR"),
            "https://static.whatsapp.net/sticker?lottie=1&cat=sticker_store_data&id=all&lg=pt-BR&country=BR"
        );
        assert_eq!(
            pack_url("P 1", "en-US"),
            "https://static.whatsapp.net/sticker?lottie=1&cat=sticker_pack_data&id=P%201&lg=en-US"
        );
        assert_eq!(
            discovery_url("en", "US", 4, 12),
            "https://static.whatsapp.net/sticker?lottie=1&cat=suggest_sticker_packs&lg=en&country=US&pack_num_limit=4&num_in_pack=12"
        );
        assert_eq!(percent_encode("a/b?c=d"), "a%2Fb%3Fc%3Dd");
        assert_eq!(normalize_locale(" pt_br "), "pt-BR");
        assert_eq!(normalize_locale("EN-us"), "en-US");
        assert_eq!(normalize_locale("---"), "en");
    }

    #[test]
    fn store_single_and_discovery_parse_their_own_shapes() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        let body = fixture();
        let store = parse_response(&db, &body, "store").expect("store metadata");
        assert_eq!(store.len(), 1);
        assert_eq!(store[0].id, "P1");
        assert_eq!(store[0].file_size, 1234);
        assert_eq!(store[0].premium, 7);
        assert!(store[0].animated);
        assert!(!store[0].lottie);
        assert_eq!(store[0].preview_image_ids, ["preview"]);
        assert_eq!(store[0].tray_image_id.as_deref(), Some("tray"));
        assert!(
            store[0].stickers.is_empty(),
            "the store list is metadata only"
        );

        for kind in ["pack", "discovery"] {
            let packs = parse_response(&db, &body, kind).expect("pack items");
            assert_eq!(packs.len(), 1);
            assert_eq!(packs[0].stickers.len(), 1);
            let sticker = &packs[0].stickers[0];
            assert_eq!(sticker.chat_id, "pack:P1");
            assert_eq!(sticker.message_id, sticker.id);
            assert_eq!(sticker.pack_id.as_deref(), Some("P1"));
            assert_eq!(sticker.emojis, ["😀", "😃"]);
            assert!(sticker.animated);
            let (media, _) = db
                .media(&sticker.chat_id, &sticker.message_id)
                .expect("stored media");
            assert_eq!(media.file_sha256, vec![8; 32]);
            assert_eq!(media.media_key, vec![7; 32]);
            assert_eq!(media.file_enc_sha256, vec![9; 32]);
            assert_eq!(media.accessibility_label, "A cat");
            assert_eq!(media.premium, 7);
        }
    }

    #[test]
    fn empty_malformed_and_oversized_responses_fail() {
        let db = Store::open(std::path::Path::new(":memory:")).expect("an in-memory store");
        for body in [&b"[]"[..], &b"{}"[..], &b"not json"[..]] {
            assert!(parse_response(&db, body, "store").is_err());
        }
        let invalid = serde_json::to_vec(&json!([{
            "sticker-pack-id": "P1",
            "stickers": [{"file-hash": "not base64"}]
        }]))
        .unwrap();
        assert!(parse_response(&db, &invalid, "pack").is_err());
        let too_many =
            serde_json::to_vec(&json!(vec![json!({"sticker-pack-id": "P"}); MAX_PACKS + 1]))
                .unwrap();
        assert!(parse_response(&db, &too_many, "store").is_err());
        assert!(valid_pack_id("bad/id").is_err());
        assert!(valid_pack_id("").is_err());
    }

    #[test]
    fn response_cache_is_a_four_entry_lru() {
        let mut cache = ResponseCache::default();
        for n in 0..4 {
            cache.put(format!("k{n}"), vec![dto(&format!("P{n}"))]);
        }
        assert_eq!(cache.get("k0").expect("the oldest entry")[0].id, "P0");
        cache.put("k4".into(), vec![dto("P4")]);
        assert!(
            cache.get("k1").is_none(),
            "k1 became the least recently used after k0 was read"
        );
        assert!(cache.get("k0").is_some());
        assert!(cache.get("k4").is_some());
        cache.put("k0".into(), vec![dto("new")]);
        assert_eq!(cache.entries.len(), CACHE_ENTRIES);
        assert_eq!(cache.get("k0").expect("replacement")[0].id, "new");
    }
}
