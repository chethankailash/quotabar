//! Local state: one current sample per provider plus an opt-out history log for the PoC.
//!
//! Layout under `$XDG_STATE_HOME/quotabar` (or `$QUOTABAR_STATE_DIR`; on Windows
//! `%LOCALAPPDATA%\quotabar` unless one of those is set):
//!   claude.json      latest accepted sample, replaced atomically
//!   history.jsonl    one line per accepted sample (numbers only), rotated at 5 MiB
//! On Unix the directory is 0700 and files 0600 (PR-01, SE-02). On Windows they inherit the
//! user profile's ACL, which already limits access to the user, SYSTEM and administrators.

use crate::model::Sample;
use serde::{Deserialize, Serialize};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Write};
#[cfg(unix)]
use std::os::unix::fs::{DirBuilderExt, MetadataExt, OpenOptionsExt, PermissionsExt};
use std::path::{Path, PathBuf};

const HISTORY_MAX_BYTES: u64 = 5 * 1024 * 1024;

pub fn state_dir() -> io::Result<PathBuf> {
    if let Some(dir) = std::env::var_os("QUOTABAR_STATE_DIR") {
        return Ok(PathBuf::from(dir));
    }
    let base = match std::env::var_os("XDG_STATE_HOME") {
        Some(d) if !d.is_empty() => PathBuf::from(d),
        _ => default_state_base()?,
    };
    Ok(base.join("quotabar"))
}

#[cfg(windows)]
fn default_state_base() -> io::Result<PathBuf> {
    match std::env::var_os("LOCALAPPDATA") {
        Some(d) if !d.is_empty() => Ok(PathBuf::from(d)),
        _ => Ok(crate::home_dir()?.join("AppData").join("Local")),
    }
}

#[cfg(not(windows))]
fn default_state_base() -> io::Result<PathBuf> {
    Ok(crate::home_dir()?.join(".local/state"))
}

/// Open options for a new private file: 0600 and never through a symlink on Unix.
pub(crate) fn private_file_options() -> OpenOptions {
    #[cfg_attr(not(unix), allow(unused_mut))]
    let mut o = OpenOptions::new();
    #[cfg(unix)]
    o.mode(0o600).custom_flags(libc::O_NOFOLLOW);
    o
}

/// `fs::rename`, retried briefly on Windows, where replacing a file fails while another
/// process (an editor, an antivirus scan, the GUI) has it open without delete sharing.
pub(crate) fn rename_replacing(from: &Path, to: &Path) -> io::Result<()> {
    let mut tries = 0;
    loop {
        match fs::rename(from, to) {
            Err(e)
                if cfg!(windows) && e.kind() == io::ErrorKind::PermissionDenied && tries < 10 =>
            {
                tries += 1;
                std::thread::sleep(std::time::Duration::from_millis(25));
            }
            other => return other,
        }
    }
}

/// Create the state directory if needed and refuse to use it unless it is a real
/// directory owned by us. Permissions are tightened to 0700.
pub fn ensure_private_dir(dir: &Path) -> io::Result<()> {
    if let Some(parent) = dir.parent() {
        fs::create_dir_all(parent)?;
    }
    #[cfg_attr(not(unix), allow(unused_mut))]
    let mut builder = fs::DirBuilder::new();
    #[cfg(unix)]
    builder.mode(0o700);
    match builder.create(dir) {
        Ok(()) => {}
        Err(e) if e.kind() == io::ErrorKind::AlreadyExists => {}
        Err(e) => return Err(e),
    }
    let meta = fs::symlink_metadata(dir)?;
    if !meta.file_type().is_dir() {
        return Err(io::Error::other(format!(
            "{} is not a directory",
            dir.display()
        )));
    }
    #[cfg(unix)]
    {
        if meta.uid() != unsafe { libc::getuid() } {
            return Err(io::Error::other(format!(
                "{} is not owned by the current user",
                dir.display()
            )));
        }
        if meta.permissions().mode() & 0o777 != 0o700 {
            fs::set_permissions(dir, fs::Permissions::from_mode(0o700))?;
        }
    }
    Ok(())
}

fn sample_path(dir: &Path, provider: &str) -> PathBuf {
    dir.join(format!("{provider}.json"))
}

pub fn load_sample(dir: &Path, provider: &str) -> io::Result<Option<Sample>> {
    let path = sample_path(dir, provider);
    let meta = match fs::symlink_metadata(&path) {
        Ok(m) => m,
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(None),
        Err(e) => return Err(e),
    };
    if !meta.file_type().is_file() {
        return Err(io::Error::other(format!(
            "{} is not a regular file",
            path.display()
        )));
    }
    let bytes = fs::read(&path)?;
    serde_json::from_slice(&bytes)
        .map(Some)
        .map_err(|e| io::Error::other(format!("corrupt state file {}: {e}", path.display())))
}

pub enum StoreOutcome {
    Stored,
    /// A newer sample is already stored (AR-01: reject older observations).
    IgnoredOlder,
}

/// Replace the provider's current sample atomically and append it to history.
pub fn store_sample(dir: &Path, sample: &Sample) -> io::Result<StoreOutcome> {
    ensure_private_dir(dir)?;
    if let Ok(Some(existing)) = load_sample(dir, &sample.provider)
        && existing.observed_at > sample.observed_at
    {
        return Ok(StoreOutcome::IgnoredOlder);
    }

    let json = serde_json::to_vec_pretty(sample).map_err(io::Error::other)?;
    write_atomic(dir, &format!("{}.json", sample.provider), &json)?;

    append_history(dir, sample)?;
    Ok(StoreOutcome::Stored)
}

