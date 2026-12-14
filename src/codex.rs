//! Codex adapter: asks the installed `codex app-server` for account rate limits (IN-03).
//!
//! Protocol (verified against `codex app-server generate-json-schema`, codex-cli 0.175.0):
//! newline-delimited JSON-RPC over the child's stdio.
//!   -> {"id":1,"method":"initialize","params":{"clientInfo":{...}}}
//!   <- {"id":1,"result":{...}}
//!   -> {"method":"initialized"}
//!   -> {"id":2,"method":"account/rateLimits/read","params":{"excludeResetCreditDetails":true}}
//!   <- {"id":2,"result":{"rateLimits":{...},"rateLimitsByLimitId":{...}}}
//!
//! This is the only request QuotaBar sends. In particular it never calls the method that
//! consumes rate-limit reset credits (UX-05). The account id in the response is ignored.

use crate::model::{RECORD_VERSION, Sample, Window};
use serde_json::{Map, Value, json};
use std::io::{BufRead, BufReader, Read, Write};
#[cfg(unix)]
use std::os::unix::process::CommandExt;
#[cfg(windows)]
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::mpsc;
use std::time::{Duration, Instant};

/// Unanswered reads time out after ten seconds (NF-03).
pub const TIMEOUT: Duration = Duration::from_secs(10);
const MAX_LINE_BYTES: u64 = 1024 * 1024;

/// Environment passed to the child. Everything else is dropped (SE-03). Proxy and CA
/// variables are kept so the user's network policy still applies (SE-05).
const ENV_ALLOWLIST: &[&str] = &[
    "HOME",
    "USER",
    "LOGNAME",
    "PATH",
    "LANG",
    "LC_ALL",
    "TZ",
    "TMPDIR",
    "XDG_CONFIG_HOME",
    "XDG_DATA_HOME",
    "XDG_STATE_HOME",
    "XDG_CACHE_HOME",
    "XDG_RUNTIME_DIR",
    "CODEX_HOME",
    "HTTPS_PROXY",
    "https_proxy",
    "HTTP_PROXY",
    "http_proxy",
    "ALL_PROXY",
    "all_proxy",
    "NO_PROXY",
    "no_proxy",
    "SSL_CERT_FILE",
    "SSL_CERT_DIR",
    // Windows: profile folders, and what cmd.exe (for npm's codex.cmd) and Node need.
    // Names are case-insensitive there; elsewhere these are simply unset.
    "USERPROFILE",
    "USERNAME",
    "HOMEDRIVE",
    "HOMEPATH",
    "APPDATA",
    "LOCALAPPDATA",
    "PROGRAMDATA",
    "PROGRAMFILES",
    "SYSTEMROOT",
    "SYSTEMDRIVE",
    "WINDIR",
    "COMSPEC",
    "PATHEXT",
    "TEMP",
    "TMP",
];

/// Windows `CREATE_NO_WINDOW`: no console window flashes up when a GUI app runs us.
#[cfg(windows)]
const CREATE_NO_WINDOW: u32 = 0x0800_0000;

#[derive(Debug, PartialEq)]
pub enum FetchError {
    /// Not signed in, or the saved login was rejected. Do not retry automatically.
    Unauthorized,
    /// The account or provider has no usage endpoint.
    Unsupported,
    Timeout,
    /// Anything else. The text is QuotaBar's own description, never raw provider output.
    Failed(String),
}

impl FetchError {
    pub fn describe(&self) -> String {
        match self {
            FetchError::Unauthorized => {
                "Codex is not signed in or its login expired. Run `codex login`.".into()
            }
            FetchError::Unsupported => "This Codex account does not report usage limits.".into(),
            FetchError::Timeout => "Codex did not answer within 10 seconds.".into(),
            FetchError::Failed(why) => format!("Could not read Codex usage: {why}."),
        }
    }

    /// Short machine-readable kind for state files and JSON output.
    pub fn kind(&self) -> &'static str {
        match self {
            FetchError::Unauthorized => "unauthorized",
            FetchError::Unsupported => "unsupported",
            FetchError::Timeout => "timeout",
            FetchError::Failed(_) => "failed",
        }
    }
}

/// Absolute path of `codex` on PATH, if any.
pub fn find_codex() -> Option<PathBuf> {
    crate::find_on_path("codex")
}

/// Kills the app-server's whole process group when dropped, so no children outlive us.
struct ChildGuard(Child);

