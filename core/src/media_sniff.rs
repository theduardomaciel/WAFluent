//! Small, pure content detectors shared by received-file naming and outgoing MIME validation.
//! These are container/magic facts, not codec proof. Full MP4 track/sample-entry decisions live
//! in the Windows preparation parser; nothing here treats a brand or a fourcc decoy as a codec.

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Category {
    Image,
    Video,
    Audio,
    Document,
    Unknown,
}

#[derive(Clone, Copy, Debug)]
pub struct Detected {
    pub mime: Option<&'static str>,
    pub extension: Option<&'static str>,
    pub category: Category,
    /// ISO-BMFF brand/container evidence only; sample entries have not been validated here.
    pub container_only: bool,
    pub opus: bool,
}

impl Detected {
    const UNKNOWN: Self = Self {
        mime: None,
        extension: None,
        category: Category::Unknown,
        container_only: false,
        opus: false,
    };

    const fn new(
        mime: &'static str,
        extension: &'static str,
        category: Category,
    ) -> Self {
        Self {
            mime: Some(mime),
            extension: Some(extension),
            category,
            container_only: false,
            opus: false,
        }
    }

    const fn container(
        mime: &'static str,
        extension: &'static str,
        category: Category,
    ) -> Self {
        Self {
            mime: Some(mime),
            extension: Some(extension),
            category,
            container_only: true,
            opus: false,
        }
    }
}

fn fourcc(bytes: &[u8], at: usize) -> Option<[u8; 4]> {
    Some(bytes.get(at..at + 4)?.try_into().ok()?)
}

fn specific_heic_brand(brand: &[u8; 4]) -> bool {
    matches!(
        brand,
        b"heic" | b"heix" | b"hevc" | b"hevx" | b"heim" | b"heis" | b"hevm" | b"hevs"
    )
}

fn mp4_brand(brand: &[u8; 4]) -> bool {
    matches!(
        brand,
        b"isom" | b"iso2" | b"iso3" | b"iso4" | b"iso5" | b"iso6" | b"iso7" | b"iso8"
            | b"iso9" | b"isoa" | b"isob" | b"isoc" | b"mp41" | b"mp42" | b"mp71"
            | b"avc1" | b"dash" | b"msdh" | b"msix" | b"M4V " | b"M4VH" | b"M4VP"
            | b"piff" | b"cmfc" | b"cmf2"
    )
}

fn iso_brand(major: &[u8; 4], compatible: &[[u8; 4]]) -> Detected {
    if major == b"qt  " {
        return Detected::container("video/quicktime", "mov", Category::Video);
    }
    if major == b"M4A " {
        return Detected::container("audio/mp4", "m4a", Category::Audio);
    }
    if major.starts_with(b"3gp") {
        return Detected::container("video/3gpp", "3gp", Category::Video);
    }
    if major.starts_with(b"3g2") {
        return Detected::container("video/3gpp2", "3g2", Category::Video);
    }
    if matches!(major, b"avif" | b"avis") {
        return Detected::container("image/avif", "avif", Category::Image);
    }
    if specific_heic_brand(major) {
        return Detected::container("image/heic", "heic", Category::Image);
    }
    if matches!(major, b"mif1" | b"msf1") {
        // Only generic HEIF majors use compatible brands to disambiguate the coding.
        if compatible.iter().any(|b| matches!(b, b"avif" | b"avis")) {
            return Detected::container("image/avif", "avif", Category::Image);
        }
        if compatible.iter().any(|b| specific_heic_brand(b)) {
            return Detected::container("image/heic", "heic", Category::Image);
        }
        return Detected::container("image/heif", "heif", Category::Image);
    }
    if mp4_brand(major) || compatible.iter().any(|b| mp4_brand(b)) {
        return Detected::container("video/mp4", "mp4", Category::Video);
    }
    Detected::UNKNOWN
}

