//! Bounded-memory media upload using whatsapp-rust 0.9's streaming APIs.
//!
//! `Client::upload_stream` uploads already-encrypted bytes. We stage those bytes in a unique
//! temporary file with the vendor's 8 KiB streaming encryptor, then give the upload a re-readable
//! source for host failover and resume. The source owns the scratch file and removes it on every
//! exit, including cancellation while encryption or upload is in progress.

use std::{
    fs::{File, OpenOptions},
    io::{Read, Seek, SeekFrom},
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicU64, Ordering},
    },
};

use whatsapp_rust::{
    Client,
    download::MediaType,
    upload::UploadResponse,
    wacore::upload::{
        EncryptedMediaInfo, UploadSource, encrypt_media_streaming, encrypted_len,
    },
};

static NEXT_SCRATCH: AtomicU64 = AtomicU64::new(0);

struct SourceState {
    path: PathBuf,
    readers: usize,
    source_dropped: bool,
}

struct FileSource {
    path: PathBuf,
    len: u64,
    state: Arc<Mutex<SourceState>>,
}

/// A reader closes its file before releasing the source's last-reference cleanup. This matters
/// on Windows, where removing a file with an open handle fails; the vendor can drop the source
/// while an HTTP body still owns one of these readers during cancellation.
struct SourceReader {
    file: Option<File>,
    state: Arc<Mutex<SourceState>>,
}

impl Read for SourceReader {
    fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
        self.file
            .as_mut()
            .ok_or_else(|| std::io::Error::new(std::io::ErrorKind::BrokenPipe, "upload source is closed"))?
            .read(buf)
    }
}

impl Drop for SourceReader {
    fn drop(&mut self) {
        self.file.take();
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        state.readers = state.readers.saturating_sub(1);
        if state.source_dropped && state.readers == 0 {
            let _ = std::fs::remove_file(&state.path);
        }
    }
}

impl UploadSource for FileSource {
    fn len(&self) -> u64 {
        self.len
    }

    fn reader_from(&self, offset: u64) -> std::io::Result<Box<dyn Read + Send>> {
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        if state.source_dropped {
            return Err(std::io::Error::new(
                std::io::ErrorKind::BrokenPipe,
                "upload source is closed",
            ));
        }
        // Count the reader before opening it, while holding the same lock as FileSource::drop.
        // Thus cleanup can never race between the open and the reader becoming visible.
        state.readers += 1;
        let opened = File::open(&state.path).and_then(|mut file| {
            file.seek(SeekFrom::Start(offset.min(self.len)))?;
            Ok(file)
        });
        match opened {
            Ok(file) => Ok(Box::new(SourceReader {
                file: Some(file),
                state: Arc::clone(&self.state),
            })),
            Err(e) => {
                state.readers = state.readers.saturating_sub(1);
                Err(e)
            }
        }
    }
}

impl Drop for FileSource {
    fn drop(&mut self) {
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        state.source_dropped = true;
        if state.readers == 0 {
            let _ = std::fs::remove_file(&state.path);
        }
    }
}

/// Removes old ciphertext left by a process that died before its source could be dropped. Fresh
/// files are retained so an overlapping core restart cannot delete another process's active upload.
pub fn clear_scratch(dir: &Path) {
    clear_scratch_older_than(dir, std::time::Duration::from_secs(24 * 60 * 60));
}

fn clear_scratch_older_than(dir: &Path, older_than: std::time::Duration) {
    let Ok(entries) = std::fs::read_dir(dir) else { return };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let name = name.to_string_lossy();
        let stale = entry
            .metadata()
            .and_then(|metadata| metadata.modified())
            .map(|modified| modified.elapsed().unwrap_or_default() >= older_than)
            .unwrap_or(false);
        if stale && name.starts_with("upload-") && name.ends_with(".enc") {
            let _ = std::fs::remove_file(entry.path());
        }
    }
}