impl Drop for ChildGuard {
    fn drop(&mut self) {
        drop(self.0.stdin.take());
        let deadline = Instant::now() + Duration::from_millis(500);
        while Instant::now() < deadline {
            if let Ok(Some(_)) = self.0.try_wait() {
                break;
            }
            std::thread::sleep(Duration::from_millis(20));
        }
        kill_tree(&mut self.0);
    }
}

#[cfg(unix)]
fn kill_tree(child: &mut Child) {
    let pgid = child.id() as i32;
    // The child leads its own process group (see `process_group(0)` below).
    unsafe {
        libc::kill(-pgid, libc::SIGTERM);
    }
    let _ = child.kill();
    let _ = child.wait();
    unsafe {
        libc::kill(-pgid, libc::SIGKILL);
    }
}

/// npm installs `codex.cmd`, so the tree is cmd.exe -> node -> codex.exe; killing the
/// direct child alone would leave the others running.
#[cfg(windows)]
fn kill_tree(child: &mut Child) {
    if let Ok(None) = child.try_wait() {
        let system = std::env::var_os("SYSTEMROOT").unwrap_or_else(|| r"C:\Windows".into());
        let taskkill = Path::new(&system).join("System32").join("taskkill.exe");
        let _ = Command::new(taskkill)
            .args(["/T", "/F", "/PID", &child.id().to_string()])
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .status();
    }
    let _ = child.kill();
    let _ = child.wait();
}

#[cfg(not(any(unix, windows)))]
fn kill_tree(child: &mut Child) {
    let _ = child.kill();
    let _ = child.wait();
}

fn send(stdin: &mut impl Write, msg: &Value) -> Result<(), FetchError> {
    let mut line = serde_json::to_vec(msg).map_err(|e| FetchError::Failed(e.to_string()))?;
    line.push(b'\n');
    stdin
        .write_all(&line)
        .and_then(|()| stdin.flush())
        .map_err(|_| FetchError::Failed("app-server closed its input".into()))
}

pub fn fetch(codex: &Path, now: impl Fn() -> i64) -> Result<Sample, FetchError> {
    let mut cmd = Command::new(codex);
    cmd.arg("app-server")
        .env_clear()
        .envs(
            ENV_ALLOWLIST
                .iter()
                .filter_map(|k| std::env::var_os(k).map(|v| (*k, v))),
        )
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::null()); // never read or persisted (SE-01)
    #[cfg(unix)]
    cmd.process_group(0);
    #[cfg(windows)]
    cmd.creation_flags(CREATE_NO_WINDOW);
    let child = cmd
        .spawn()
        .map_err(|e| FetchError::Failed(format!("cannot start codex app-server ({})", e.kind())))?;
    let mut guard = ChildGuard(child);
    let mut stdin = guard.0.stdin.take().expect("stdin is piped");
    let stdout = guard.0.stdout.take().expect("stdout is piped");

    let (tx, rx) = mpsc::channel::<Result<Vec<u8>, String>>();
    std::thread::spawn(move || {
        let mut reader = BufReader::new(stdout);
        loop {
            let mut buf = Vec::new();
            match (&mut reader)
                .take(MAX_LINE_BYTES + 1)
                .read_until(b'\n', &mut buf)
            {
                Ok(0) => break,
                Ok(_) if buf.len() as u64 > MAX_LINE_BYTES => {
                    let _ = tx.send(Err("app-server sent an oversized message".into()));
                    break;
                }
                Ok(_) => {
                    if tx.send(Ok(buf)).is_err() {
                        break;
                    }
                }
                Err(_) => break,
            }
        }
    });

    let client_version = env!("CARGO_PKG_VERSION");
    send(
        &mut stdin,
        &json!({"id": 1, "method": "initialize", "params": {
            "clientInfo": {"name": "quotabar", "title": "QuotaBar", "version": client_version}
        }}),
    )?;

    let deadline = Instant::now() + TIMEOUT;
    let mut server_version = None;
    loop {
        let remaining = deadline.saturating_duration_since(Instant::now());
        let line = match rx.recv_timeout(remaining) {
            Ok(Ok(line)) => line,
            Ok(Err(why)) => return Err(FetchError::Failed(why)),
            Err(mpsc::RecvTimeoutError::Timeout) => return Err(FetchError::Timeout),
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                return Err(FetchError::Failed("app-server exited unexpectedly".into()));
            }
        };
        let Ok(msg) = serde_json::from_slice::<Value>(&line) else {
            continue; // not JSON-RPC; ignore
        };
        match msg.get("id").and_then(Value::as_i64) {
            Some(1) => {
                if msg.get("error").is_some() {
                    return Err(FetchError::Failed(
                        "app-server rejected initialization".into(),
                    ));
                }
                server_version = msg
                    .pointer("/result/userAgent")
                    .and_then(Value::as_str)
                    .and_then(version_from_user_agent);
                send(&mut stdin, &json!({"method": "initialized"}))?;
                send(
                    &mut stdin,
                    &json!({"id": 2, "method": "account/rateLimits/read",
                            "params": {"excludeResetCreditDetails": true}}),
                )?;
            }
            Some(2) => {
                if let Some(err) = msg.get("error") {
                    return Err(classify_error(err));
                }
                let result = msg
                    .get("result")
                    .ok_or_else(|| FetchError::Failed("response had no result".into()))?;
                let mut sample = parse_rate_limits(result, now())?;
                sample.client_version = server_version;
                return Ok(sample);
            }
            _ => {} // notifications such as remoteControl/status/changed
        }
    }
}