/// Walks top-level ISO-BMFF boxes in the supplied bytes. Payloads are skipped structurally, so a
/// fourcc inside mdat/free/XML cannot become evidence. A truncated head simply yields no fact.
fn iso_bmff(bytes: &[u8]) -> Option<Detected> {
    let mut offset = 0usize;
    for _ in 0..64 {
        let size32 = u32::from_be_bytes(bytes.get(offset..offset + 4)?.try_into().ok()?) as u64;
        let kind = fourcc(bytes, offset + 4)?;
        let mut header = 8u64;
        let mut size = size32;
        if size32 == 1 {
            size = u64::from_be_bytes(bytes.get(offset + 8..offset + 16)?.try_into().ok()?);
            header = 16;
        } else if size32 == 0 {
            size = (bytes.len() - offset) as u64;
        }
        if kind == *b"uuid" {
            header += 16;
        }
        if size < header || size > (bytes.len() - offset) as u64 {
            return None;
        }
        let payload = offset + header as usize;
        match &kind {
            b"ftyp" => {
                if size < 8 {
                    return None;
                }
                let major = fourcc(bytes, payload)?;
                let end = offset + size as usize;
                let mut compatible = Vec::new();
                let mut at = payload + 8; // major brand plus the minor version
                while at + 4 <= end && compatible.len() < 64 {
                    compatible.push(fourcc(bytes, at)?);
                    at += 4;
                }
                return Some(iso_brand(&major, &compatible));
            }
            // Old QuickTime can omit ftyp. This is a container hint, not a track/codec claim.
            b"moov" => {
                return Some(Detected::container(
                    "video/quicktime",
                    "mov",
                    Category::Video,
                ));
            }
            _ => {}
        }
        offset += size as usize;
    }
    None
}

/// Returns the frame length and the version/layer bits from one MPEG audio header. Only Layer
/// III is accepted here: the other layers have different frame-length formulas and must not be
/// labeled as MP3 from a coincidental sync word.
fn mpeg_frame(bytes: &[u8]) -> Option<(usize, u8, u8)> {
    if bytes.len() < 4 || bytes[0] != 0xff || bytes[1] & 0xe0 != 0xe0 {
        return None;
    }
    let version = (bytes[1] >> 3) & 3;
    let layer = (bytes[1] >> 1) & 3;
    if version == 1 || layer != 1 {
        return None;
    }
    let bitrate_index = bytes[2] >> 4;
    let rate_index = (bytes[2] >> 2) & 3;
    if bitrate_index == 0 || bitrate_index == 15 || rate_index == 3 {
        return None;
    }
    // Bitrates are in kbit/s. MPEG-2 and 2.5 Layer III use a different table and half the
    // MPEG-1 frame-length coefficient; their sample rates are different too.
    let (bitrates, rates, coefficient): (&[u32], &[u32], u32) = match version {
        3 => (
            &[32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],
            &[44_100, 48_000, 32_000],
            144,
        ),
        2 => (
            &[8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],
            &[22_050, 24_000, 16_000],
            72,
        ),
        0 => (
            &[8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160],
            &[11_025, 12_000, 8_000],
            72,
        ),
        _ => return None,
    };
    let bitrate = bitrates[(bitrate_index - 1) as usize];
    let rate = rates[rate_index as usize];
    let padding = u64::from((bytes[2] >> 1) & 1);
    let frame = (u64::from(coefficient) * u64::from(bitrate) * 1000 / u64::from(rate) + padding) as usize;
    if frame < 4 {
        return None;
    }
    Some((frame, version, layer))
}

fn mpeg_audio(bytes: &[u8]) -> Option<Detected> {
    if bytes.starts_with(b"ID3") {
        return Some(Detected::new("audio/mpeg", "mp3", Category::Audio));
    }
    let (frame, version, layer) = mpeg_frame(bytes)?;
    if frame > bytes.len() {
        return None;
    }
    // A second header at the computed boundary rejects sync-word decoys. The header may be
    // truncated by validate_path's bounded head read, so do not require the second payload.
    if frame < bytes.len() {
        let (_, next_version, next_layer) = mpeg_frame(&bytes[frame..])?;
        if next_version != version || next_layer != layer {
            return None;
        }
    }
    Some(Detected::new("audio/mpeg", "mp3", Category::Audio))
}