fn scratch_path(dir: &Path) -> PathBuf {
    let nonce = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_nanos();
    let sequence = NEXT_SCRATCH.fetch_add(1, Ordering::Relaxed);
    dir.join(format!(
        "upload-{}-{nonce}-{sequence}.enc",
        std::process::id()
    ))
}

/// Encrypts one plaintext file into `scratch`, returning the source that owns and cleans it.
/// This runs on a blocking thread; abandoning its join handle drops the returned source when the
/// blocking job eventually finishes, so even cancellation cannot leave the scratch behind.
fn stage_file(
    plaintext: &Path,
    scratch: &Path,
    media_type: MediaType,
) -> Result<(FileSource, EncryptedMediaInfo), String> {
    let plaintext_len = std::fs::metadata(plaintext)
        .map_err(|e| format!("{}: {e}", plaintext.display()))?
        .len();
    let expected_len = usize::try_from(plaintext_len)
        .ok()
        .map(encrypted_len)
        .ok_or_else(|| format!("{} is too large to upload", plaintext.display()))?;
    let input = File::open(plaintext).map_err(|e| format!("{}: {e}", plaintext.display()))?;
    let mut source = FileSource {
        path: scratch.to_path_buf(),
        len: 0,
        state: Arc::new(Mutex::new(SourceState {
            path: scratch.to_path_buf(),
            readers: 0,
            source_dropped: false,
        })),
    };
    let mut output = OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&source.path)
        .map_err(|e| format!("{}: {e}", source.path.display()))?;
    let info = encrypt_media_streaming(input, &mut output, media_type)
        .map_err(|e| format!("encrypting {}: {e}", plaintext.display()))?;
    source.len = output
        .metadata()
        .map_err(|e| format!("{}: {e}", source.path.display()))?
        .len();
    if source.len != expected_len as u64 {
        return Err(format!(
            "encrypted length for {} was {}, expected {expected_len}",
            plaintext.display(),
            source.len
        ));
    }
    drop(output);
    Ok((source, info))
}