/// Write `name` inside `dir` via a 0600 temp file and rename, so readers never see a partial file.
fn write_atomic(dir: &Path, name: &str, bytes: &[u8]) -> io::Result<()> {
    let target = dir.join(name);
    let tmp = dir.join(format!(".{name}.{}.tmp", std::process::id()));
    let result = (|| {
        let mut f = private_file_options()
            .write(true)
            .create_new(true)
            .open(&tmp)?;
        f.write_all(bytes)?;
        f.sync_all()?;
        drop(f); // Windows cannot rename a file that is still open
        rename_replacing(&tmp, &target)
    })();
    if result.is_err() {
        let _ = fs::remove_file(&tmp);
    }
    result
}

/// Outcome of the last active fetch for a pull-based provider, used for backoff.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct Attempt {
    pub at: i64,
    /// "ok", or a FetchError kind such as "unauthorized".
    pub outcome: String,
}

pub fn load_attempt(dir: &Path, provider: &str) -> Option<Attempt> {
    let path = dir.join(format!("{provider}.attempt.json"));
    if !fs::symlink_metadata(&path).ok()?.file_type().is_file() {
        return None;
    }
    serde_json::from_slice(&fs::read(path).ok()?).ok()
}

pub fn save_attempt(dir: &Path, provider: &str, attempt: &Attempt) -> io::Result<()> {
    ensure_private_dir(dir)?;
    let json = serde_json::to_vec(attempt).map_err(io::Error::other)?;
    write_atomic(dir, &format!("{provider}.attempt.json"), &json)
}

fn append_history(dir: &Path, sample: &Sample) -> io::Result<()> {
    let path = dir.join("history.jsonl");
    if fs::metadata(&path)
        .map(|m| m.len() > HISTORY_MAX_BYTES)
        .unwrap_or(false)
    {
        rename_replacing(&path, &dir.join("history.jsonl.1"))?;
    }
    if fs::symlink_metadata(&path).is_ok_and(|m| m.file_type().is_symlink()) {
        return Err(io::Error::other(format!("{} is a symlink", path.display())));
    }
    let mut f: File = private_file_options()
        .append(true)
        .create(true)
        .open(&path)?;
    let mut line = serde_json::to_vec(sample).map_err(io::Error::other)?;
    line.push(b'\n');
    f.write_all(&line)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{RECORD_VERSION, Window};

    fn temp_dir(name: &str) -> PathBuf {
        let d = std::env::temp_dir().join(format!("quotabar-test-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&d);
        d
    }

    fn sample(observed_at: i64, used: f64) -> Sample {
        Sample {
            version: RECORD_VERSION,
            provider: "claude".into(),
            source: "test".into(),
            observed_at,
            client_version: None,
            windows: vec![Window {
                id: "five_hour".into(),
                duration_secs: Some(18_000),
                used_percent: used,
                resets_at: None,
                pool: None,
            }],
            plan: None,
            usage_allowed: None,
        }
    }

    #[test]
    fn round_trip_with_private_permissions() {
        let dir = temp_dir("roundtrip");
        store_sample(&dir, &sample(100, 10.0)).unwrap();
        assert_eq!(
            load_sample(&dir, "claude").unwrap().unwrap(),
            sample(100, 10.0)
        );
        #[cfg(unix)]
        {
            assert_eq!(
                fs::metadata(&dir).unwrap().permissions().mode() & 0o777,
                0o700
            );
            let f = fs::metadata(dir.join("claude.json")).unwrap();
            assert_eq!(f.permissions().mode() & 0o777, 0o600);
        }
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn older_sample_is_ignored() {
        let dir = temp_dir("older");
        store_sample(&dir, &sample(200, 50.0)).unwrap();
        assert!(matches!(
            store_sample(&dir, &sample(100, 10.0)).unwrap(),
            StoreOutcome::IgnoredOlder
        ));
        assert_eq!(
            load_sample(&dir, "claude").unwrap().unwrap().observed_at,
            200
        );
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn attempt_round_trip() {
        let dir = temp_dir("attempt");
        assert!(load_attempt(&dir, "codex").is_none());
        let a = Attempt {
            at: 5,
            outcome: "unauthorized".into(),
        };
        save_attempt(&dir, "codex", &a).unwrap();
        assert_eq!(load_attempt(&dir, "codex"), Some(a));
        fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn missing_sample_is_none() {
        let dir = temp_dir("missing");
        assert!(load_sample(&dir, "claude").unwrap().is_none());
    }

    #[test]
    fn replaces_existing_sample() {
        let dir = temp_dir("replace");
        store_sample(&dir, &sample(100, 10.0)).unwrap();
        store_sample(&dir, &sample(200, 20.0)).unwrap();
        assert_eq!(
            load_sample(&dir, "claude").unwrap().unwrap(),
            sample(200, 20.0)
        );
        fs::remove_dir_all(&dir).unwrap();
    }

    #[cfg(unix)]
    #[test]
    fn refuses_symlinked_state_dir() {
        let dir = temp_dir("symlink");
        let real = temp_dir("symlink-real");
        fs::create_dir_all(&real).unwrap();
        std::os::unix::fs::symlink(&real, &dir).unwrap();
        assert!(ensure_private_dir(&dir).is_err());
        fs::remove_file(&dir).unwrap();
        fs::remove_dir_all(&real).unwrap();
    }
}