fn adts_frame(bytes: &[u8]) -> Option<usize> {
    if bytes.len() < 7 || bytes[0] != 0xff || bytes[1] & 0xf6 != 0xf0 {
        return None;
    }
    if (bytes[2] >> 2) & 0x0f == 0x0f {
        return None;
    }
    let frame = (((bytes[3] & 3) as usize) << 11)
        | ((bytes[4] as usize) << 3)
        | (((bytes[5] & 0xe0) as usize) >> 5);
    if frame < 7 {
        return None;
    }
    Some(frame)
}

fn adts(bytes: &[u8]) -> Option<Detected> {
    let frame = adts_frame(bytes)?;
    if frame > bytes.len() {
        return None;
    }
    if frame < bytes.len() {
        adts_frame(&bytes[frame..])?;
    }
    Some(Detected::new("audio/aac", "aac", Category::Audio))
}

fn ebml_id(bytes: &[u8], at: usize) -> Option<(u32, usize)> {
    let first = *bytes.get(at)?;
    let len = first.leading_zeros() as usize + 1;
    if len > 4 {
        return None;
    }
    let end = at.checked_add(len)?;
    if end > bytes.len() {
        return None;
    }
    let mut id = 0u32;
    for &byte in &bytes[at..end] {
        id = (id << 8) | u32::from(byte);
    }
    Some((id, len))
}

/// Reads an EBML data size, retaining None for the all-ones unknown-size marker.
fn ebml_size(bytes: &[u8], at: usize) -> Option<(Option<u64>, usize)> {
    let first = *bytes.get(at)?;
    let len = first.leading_zeros() as usize + 1;
    if len > 8 {
        return None;
    }
    let end = at.checked_add(len)?;
    if end > bytes.len() {
        return None;
    }
    let marker = (0x80u16 >> (len - 1)) as u8;
    let mut value = u64::from(first & (marker - 1));
    for &byte in &bytes[at + 1..end] {
        value = (value << 8) | u64::from(byte);
    }
    let unknown = (1u64 << (7 * len)) - 1;
    Some((if value == unknown { None } else { Some(value) }, len))
}

/// Reads only the EBML header's DocType element. In particular, a `webm` string in a tag,
/// codec-private payload, or other metadata is not evidence of the container's DocType.
fn ebml_doctype(bytes: &[u8]) -> Option<String> {
    let (id, mut at) = ebml_id(bytes, 0)?;
    if id != 0x1A45DFA3 {
        return None;
    }
    let (size, len) = ebml_size(bytes, at)?;
    at += len;
    let start = at;
    let end = match size {
        Some(size) => start.checked_add(usize::try_from(size).ok()?)?,
        None => bytes.len(),
    };
    if end > bytes.len() {
        return None;
    }
    while at < end {
        let (id, len) = ebml_id(bytes, at)?;
        at += len;
        if id == 0x18538067 {
            break; // Segment: the header is over even when its size was unknown.
        }
        let (size, len) = ebml_size(bytes, at)?;
        at += len;
        if at > end {
            return None;
        }
        let content_end = match size {
            Some(size) => at.checked_add(usize::try_from(size).ok()?)?,
            None => end,
        };
        if content_end < at || content_end > end {
            return None;
        }
        if id == 0x4282 {
            if size.is_none() || content_end - at > 64 {
                return None;
            }
            return Some(std::str::from_utf8(bytes.get(at..content_end)?).ok()?.to_ascii_lowercase());
        }
        at = content_end;
    }
    None
}