/// Uploads a file without holding its plaintext or ciphertext wholly in memory.
/// Vendor 0.9 retains host failover, auth refresh and ciphertext resume behavior. A later user
/// retry starts with a fresh key and scratch file; cross-call resume is deliberately not claimed.
pub async fn upload_file(
    client: &Client,
    plaintext: &Path,
    scratch_dir: &Path,
    media_type: MediaType,
) -> Result<UploadResponse, String> {
    std::fs::create_dir_all(scratch_dir)
        .map_err(|e| format!("{}: {e}", scratch_dir.display()))?;
    let plaintext = plaintext.to_path_buf();
    let scratch = scratch_path(scratch_dir);
    let (source, info) = tokio::task::spawn_blocking(move || {
        stage_file(&plaintext, &scratch, media_type)
    })
    .await
    .map_err(|e| format!("media encryption task failed: {e}"))??;
    client
        .upload_stream(source, info, media_type)
        .await
        .map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use whatsapp_rust::wacore::upload::{
        encrypt_media_streaming_with_key, encrypt_media_with_key,
    };

    fn temp_dir(name: &str) -> PathBuf {
        let nonce = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let dir = std::env::temp_dir().join(format!(
            "wafluent-upload-{name}-{}-{nonce}",
            std::process::id()
        ));
        std::fs::create_dir_all(&dir).expect("the temporary directory");
        dir
    }

    #[test]
    fn streaming_and_buffered_encryption_match_at_boundaries() {
        let key = [7u8; 32];
        for len in [
            0,
            1,
            15,
            16,
            17,
            8_191,
            8_192,
            8_193,
            65_535,
            65_536,
            65_537,
            5 * 1024 * 1024 + 17,
        ] {
            let plain: Vec<u8> = (0..len).map(|n| (n % 251) as u8).collect();
            let buffered = encrypt_media_with_key(&plain, MediaType::Video, Some(&key))
                .expect("buffered encryption");
            let mut streamed = Vec::new();
            let info = encrypt_media_streaming_with_key(
                &plain[..],
                &mut streamed,
                MediaType::Video,
                Some(&key),
                None,
            )
            .expect("streaming encryption");
            assert_eq!(streamed.len(), encrypted_len(len), "length {len}");
            assert_eq!(streamed, buffered.data_to_upload, "ciphertext at length {len}");
            assert_eq!(info.media_key, buffered.media_key, "key at length {len}");
            assert_eq!(info.file_sha256, buffered.file_sha256, "plain hash at length {len}");
            assert_eq!(
                info.file_enc_sha256, buffered.file_enc_sha256,
                "encrypted hash at length {len}"
            );
            assert_eq!(info.file_length, len as u64, "plaintext length {len}");
            assert_eq!(
                info.streaming_sidecar, buffered.streaming_sidecar,
                "sidecar at length {len}"
            );
        }
    }

    #[test]
    fn staged_source_reads_offsets_and_cleans_its_file() {
        let dir = temp_dir("source");
        let plain = dir.join("plain.bin");
        let scratch = dir.join("cipher.enc");
        let plain_bytes: Vec<u8> = (0..100_000).map(|n| (n % 239) as u8).collect();
        std::fs::write(&plain, &plain_bytes).expect("the plaintext fixture");
        let (source, info) = {
            // Use the production staging path with its generated key, then compare the plaintext
            // metadata independently below. The fixed-key vector test covers exact crypto bytes.
            stage_file(&plain, &scratch, MediaType::Video).expect("staged ciphertext")
        };
        assert_eq!(info.file_length, plain_bytes.len() as u64);
        assert_eq!(source.len, encrypted_len(plain_bytes.len()) as u64);
        assert!(scratch.exists());

        let mut reader = source.reader_from(97).expect("a middle reader");
        let mut tail = Vec::new();
        reader.read_to_end(&mut tail).expect("the middle read");
        assert_eq!(tail.len(), source.len as usize - 97);
        let mut end = source.reader_from(source.len).expect("an end reader");
        let mut byte = [0u8; 1];
        assert_eq!(end.read(&mut byte).expect("the end read"), 0);

        let encrypted_hash = info.file_enc_sha256;
        drop(reader);
        drop(end);
        drop(source);
        assert!(!scratch.exists(), "dropping the last owner removes its scratch file");
        assert_ne!(encrypted_hash, [0; 32]);
        std::fs::remove_dir_all(dir).expect("the temporary directory cleanup");
    }

    #[test]
    fn scratch_cleanup_waits_for_an_open_reader() {
        let dir = temp_dir("reader");
        let plain = dir.join("plain.bin");
        let scratch = dir.join("cipher.enc");
        std::fs::write(&plain, b"reader lifetime").expect("the plaintext fixture");
        let (source, _) = stage_file(&plain, &scratch, MediaType::Video).expect("staged ciphertext");
        let reader = source.reader_from(0).expect("an open reader");

        drop(source);
        assert!(scratch.exists(), "an open reader still owns the scratch file");
        drop(reader);
        assert!(!scratch.exists(), "the last reader closing removes the scratch file");
        std::fs::remove_dir_all(dir).expect("the temporary directory cleanup");
    }

    #[test]
    fn startup_sweep_removes_only_upload_scratch() {
        let dir = temp_dir("sweep");
        let scratch = dir.join("upload-1-2-3.enc");
        let keep = dir.join("keep.txt");
        std::fs::write(&scratch, b"partial").expect("the scratch fixture");
        std::fs::write(&keep, b"keep").expect("the unrelated fixture");
        clear_scratch(&dir);
        assert!(scratch.exists(), "a fresh file may belong to an overlapping core");
        clear_scratch_older_than(&dir, std::time::Duration::ZERO);
        assert!(!scratch.exists());
        assert!(keep.exists());
        std::fs::remove_dir_all(dir).expect("the temporary directory cleanup");
    }
}