/// The user agent looks like `quotabar/0.175.0 (Ubuntu ...)`; the version is the server's.
fn version_from_user_agent(ua: &str) -> Option<String> {
    let v = ua.split_whitespace().next()?.split('/').nth(1)?;
    (v.len() <= 32
        && !v.is_empty()
        && v.chars()
            .all(|c| c.is_ascii_alphanumeric() || ".-+".contains(c)))
    .then(|| v.to_string())
}

fn classify_error(err: &Value) -> FetchError {
    if err.pointer("/data/reason").and_then(Value::as_str) == Some("usageUnavailable") {
        return FetchError::Unsupported;
    }
    let message = err
        .get("message")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_ascii_lowercase();
    let auth_markers = [
        "401",
        "unauthorized",
        "not logged in",
        "sign in",
        "login",
        "authentication",
    ];
    if auth_markers.iter().any(|m| message.contains(m)) {
        FetchError::Unauthorized
    } else {
        let code = err.get("code").and_then(Value::as_i64).unwrap_or(0);
        FetchError::Failed(format!("app-server error {code}"))
    }
}

fn sanitize_label(s: &str) -> Option<String> {
    let ok = !s.is_empty()
        && s.len() <= 40
        && s.chars()
            .all(|c| c.is_ascii_alphanumeric() || " ._-".contains(c));
    ok.then(|| s.to_string())
}

fn parse_window(v: &Value) -> Option<(f64, Option<u64>, Option<i64>)> {
    let obj = v.as_object()?;
    let used = obj.get("usedPercent")?.as_f64()?;
    if !used.is_finite() || !(0.0..=100.0).contains(&used) {
        return None;
    }
    let duration = obj
        .get("windowDurationMins")
        .and_then(Value::as_u64)
        .filter(|m| *m > 0 && *m <= 366 * 24 * 60)
        .map(|m| m * 60);
    let resets_at = obj
        .get("resetsAt")
        .and_then(Value::as_i64)
        .filter(|t| *t > 0 && *t < 32_503_680_000);
    Some((used, duration, resets_at))
}