pub fn detect(bytes: &[u8]) -> Detected {
    if bytes.starts_with(&[0xff, 0xd8, 0xff]) {
        return Detected::new("image/jpeg", "jpg", Category::Image);
    }
    if bytes.starts_with(b"\x89PNG\r\n\x1a\n") {
        return Detected::new("image/png", "png", Category::Image);
    }
    if bytes.starts_with(b"GIF87a") || bytes.starts_with(b"GIF89a") {
        return Detected::new("image/gif", "gif", Category::Image);
    }
    if bytes.len() >= 12 && &bytes[..4] == b"RIFF" {
        return match &bytes[8..12] {
            b"WEBP" => Detected::new("image/webp", "webp", Category::Image),
            b"WAVE" => Detected::new("audio/wav", "wav", Category::Audio),
            b"AVI " => Detected::container("video/avi", "avi", Category::Video),
            _ => Detected::UNKNOWN,
        };
    }
    if bytes.starts_with(b"OggS") {
        let mut detected = Detected::new("audio/ogg", "ogg", Category::Audio);
        detected.opus = bytes
            .windows(8)
            .take(64 * 1024)
            .any(|window| window == b"OpusHead");
        return detected;
    }
    if bytes.starts_with(b"fLaC") {
        return Detected::new("audio/flac", "flac", Category::Audio);
    }
    if bytes.starts_with(b"%PDF-") {
        return Detected::new("application/pdf", "pdf", Category::Document);
    }
    if bytes.starts_with(&[0x1a, 0x45, 0xdf, 0xa3]) {
        let head = &bytes[..bytes.len().min(64 * 1024)];
        return match ebml_doctype(head).as_deref() {
            Some("webm") => Detected::container("video/webm", "webm", Category::Video),
            Some("matroska") => Detected::container("video/x-matroska", "mkv", Category::Video),
            _ => Detected::UNKNOWN,
        };
    }
    if bytes.starts_with(&[0x1f, 0x8b]) {
        return Detected::container("application/gzip", "gz", Category::Document);
    }
    if bytes.starts_with(b"PK\x03\x04") {
        return Detected::container("application/zip", "zip", Category::Document);
    }
    if let Some(detected) = mpeg_audio(bytes) {
        return detected;
    }
    if let Some(detected) = adts(bytes) {
        return detected;
    }
    iso_bmff(bytes).unwrap_or(Detected::UNKNOWN)
}

pub fn category_matches(media_type: &str, category: Category) -> bool {
    match media_type {
        "image" | "sticker" | "sticker_pack_thumbnail" => category == Category::Image,
        "video" | "gif" => category == Category::Video,
        "audio" | "sticker_audio" | "voice" => category == Category::Audio,
        "document" => category == Category::Document,
        _ => false,
    }
}

fn mime_base(mime: &str) -> &str {
    mime.split(';').next().unwrap_or("").trim()
}

/// ZIP is only a container fact. These declared document types identify the Office/EPUB payload
/// inside it; a different specific declaration is a conflict, not a reason to call the file ZIP.
fn zip_document_extension(mime: &str) -> Option<&'static str> {
    match mime.to_ascii_lowercase().as_str() {
        "" | "application/octet-stream" | "application/zip" | "application/x-zip-compressed" => Some("zip"),
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => Some("docx"),
        "application/vnd.openxmlformats-officedocument.wordprocessingml.template" => Some("dotx"),
        "application/vnd.ms-word.document.macroenabled.12" => Some("docm"),
        "application/vnd.ms-word.template.macroenabled.12" => Some("dotm"),
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => Some("xlsx"),
        "application/vnd.openxmlformats-officedocument.spreadsheetml.template" => Some("xltx"),
        "application/vnd.ms-excel.sheet.macroenabled.12" => Some("xlsm"),
        "application/vnd.ms-excel.template.macroenabled.12" => Some("xltm"),
        "application/vnd.openxmlformats-officedocument.presentationml.presentation" => Some("pptx"),
        "application/vnd.openxmlformats-officedocument.presentationml.template" => Some("potx"),
        "application/vnd.openxmlformats-officedocument.presentationml.slideshow" => Some("ppsx"),
        "application/vnd.ms-powerpoint.presentation.macroenabled.12" => Some("pptm"),
        "application/vnd.ms-powerpoint.template.macroenabled.12" => Some("potm"),
        "application/vnd.ms-powerpoint.slideshow.macroenabled.12" => Some("ppsm"),
        "application/vnd.oasis.opendocument.text" => Some("odt"),
        "application/vnd.oasis.opendocument.spreadsheet" => Some("ods"),
        "application/vnd.oasis.opendocument.presentation" => Some("odp"),
        "application/epub+zip" => Some("epub"),
        "application/vnd.android.package-archive" => Some("apk"),
        "application/java-archive" => Some("jar"),
        _ => None,
    }
}

