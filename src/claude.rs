//! Claude Code adapter: parses the JSON Claude Code sends to a statusLine command (IN-01).
//!
//! Only `rate_limits.five_hour`, `rate_limits.seven_day` and the client version are read.
//! Everything else in the payload (paths, session ids, transcript locations) is ignored
//! and never stored (SE-01).

use crate::model::{RECORD_VERSION, Sample, Window};
use serde_json::Value;

/// Payloads larger than this are rejected outright (SE-03).
pub const MAX_INPUT_BYTES: usize = 1024 * 1024;

const WINDOWS: [(&str, u64); 2] = [("five_hour", 5 * 3600), ("seven_day", 7 * 86_400)];

/// Parse a statusLine payload. Returns `Ok(None)` when the payload is valid but carries no
/// rate-limit data (API-key users, or before the session's first response).
pub fn parse_statusline(input: &[u8], now: i64) -> Result<Option<Sample>, String> {
    if input.len() > MAX_INPUT_BYTES {
        return Err(format!("input larger than {MAX_INPUT_BYTES} bytes"));
    }
    let root: Value = serde_json::from_slice(input).map_err(|e| format!("invalid JSON: {e}"))?;
    let root = root
        .as_object()
        .ok_or("statusLine input is not a JSON object")?;

    let windows: Vec<Window> = match root.get("rate_limits").and_then(Value::as_object) {
        Some(limits) => WINDOWS
            .iter()
            .filter_map(|(id, duration)| {
                parse_window(limits.get(*id)?).map(|(used, resets_at)| Window {
                    id: (*id).to_string(),
                    duration_secs: Some(*duration),
                    used_percent: used,
                    resets_at,
                    pool: None,
                })
            })
            .collect(),
        None => Vec::new(),
    };

    if windows.is_empty() {
        return Ok(None);
    }

    Ok(Some(Sample {
        version: RECORD_VERSION,
        provider: "claude".into(),
        source: "claude-code-statusline".into(),
        observed_at: now,
        client_version: root
            .get("version")
            .and_then(Value::as_str)
            .and_then(sanitize_version),
        windows,
        plan: None,
        usage_allowed: None,
    }))
}

/// A window is usable only if `used_percentage` is a finite number in 0..=100.
/// A malformed `resets_at` is dropped rather than failing the whole window.
fn parse_window(v: &Value) -> Option<(f64, Option<i64>)> {
    let obj = v.as_object()?;
    let used = obj.get("used_percentage")?.as_f64()?;
    if !used.is_finite() || !(0.0..=100.0).contains(&used) {
        return None;
    }
    let resets_at = obj
        .get("resets_at")
        .and_then(Value::as_i64)
        .filter(|t| *t > 0 && *t < 32_503_680_000); // before year 3000
    Some((used, resets_at))
}

fn sanitize_version(v: &str) -> Option<String> {
    let ok = !v.is_empty()
        && v.len() <= 32
        && v.chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | '+'));
    ok.then(|| v.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: i64 = 1_738_420_000;

    fn fixture(name: &str) -> Vec<u8> {
        std::fs::read(format!(
            "{}/tests/fixtures/{name}",
            env!("CARGO_MANIFEST_DIR")
        ))
        .unwrap()
    }

    #[test]
    fn parses_documented_payload() {
        let s = parse_statusline(&fixture("claude_full.json"), NOW)
            .unwrap()
            .unwrap();
        assert_eq!(s.provider, "claude");
        assert_eq!(s.client_version.as_deref(), Some("2.1.90"));
        assert_eq!(s.windows.len(), 2);
        assert_eq!(s.windows[0].id, "five_hour");
        assert_eq!(s.windows[0].used_percent, 23.5);
        assert_eq!(s.windows[0].resets_at, Some(1_738_425_600));
        assert_eq!(s.windows[1].id, "seven_day");
    }

    #[test]
    fn stores_nothing_sensitive() {
        let s = parse_statusline(&fixture("claude_full.json"), NOW)
            .unwrap()
            .unwrap();
        let stored = serde_json::to_string(&s).unwrap();
        for leak in [
            "cwd",
            "transcript",
            "session",
            "/path",
            "anthropics",
            "abc123",
        ] {
            assert!(
                !stored.contains(leak),
                "stored record contains {leak}: {stored}"
            );
        }
    }

    #[test]
    fn missing_weekly_window_is_valid() {
        let s = parse_statusline(&fixture("claude_five_hour_only.json"), NOW)
            .unwrap()
            .unwrap();
        assert_eq!(s.windows.len(), 1);
        assert_eq!(s.windows[0].id, "five_hour");
    }

    #[test]
    fn no_rate_limits_yields_none() {
        assert_eq!(
            parse_statusline(&fixture("claude_no_limits.json"), NOW).unwrap(),
            None
        );
    }

    #[test]
    fn rejects_out_of_range_and_wrong_types() {
        let input = br#"{"rate_limits":{"five_hour":{"used_percentage":150,"resets_at":1},
                        "seven_day":{"used_percentage":"40","resets_at":1}}}"#;
        assert_eq!(parse_statusline(input, NOW).unwrap(), None);
    }

    #[test]
    fn bad_reset_keeps_usage() {
        let input = br#"{"rate_limits":{"five_hour":{"used_percentage":10,"resets_at":"soon"}}}"#;
        let s = parse_statusline(input, NOW).unwrap().unwrap();
        assert_eq!(s.windows[0].resets_at, None);
    }

    #[test]
    fn rejects_malformed_and_oversized_input() {
        assert!(parse_statusline(b"not json", NOW).is_err());
        assert!(parse_statusline(b"[1,2]", NOW).is_err());
        let big = vec![b' '; MAX_INPUT_BYTES + 1];
        assert!(parse_statusline(&big, NOW).is_err());
    }

    #[test]
    fn hostile_version_is_dropped() {
        let input =
            br#"{"version":"1.0; rm -rf /","rate_limits":{"five_hour":{"used_percentage":1}}}"#;
        let s = parse_statusline(input, NOW).unwrap().unwrap();
        assert_eq!(s.client_version, None);
    }
}
