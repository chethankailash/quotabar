//! The normalized record every provider adapter produces.

use serde::{Deserialize, Serialize};

pub const RECORD_VERSION: u32 = 1;

/// Samples older than this are shown as stale (ME-03).
pub const STALE_AFTER_SECS: i64 = 5 * 60;

/// One rate-limit window (for example Claude's 5-hour allowance).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct Window {
    /// Provider identifier, e.g. "five_hour" or "seven_day".
    pub id: String,
    /// Window length when known.
    pub duration_secs: Option<u64>,
    /// Percent used as the provider reported it, 0..=100.
    pub used_percent: f64,
    /// UTC epoch seconds of the forecast reset, when reported.
    pub resets_at: Option<i64>,
    /// Separate quota pool this window belongs to, when not the provider's default
    /// (IN-04: model-specific limits stay distinct).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pool: Option<String>,
}

/// One observation from a provider. Only allowlisted numbers are kept.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct Sample {
    pub version: u32,
    pub provider: String,
    pub source: String,
    /// UTC epoch seconds when QuotaBar received this observation.
    pub observed_at: i64,
    /// Version of the provider client that produced it, sanitized.
    pub client_version: Option<String>,
    pub windows: Vec<Window>,
    /// Subscription plan, when the provider reports it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub plan: Option<String>,
    /// Provider's own verdict on whether included usage is allowed right now.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub usage_allowed: Option<bool>,
}

/// Remaining percent, per ME-01. Precision is preserved; rounding happens at display.
pub fn remaining_percent(used: f64) -> f64 {
    (100.0 - used).clamp(0.0, 100.0)
}

/// Format a remaining percentage for display, showing "<1%" for small positive values.
pub fn format_percent(p: f64) -> String {
    if p > 0.0 && p < 1.0 {
        "<1%".to_string()
    } else {
        format!("{:.0}%", p.floor())
    }
}

pub fn window_label(id: &str) -> &str {
    match id {
        "five_hour" => "5-hour",
        "seven_day" => "7-day",
        other => other,
    }
}

pub fn window_short_label(id: &str) -> &str {
    match id {
        "five_hour" => "5h",
        "seven_day" => "7d",
        other => other,
    }
}

fn duration_labels(secs: u64) -> Option<(String, String)> {
    let (n, long, short) = if secs == 0 {
        return None;
    } else if secs.is_multiple_of(86_400) {
        (secs / 86_400, "day", "d")
    } else if secs.is_multiple_of(3_600) {
        (secs / 3_600, "hour", "h")
    } else if secs.is_multiple_of(60) {
        (secs / 60, "min", "m")
    } else {
        return None;
    };
    Some((format!("{n}-{long}"), format!("{n}{short}")))
}

/// (long, short) labels such as ("5-hour", "5h"), prefixed with the pool when present.
pub fn window_labels(w: &Window) -> (String, String) {
    let (long, short) = w
        .duration_secs
        .and_then(duration_labels)
        .unwrap_or_else(|| {
            (
                window_label(&w.id).to_string(),
                window_short_label(&w.id).to_string(),
            )
        });
    match &w.pool {
        Some(p) => (format!("{p} {long}"), format!("{p} {short}")),
        None => (long, short),
    }
}

/// "2h 34m", "5d 3h", "45s".
pub fn format_duration(secs: i64) -> String {
    let secs = secs.max(0);
    let (d, h, m) = (secs / 86_400, (secs % 86_400) / 3_600, (secs % 3_600) / 60);
    if d > 0 {
        format!("{d}d {h}h")
    } else if h > 0 {
        format!("{h}h {m}m")
    } else if m > 0 {
        format!("{m}m")
    } else {
        format!("{secs}s")
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn remaining_is_100_minus_used() {
        assert_eq!(remaining_percent(28.0), 72.0);
        assert_eq!(remaining_percent(23.5), 76.5);
        assert_eq!(remaining_percent(120.0), 0.0);
    }

    #[test]
    fn percent_formatting() {
        assert_eq!(format_percent(72.0), "72%");
        assert_eq!(format_percent(76.5), "76%");
        assert_eq!(format_percent(0.4), "<1%");
        assert_eq!(format_percent(0.0), "0%");
    }

    #[test]
    fn labels_from_duration() {
        let mut w = Window {
            id: "x".into(),
            duration_secs: Some(300 * 60),
            used_percent: 0.0,
            resets_at: None,
            pool: None,
        };
        assert_eq!(window_labels(&w), ("5-hour".into(), "5h".into()));
        w.duration_secs = Some(10_080 * 60);
        assert_eq!(window_labels(&w), ("7-day".into(), "7d".into()));
        w.duration_secs = Some(90 * 60);
        assert_eq!(window_labels(&w), ("90-min".into(), "90m".into()));
        w.pool = Some("gpt-5-pro".into());
        assert_eq!(window_labels(&w).1, "gpt-5-pro 90m");
        let c = Window {
            id: "seven_day".into(),
            duration_secs: None,
            used_percent: 0.0,
            resets_at: None,
            pool: None,
        };
        assert_eq!(window_labels(&c), ("7-day".into(), "7d".into()));
    }

    #[test]
    fn duration_formatting() {
        assert_eq!(format_duration(2 * 3600 + 34 * 60 + 10), "2h 34m");
        assert_eq!(format_duration(5 * 86_400 + 3 * 3600), "5d 3h");
        assert_eq!(format_duration(12 * 60), "12m");
        assert_eq!(format_duration(45), "45s");
        assert_eq!(format_duration(-5), "0s");
    }
}