/// Chooses a local cache extension from detected bytes. Unknown/conflicting content is `.bin`;
/// declared wire MIME never turns into a guessed .jpg/.ogg/.mp4. A document's declared Office
/// type can refine a generic ZIP container, but cannot override positive byte conflicts. TGS
/// remains the explicit sticker/Lottie context exception until the bounded decoder in
/// docs/sticker-lottie-plan.md.
pub fn extension(declared_mime: &str, media_type: &str, detected: Detected) -> &'static str {
    let declared = mime_base(declared_mime);
    if media_type == "sticker" && declared.eq_ignore_ascii_case("application/was") {
        return "tgs";
    }
    if media_type == "document" {
        let generic = declared.is_empty() || declared.eq_ignore_ascii_case("application/octet-stream");
        if let Some(actual) = detected.mime {
            let agrees = generic || declared.eq_ignore_ascii_case(actual);
            if agrees {
                // WhatsApp can share a photo/video/voice note as a document. Agreement is
                // stronger than the document category and preserves the real file type.
                if let Some(extension) = detected.extension {
                    return extension;
                }
            } else if detected.category != Category::Document {
                return "bin";
            }
        }
        if detected.container_only {
            return match detected.mime {
                Some("application/zip") => zip_document_extension(declared).unwrap_or("bin"),
                Some("application/gzip") => {
                    if generic || declared.eq_ignore_ascii_case("application/gzip")
                        || declared.eq_ignore_ascii_case("application/x-gzip")
                    {
                        "gz"
                    } else {
                        "bin"
                    }
                }
                _ => "bin",
            };
        }
        if let Some(actual) = detected.mime
            && !generic
            && !declared.eq_ignore_ascii_case(actual)
        {
            return "bin";
        }
    }
    match (detected.extension, category_matches(media_type, detected.category)) {
        (Some(extension), true) => extension,
        _ => "bin",
    }
}

/// Validates the bytes an outgoing message is about to upload. QuickTime is allowed to remain
/// unknown when only a head was available (moov may follow a large mdat); a positive conflict is
/// always rejected, and GIF/MP4 always requires positive MP4 container evidence.
pub fn validate_bytes(kind: &str, declared_mime: &str, bytes: &[u8]) -> Result<(), String> {
    let expected = declared_mime
        .split(';')
        .next()
        .unwrap_or("")
        .trim()
        .to_ascii_lowercase();
    let detected = detect(bytes);
    let actual = detected.mime.unwrap_or("unrecognized bytes");
    let matches = match kind {
        "gif" => expected == "video/mp4" && detected.mime == Some("video/mp4"),
        "video" if expected == "video/quicktime" && detected.mime.is_none() => true,
        "video" | "image" => detected.mime.is_some_and(|mime| mime.eq_ignore_ascii_case(&expected)),
        "voice" if expected == "audio/ogg" => detected.mime == Some("audio/ogg") && detected.opus,
        "voice" => detected.mime.is_some_and(|mime| mime.eq_ignore_ascii_case(&expected)),
        _ => true,
    };
    if matches {
        Ok(())
    } else {
        let proof = if detected.container_only {
            " (container evidence only; codec not verified)"
        } else {
            ""
        };
        Err(format!("declared {expected} for {kind}, but the file contains {actual}{proof}"))
    }
}