/// Map an `account/rateLimits/read` result into a Sample. Each pool and window is kept
/// separately; pools are never added together (IN-04).
pub fn parse_rate_limits(result: &Value, now: i64) -> Result<Sample, FetchError> {
    let mut buckets: Vec<(String, &Map<String, Value>)> = Vec::new();
    if let Some(by_id) = result.get("rateLimitsByLimitId").and_then(Value::as_object) {
        for (id, snap) in by_id {
            if let Some(snap) = snap.as_object() {
                buckets.push((id.clone(), snap));
            }
        }
    }
    if buckets.is_empty()
        && let Some(snap) = result.get("rateLimits").and_then(Value::as_object)
    {
        let id = snap
            .get("limitId")
            .and_then(Value::as_str)
            .unwrap_or("codex");
        buckets.push((id.to_string(), snap));
    }
    // Default pool first, the rest in a stable order.
    buckets.sort_by_key(|(id, _)| (id != "codex", id.clone()));

    let mut windows = Vec::new();
    let mut plan = None;
    for (id, snap) in &buckets {
        let Some(id) = sanitize_label(id) else {
            continue;
        };
        let pool = if id == "codex" {
            None
        } else {
            Some(
                snap.get("limitName")
                    .and_then(Value::as_str)
                    .and_then(sanitize_label)
                    .unwrap_or_else(|| id.clone()),
            )
        };
        if plan.is_none() {
            plan = snap
                .get("planType")
                .and_then(Value::as_str)
                .and_then(sanitize_label);
        }
        for slot in ["primary", "secondary"] {
            if let Some((used, duration_secs, resets_at)) = snap.get(slot).and_then(parse_window) {
                windows.push(Window {
                    id: format!("{id}.{slot}"),
                    duration_secs,
                    used_percent: used,
                    resets_at,
                    pool: pool.clone(),
                });
            }
        }
    }

    if windows.is_empty() {
        return Err(FetchError::Unsupported);
    }
    Ok(Sample {
        version: RECORD_VERSION,
        provider: "codex".into(),
        source: "codex-app-server".into(),
        observed_at: now,
        client_version: None,
        windows,
        plan: plan.filter(|p| p != "unknown"),
        usage_allowed: result.get("ordinaryUsageAllowed").and_then(Value::as_bool),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture(name: &str) -> Value {
        let path = format!("{}/tests/fixtures/{name}", env!("CARGO_MANIFEST_DIR"));
        serde_json::from_slice(&std::fs::read(path).unwrap()).unwrap()
    }

    #[test]
    fn maps_observed_response() {
        let s = parse_rate_limits(&fixture("codex_rate_limits.json"), 1000).unwrap();
        assert_eq!(s.provider, "codex");
        assert_eq!(s.plan.as_deref(), Some("plus"));
        assert_eq!(s.usage_allowed, Some(true));
        assert_eq!(
            s.windows.len(),
            2,
            "rateLimits mirror must not be double counted"
        );
        assert_eq!(s.windows[0].id, "codex.primary");
        assert_eq!(s.windows[0].used_percent, 31.0);
        assert_eq!(s.windows[0].duration_secs, Some(300 * 60));
        assert_eq!(s.windows[0].resets_at, Some(1_796_934_766));
        assert_eq!(s.windows[1].duration_secs, Some(10_080 * 60));
        assert_eq!(s.windows[0].pool, None);
    }

    #[test]
    fn account_id_is_never_stored() {
        let s = parse_rate_limits(&fixture("codex_rate_limits.json"), 1000).unwrap();
        let stored = serde_json::to_string(&s).unwrap();
        assert!(!stored.contains("SYNTHETIC"), "{stored}");
        assert!(!stored.contains("balance"), "{stored}");
    }

    #[test]
    fn pools_stay_separate_and_bad_windows_are_dropped() {
        let s = parse_rate_limits(&fixture("codex_multi_pool.json"), 1000).unwrap();
        assert_eq!(s.usage_allowed, Some(false));
        let ids: Vec<_> = s.windows.iter().map(|w| w.id.as_str()).collect();
        assert_eq!(ids, ["codex.primary", "codex_bengalfox.primary"]);
        assert_eq!(s.windows[1].pool.as_deref(), Some("GPT-5.3-Codex-Spark"));
        assert_eq!(s.windows[0].used_percent, 100.0);
    }

    #[test]
    fn falls_back_to_single_bucket_view() {
        let v = json!({"rateLimits": {"primary": {"usedPercent": 50}}});
        let s = parse_rate_limits(&v, 1000).unwrap();
        assert_eq!(s.windows.len(), 1);
        assert_eq!(s.windows[0].duration_secs, None);
        assert_eq!(s.windows[0].resets_at, None);
    }

    #[test]
    fn no_windows_is_unsupported() {
        let v = json!({"rateLimits": {"primary": null, "secondary": null}});
        assert_eq!(parse_rate_limits(&v, 1000), Err(FetchError::Unsupported));
    }

    #[test]
    fn error_classification() {
        let observed_401 = json!({"code": -32603, "message":
            "failed to fetch codex rate limits: GET https://chatgpt.com/backend-api/wham/usage failed: 401 Unauthorized"});
        assert_eq!(classify_error(&observed_401), FetchError::Unauthorized);
        let unavailable =
            json!({"code": -32600, "message": "x", "data": {"reason": "usageUnavailable"}});
        assert_eq!(classify_error(&unavailable), FetchError::Unsupported);
        let other = json!({"code": -32603, "message": "connection reset"});
        assert_eq!(
            classify_error(&other),
            FetchError::Failed("app-server error -32603".into())
        );
    }

    #[test]
    fn user_agent_version() {
        assert_eq!(
            version_from_user_agent("quotabar/0.175.0 (Ubuntu 26.4.0; x86_64) gnome-terminal")
                .as_deref(),
            Some("0.175.0")
        );
        assert_eq!(version_from_user_agent("garbage"), None);
    }
}
