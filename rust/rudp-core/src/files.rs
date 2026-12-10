//! Trasferimento file con ripresa: un file e' un normale stream affidabile con metadati.
//!
//! `FILE_OFFER {stream, size, sha256, name}` -> `FILE_ACCEPT {stream, offset}` -> dati ->
//! `STREAM_FIN {stream, size}` -> verifica sha256 e rename del `.part`.
//!
//! La ripresa e' legata **al file**, non alla lunghezza: si riprende solo se il sidecar
//! `.part.meta` dichiara la stessa dimensione e lo stesso sha256 (un `.part` di un altro file
//! ripreso per lunghezza produce un file con il byte count giusto e il contenuto sbagliato).

use sha2::{Digest, Sha256};
use std::fs::{File, OpenOptions};
use std::io::{Read, Write};
use std::path::{Path, PathBuf};

#[allow(dead_code)]
pub(crate) struct FileSendState {
    pub stream_id: u32,
    pub path: PathBuf,
    pub remote_name: String,
    pub size: u64,
    pub hash: [u8; 32],
    pub offset: u64,
    pub accepted: bool,
    pub finished: bool,
    pub file: Option<File>,
}

impl FileSendState {
    pub fn open(path: &Path, remote_name: &str, stream_id: u32) -> std::io::Result<Self> {
        let meta = std::fs::metadata(path)?;
        let hash = hash_file(path)?;
        Ok(Self {
            stream_id,
            path: path.to_path_buf(),
            remote_name: remote_name.to_string(),
            size: meta.len(),
            hash,
            offset: 0,
            accepted: false,
            finished: false,
            file: None,
        })
    }
}

#[allow(dead_code)]
pub(crate) struct FileRecvState {
    pub stream_id: u32,
    pub final_path: PathBuf,
    pub temp_path: PathBuf,
    pub meta_path: PathBuf,
    pub name: String,
    pub size: u64,
    pub hash: [u8; 32],
    pub written: u64,
    pub resume_offset: u64,
    pub file: Option<File>,
    pub hasher: Option<Sha256>,
}

pub struct FileOutcome {
    pub path: PathBuf,
    pub size: u64,
    pub hash_verified: bool,
    /// Byte gia' presenti nel `.part` al momento dell'offerta (0 = trasferimento da zero).
    pub resumed_from: u64,
}

impl FileRecvState {
    /// Prepara la ricezione in `download_dir`, decidendo l'offset di ripresa.
    pub fn prepare(
        stream_id: u32,
        size: u64,
        hash: [u8; 32],
        name: &str,
        download_dir: &Path,
    ) -> std::io::Result<Self> {
        std::fs::create_dir_all(download_dir)?;
        let fallback_name = format!("file_{stream_id}.bin");
        let requested = if name.is_empty() {
            &fallback_name
        } else {
            name
        };
        let safe_name = sanitize_name(requested);
        let final_path = download_dir.join(&safe_name);
        let temp_path = with_suffix(&final_path, ".part");
        let meta_path = with_suffix(&temp_path, ".meta");

        let mut offset = 0u64;
        let mut hasher = Sha256::new();

        let resumable = temp_path.exists() && meta_matches(&meta_path, size, &hash);
        if resumable {
            let existing_len = std::fs::metadata(&temp_path)?.len();
            if existing_len < size {
                offset = existing_len;
                let mut existing = File::open(&temp_path)?;
                let mut buf = vec![0u8; 64 * 1024];
                loop {
                    let read = existing.read(&mut buf)?;
                    if read == 0 {
                        break;
                    }
                    hasher.update(&buf[..read]);
                }
            } else {
                std::fs::remove_file(&temp_path)?;
            }
        } else {
            // `.part` senza metadati coerenti: non sappiamo a quale file appartiene.
            remove_if_exists(&temp_path);
            remove_if_exists(&meta_path);
        }

        let _ = std::fs::write(
            &meta_path,
            format!("size={size}\nsha256={}\n", hex::encode(hash)),
        );

        let file = OpenOptions::new()
            .create(true)
            .append(offset > 0)
            .write(true)
            .truncate(offset == 0)
            .open(&temp_path)?;

        Ok(Self {
            stream_id,
            final_path,
            temp_path,
            meta_path,
            name: safe_name,
            size,
            hash,
            written: offset,
            resume_offset: offset,
            file: Some(file),
            hasher: Some(hasher),
        })
    }

    pub fn write(&mut self, data: &[u8]) -> std::io::Result<()> {
        if let Some(f) = self.file.as_mut() {
            f.write_all(data)?;
        }
        if let Some(h) = self.hasher.as_mut() {
            h.update(data);
        }
        self.written += data.len() as u64;
        Ok(())
    }