pub fn validate_path(kind: &str, declared_mime: &str, path: &std::path::Path) -> Result<(), String> {
    if !matches!(kind, "image" | "video" | "gif" | "voice") {
        return Ok(());
    }
    use std::io::Read as _;
    let file = std::fs::File::open(path).map_err(|e| format!("{}: {e}", path.display()))?;
    let mut head = Vec::new();
    file.take(64 * 1024)
        .read_to_end(&mut head)
        .map_err(|e| format!("{}: {e}", path.display()))?;
    validate_bytes(kind, declared_mime, &head)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn boxed(kind: &[u8; 4], payload: &[u8]) -> Vec<u8> {
        let mut bytes = ((payload.len() + 8) as u32).to_be_bytes().to_vec();
        bytes.extend_from_slice(kind);
        bytes.extend_from_slice(payload);
        bytes
    }

    #[test]
    fn strong_magic_wins_over_a_wrong_declared_mime() {
        let jpeg = [0xff, 0xd8, 0xff, 0x00];
        let detected = detect(&jpeg);
        assert_eq!(detected.mime, Some("image/jpeg"));
        assert_eq!(extension("video/mp4", "image", detected), "jpg");
        assert_eq!(extension("image/jpeg", "video", detected), "bin");
        assert!(!category_matches("video", detected.category));
    }

    #[test]
    fn unknown_bytes_never_become_kind_based_guesses() {
        let detected = detect(b"not an image or a video");
        for kind in ["image", "audio", "video", "sticker", "document"] {
            assert_eq!(extension("application/octet-stream", kind, detected), "bin");
        }
    }

    #[test]
    fn iso_parser_skips_payload_decoys_and_handles_quicktime() {
        let mut bytes = boxed(b"ftyp", b"isom\0\0\0\0isom");
        bytes.extend(boxed(b"mdat", b"hvc1avc1hev1"));
        bytes.extend(boxed(b"moov", b""));
        let detected = detect(&bytes);
        assert_eq!(detected.mime, Some("video/mp4"));
        assert!(detected.container_only);

        let quicktime = boxed(b"moov", b"");
        let detected = detect(&quicktime);
        assert_eq!(detected.mime, Some("video/quicktime"));
        assert_eq!(extension("application/octet-stream", "video", detected), "mov");
    }

    #[test]
    fn iso_brands_do_not_turn_unknown_containers_into_mp4() {
        let three_gpp = boxed(b"ftyp", b"3gp4\0\0\0\0");
        assert_eq!(detect(&three_gpp).mime, Some("video/3gpp"));
        assert_eq!(detect(&three_gpp).extension, Some("3gp"));

        let unknown = boxed(b"ftyp", b"zzzz\0\0\0\0");
        assert_eq!(detect(&unknown).mime, None);
        assert_eq!(detect(&unknown).extension, None);

        let generic_avif = boxed(b"ftyp", b"mif1\0\0\0\0avif");
        assert_eq!(detect(&generic_avif).mime, Some("image/avif"));
        let generic_heif = boxed(b"ftyp", b"mif1\0\0\0\0mif1");
        assert_eq!(detect(&generic_heif).mime, Some("image/heif"));
        let explicit_video = boxed(b"ftyp", b"mp41\0\0\0\0avif");
        assert_eq!(detect(&explicit_video).mime, Some("video/mp4"));
    }

    #[test]
    fn outgoing_validation_rejects_positive_mismatch() {
        assert!(validate_bytes("gif", "video/mp4", b"GIF89a").is_err());
        let mp4 = boxed(b"ftyp", b"isom\0\0\0\0isom");
        assert!(validate_bytes("gif", "video/mp4", &mp4).is_ok());
        assert!(validate_bytes("gif", "video/quicktime", &mp4).is_err());
        let quicktime = boxed(b"moov", b"");
        assert!(validate_bytes("gif", "video/mp4", &quicktime).is_err());
        assert!(validate_bytes("video", "video/quicktime", &quicktime).is_ok());
        // An unavailable moov is not a positive conflict for QuickTime, but never passes as MP4.
        assert!(validate_bytes("video", "video/quicktime", b"unknown").is_ok());
        assert!(validate_bytes("video", "video/mp4", b"unknown").is_err());
    }

    #[test]
    fn audio_containers_keep_their_real_extensions() {
        let mut opus = b"OggS".to_vec();
        opus.extend_from_slice(b"OpusHead");
        let detected = detect(&opus);
        assert!(detected.opus);
        assert_eq!(extension("audio/mpeg", "audio", detected), "ogg");
        assert!(validate_bytes("voice", "audio/ogg", &opus).is_ok());

        let wave = b"RIFF\x04\x00\x00\x00WAVE";
        assert_eq!(detect(wave).extension, Some("wav"));
        assert_eq!(extension("audio/ogg", "audio", detect(wave)), "wav");
    }

    #[test]
    fn document_containers_refine_zip_but_reject_conflicts() {
        let zip = detect(b"PK\x03\x04\x00\x00");
        assert_eq!(
            extension(
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                "document",
                zip,
            ),
            "docx"
        );
        assert_eq!(extension("application/pdf", "document", zip), "bin");
        assert_eq!(extension("application/zip", "document", zip), "zip");
        assert_eq!(extension("application/vnd.ms-word.document.macroenabled.12", "document", zip), "docm");
        assert_eq!(
            extension("Application/VND.OpenXMLFormats-Officedocument.WordprocessingML.Document", "document", zip),
            "docx"
        );

        let jpeg = detect(&[0xff, 0xd8, 0xff, 0x00]);
        assert_eq!(extension("application/pdf", "document", jpeg), "bin");
        assert_eq!(extension("image/jpeg", "document", jpeg), "jpg");
        assert_eq!(extension("Image/JPEG", "document", jpeg), "jpg");
        let pdf = detect(b"%PDF-1.7");
        assert_eq!(extension("application/pdf", "document", pdf), "pdf");
        assert_eq!(extension("Application/PDF", "document", pdf), "pdf");
        assert_eq!(extension("application/msword", "document", pdf), "bin");
        let mp4 = detect(&boxed(b"ftyp", b"isom\0\0\0\0isom"));
        assert_eq!(extension("video/mp4", "document", mp4), "mp4");
    }

    #[test]
    fn ebml_doctype_is_structural_not_a_payload_search() {
        fn element(id: &[u8], payload: &[u8]) -> Vec<u8> {
            assert!(payload.len() < 127);
            let mut bytes = id.to_vec();
            bytes.push(0x80 | payload.len() as u8);
            bytes.extend_from_slice(payload);
            bytes
        }
        let ebml_id = [0x1a, 0x45, 0xdf, 0xa3];
        let doctype = [0x42, 0x82];
        let webm = element(&ebml_id, &element(&doctype, b"webm"));
        assert_eq!(detect(&webm).mime, Some("video/webm"));

        // The old raw search would see this earlier metadata string and call the file WebM.
        let mut header = element(&[0x45, 0x87], b"webm");
        header.extend(element(&doctype, b"matroska"));
        let matroska = element(&ebml_id, &header);
        assert_eq!(detect(&matroska).mime, Some("video/x-matroska"));

        let decoy_only = element(&ebml_id, &element(&[0x45, 0x87], b"webm"));
        assert_eq!(detect(&decoy_only).mime, None);
    }

    #[test]
    fn mpeg_and_adts_frames_use_their_real_boundaries() {
        fn mp3_frame(version: u8) -> Vec<u8> {
            let (byte1, byte2, len) = match version {
                3 => (0xfb, 0x90, 417), // MPEG-1, 128 kbit/s, 44.1 kHz
                2 => (0xf3, 0x80, 208), // MPEG-2, 64 kbit/s, 22.05 kHz
                _ => unreachable!(),
            };
            let mut frame = vec![0; len];
            frame[0] = 0xff;
            frame[1] = byte1;
            frame[2] = byte2;
            frame
        }

        for version in [3, 2] {
            let mut bytes = mp3_frame(version);
            bytes.extend(mp3_frame(version));
            assert_eq!(detect(&bytes).mime, Some("audio/mpeg"), "MPEG version {version}");
            let split = bytes.len() / 2;
            bytes[split] = 0;
            assert_eq!(detect(&bytes).mime, None, "a broken second MPEG header is rejected");
        }

        fn aac_frame(len: usize) -> Vec<u8> {
            let mut frame = vec![0; len];
            frame[0] = 0xff;
            frame[1] = 0xf1;
            frame[2] = 0x50;
            frame[3] = ((len >> 11) & 3) as u8;
            frame[4] = ((len >> 3) & 0xff) as u8;
            frame[5] = (((len & 7) << 5) | 0x1f) as u8;
            frame[6] = 0xfc;
            frame
        }
        let mut aac = aac_frame(16);
        aac.extend(aac_frame(16));
        assert_eq!(detect(&aac).mime, Some("audio/aac"));
        aac[16] = 0;
        assert_eq!(detect(&aac).mime, None, "a broken second ADTS header is rejected");
    }

    #[test]
    fn tgs_keeps_its_explicit_sticker_context() {
        let detected = detect(&[0x1f, 0x8b, 0x08, 0x00]);
        assert_eq!(extension("application/was", "sticker", detected), "tgs");
        assert_eq!(extension("application/gzip", "document", detected), "gz");
    }
}