    /// Chiude e verifica: su match rinomina il `.part`, su mismatch lo cancella.
    pub fn finish(&mut self) -> FileOutcome {
        if let Some(f) = self.file.as_mut() {
            let _ = f.flush();
        }
        self.file = None;

        let actual: [u8; 32] = match self.hasher.take() {
            Some(h) => h.finalize().into(),
            None => [0u8; 32],
        };
        let ok = actual == self.hash;

        if ok {
            if let Some(parent) = self.final_path.parent() {
                let _ = std::fs::create_dir_all(parent);
            }
            let _ = std::fs::remove_file(&self.final_path);
            let _ = std::fs::rename(&self.temp_path, &self.final_path);
            remove_if_exists(&self.meta_path);
        } else {
            remove_if_exists(&self.temp_path);
            remove_if_exists(&self.meta_path);
        }

        FileOutcome {
            path: if ok {
                self.final_path.clone()
            } else {
                PathBuf::new()
            },
            size: self.written,
            hash_verified: ok,
            resumed_from: self.resume_offset,
        }
    }
}

pub(crate) fn hash_file(path: &Path) -> std::io::Result<[u8; 32]> {
    let mut f = File::open(path)?;
    let mut hasher = Sha256::new();
    let mut buf = vec![0u8; 256 * 1024];
    loop {
        let n = f.read(&mut buf)?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    Ok(hasher.finalize().into())
}

fn meta_matches(meta_path: &Path, size: u64, hash: &[u8; 32]) -> bool {
    let Ok(text) = std::fs::read_to_string(meta_path) else {
        return false;
    };
    let mut meta_size = None;
    let mut meta_hash = None;
    for line in text.lines() {
        if let Some(v) = line.strip_prefix("size=") {
            meta_size = v.trim().parse::<u64>().ok();
        } else if let Some(v) = line.strip_prefix("sha256=") {
            meta_hash = Some(v.trim().to_ascii_lowercase());
        }
    }
    meta_size == Some(size) && meta_hash.as_deref() == Some(hex::encode(hash).as_str())
}

fn with_suffix(path: &Path, suffix: &str) -> PathBuf {
    let mut s = path.as_os_str().to_owned();
    s.push(suffix);
    PathBuf::from(s)
}

/// Nome remoto -> nome locale: niente path traversal, niente separatori.
fn sanitize_name(name: &str) -> String {
    let base = name
        .rsplit(['/', '\\'])
        .next()
        .unwrap_or(name)
        .trim()
        .to_string();
    let cleaned: String = base
        .chars()
        .map(|c| if c.is_control() { '_' } else { c })
        .collect();
    if cleaned.is_empty() || cleaned == "." || cleaned == ".." {
        "received.bin".to_string()
    } else {
        cleaned
    }
}

fn remove_if_exists(p: &Path) {
    let _ = std::fs::remove_file(p);
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::keys::sha256;

    #[test]
    fn resume_only_with_matching_meta() {
        let dir = std::env::temp_dir().join(format!("rudp_files_test_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let payload = b"0123456789abcdef";
        let hash = sha256(payload);

        // prima parte ricevuta
        {
            let mut st =
                FileRecvState::prepare(0, payload.len() as u64, hash, "x.bin", &dir).unwrap();
            assert_eq!(st.written, 0);
            st.write(&payload[..8]).unwrap();
            // niente finish: simula un'interruzione
            st.file = None;
        }

        // seconda apertura: riprende da 8
        let mut st = FileRecvState::prepare(0, payload.len() as u64, hash, "x.bin", &dir).unwrap();
        assert_eq!(st.written, 8, "ripresa dall'offset scritto");
        st.write(&payload[8..]).unwrap();
        let out = st.finish();
        assert!(out.hash_verified);
        assert_eq!(std::fs::read(&out.path).unwrap(), payload);

        // un .part di un altro file (hash diverso) non viene ripreso
        {
            let mut st2 = FileRecvState::prepare(0, 99, [9u8; 32], "y.bin", &dir).unwrap();
            st2.write(b"junk").unwrap();
            st2.file = None;
        }
        let st3 = FileRecvState::prepare(0, 99, [8u8; 32], "y.bin", &dir).unwrap();
        assert_eq!(st3.written, 0, "meta non coerente -> si riparte da zero");
        std::fs::remove_dir_all(&dir).ok();
    }

    #[test]
    fn sanitizes_remote_name() {
        assert_eq!(sanitize_name("../../etc/passwd"), "passwd");
        assert_eq!(sanitize_name("a/b/c.txt"), "c.txt");
        assert_eq!(sanitize_name(".."), "received.bin");
    }
}
