//! Turns stored samples into a status view: freshness, remaining percent, countdowns.

use crate::model::{
    STALE_AFTER_SECS, Sample, format_duration, format_percent, remaining_percent, window_label,
    window_labels,
};
use chrono::{Local, TimeZone};
use serde::Serialize;

#[derive(Debug, Clone, Copy, Serialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum State {
    /// Observed within the last five minutes.
    Fresh,
    /// Last observation is older than five minutes; values are last-known.
    Stale,
    /// Client installed, but no observation received yet.
    Waiting,
    /// Client detected, but this build has no adapter for it.
    Unsupported,
    /// Signed out or login rejected; last-known values (if any) are still shown.
    Unauthorized,
    NotInstalled,
    Error,
}

#[derive(Debug, Serialize)]
pub struct WindowView {
    pub id: String,
    pub label: String,
    pub short_label: String,
    pub used_percent: f64,
    pub remaining_percent: f64,
    pub resets_at: Option<i64>,
    pub resets_in_secs: Option<i64>,
    /// The forecast reset time has passed but no fresh observation confirms it (ME-03).
    pub reset_pending: bool,
}

#[derive(Debug, Serialize)]
pub struct ProviderView {
    pub provider: String,
    pub state: State,
    pub observed_at: Option<i64>,
    pub age_secs: Option<i64>,
    pub source: Option<String>,
    pub client_version: Option<String>,
    pub plan: Option<String>,
    pub windows: Vec<WindowView>,
    pub message: Option<String>,
}

#[derive(Debug, Serialize)]
pub struct StatusReport {
    pub version: u32,
    pub generated_at: i64,
    pub providers: Vec<ProviderView>,
}

impl ProviderView {
    pub fn empty(provider: &str, state: State, message: Option<String>) -> Self {
        ProviderView {
            provider: provider.into(),
            state,
            observed_at: None,
            age_secs: None,
            source: None,
            client_version: None,
            plan: None,
            windows: Vec::new(),
            message,
        }
    }

    pub fn from_sample(sample: &Sample, now: i64) -> Self {
        let age = (now - sample.observed_at).max(0);
        let windows = sample
            .windows
            .iter()
            .map(|w| {
                let reset_pending = w
                    .resets_at
                    .is_some_and(|r| r <= now && r > sample.observed_at);
                let (label, short_label) = window_labels(w);
                WindowView {
                    id: w.id.clone(),
                    label,
                    short_label,
                    used_percent: w.used_percent,
                    remaining_percent: remaining_percent(w.used_percent),
                    resets_at: w.resets_at,
                    resets_in_secs: w.resets_at.map(|r| (r - now).max(0)),
                    reset_pending,
                }
            })
            .collect();
        ProviderView {
            provider: sample.provider.clone(),
            state: if age > STALE_AFTER_SECS {
                State::Stale
            } else {
                State::Fresh
            },
            observed_at: Some(sample.observed_at),
            age_secs: Some(age),
            source: Some(sample.source.clone()),
            client_version: sample.client_version.clone(),
            plan: sample.plan.clone(),
            windows,
            message: (sample.usage_allowed == Some(false))
                .then(|| "Provider reports included usage is currently blocked.".to_string()),
        }
    }

    /// Show last-known values under a different state, e.g. after a failed refresh.
    pub fn with_state(mut self, state: State, message: Option<String>) -> Self {
        self.state = state;
        if message.is_some() {
            self.message = message;
        }
        self
    }

    fn display_name(&self) -> &str {
        match self.provider.as_str() {
            "claude" => "Claude",
            "codex" => "Codex",
            other => other,
        }
    }

    fn title(&self) -> String {
        match &self.plan {
            Some(plan) => format!("{} ({plan})", self.display_name()),
            None => self.display_name().to_string(),
        }
    }
}

impl StatusReport {
    /// 0 when every installed provider is fresh, 2 for partial or stale data, 1 for failure
    /// or when nothing at all can be shown (AR-05).
    pub fn exit_code(&self) -> i32 {
        let relevant: Vec<_> = self
            .providers
            .iter()
            .filter(|p| p.state != State::NotInstalled)
            .collect();
        if relevant.is_empty()
            || relevant
                .iter()
                .all(|p| p.state == State::Error && p.windows.is_empty())
        {
            return 1;
        }
        let all_fresh = relevant
            .iter()
            .all(|p| p.state == State::Fresh && p.windows.iter().all(|w| !w.reset_pending));
        if all_fresh { 0 } else { 2 }
    }
}

fn local_time(ts: i64, now: i64) -> String {
    let Some(t) = Local.timestamp_opt(ts, 0).single() else {
        return "unknown".into();
    };
    let today = Local.timestamp_opt(now, 0).single().map(|n| n.date_naive());
    if Some(t.date_naive()) == today {
        t.format("%H:%M %Z").to_string()
    } else {
        t.format("%a %d %b %H:%M %Z").to_string()
    }
}

fn bar(remaining: f64) -> String {
    let filled = ((remaining / 10.0).round() as usize).min(10);
    format!("{}{}", "█".repeat(filled), "░".repeat(10 - filled))
}

/// Multi-line human output for `quotabar status`.
pub fn render_human(report: &StatusReport) -> String {
    let now = report.generated_at;
    let mut out = String::new();
    for p in &report.providers {
        let header = match p.state {
            State::Fresh | State::Stale => format!(
                "{}  ·  {}, observed {} ago via {}",
                p.title(),
                if p.state == State::Fresh {
                    "fresh"
                } else {
                    "STALE"
                },
                format_duration(p.age_secs.unwrap_or(0)),
                p.source.as_deref().unwrap_or("unknown"),
            ),
            State::Waiting => format!("{}  ·  waiting for first observation", p.display_name()),
            State::Unsupported => format!("{}  ·  usage limits not available", p.display_name()),
            State::NotInstalled => format!("{}  ·  not installed", p.display_name()),
            State::Unauthorized => match p.age_secs {
                Some(age) => format!(
                    "{}  ·  NOT SIGNED IN, last known values from {} ago",
                    p.title(),
                    format_duration(age)
                ),
                None => format!("{}  ·  not signed in", p.display_name()),
            },
            State::Error => match p.age_secs {
                Some(age) => format!(
                    "{}  ·  refresh failed, last known values from {} ago",
                    p.title(),
                    format_duration(age)
                ),
                None => format!("{}  ·  error", p.display_name()),
            },
        };
        out.push_str(&header);
        out.push('\n');

        for w in &p.windows {
            let reset = match (w.resets_at, w.reset_pending) {
                (Some(_), true) => "reset pending (awaiting fresh data)".to_string(),
                (Some(r), false) => format!(
                    "resets {} (in {})",
                    local_time(r, now),
                    format_duration(w.resets_in_secs.unwrap_or(0))
                ),
                (None, _) => "reset time unavailable".to_string(),
            };
            out.push_str(&format!(
                "  {:<7} {:>4} left  {}  {}\n",
                w.label,
                format_percent(w.remaining_percent),
                bar(w.remaining_percent),
                reset
            ));
        }
        if p.observed_at.is_some() {
            for id in ["five_hour", "seven_day"] {
                if p.provider == "claude" && !p.windows.iter().any(|w| w.id == id) {
                    out.push_str(&format!("  {:<7} unavailable\n", window_label(id)));
                }
            }
        }
        if let Some(msg) = &p.message {
            out.push_str(&format!("  {msg}\n"));
        }
    }
    out
}

/// One-line summary, e.g. `Claude 5h 76% · 2h 34m | 7d 58%`. Used by the statusLine hook
/// and `status --line` (handy for Waybar/Polybar).
pub fn render_line(report: &StatusReport) -> String {
    let parts: Vec<String> = report
        .providers
        .iter()
        .filter_map(|p| {
            if p.windows.is_empty() {
                let note = match p.state {
                    State::Unauthorized => "signed out",
                    State::Waiting => "waiting",
                    State::Error => "error",
                    _ => return None,
                };
                return Some(format!("{} {note}", p.display_name()));
            }
            let windows: Vec<String> = p
                .windows
                .iter()
                .enumerate()
                .map(|(i, w)| {
                    let mut s =
                        format!("{} {}", w.short_label, format_percent(w.remaining_percent));
                    if w.reset_pending {
                        s.push_str(" · reset?");
                    } else if i == 0
                        && let Some(secs) = w.resets_in_secs
                    {
                        s.push_str(&format!(" · {}", format_duration(secs)));
                    }
                    s
                })
                .collect();
            let stale = match p.state {
                State::Stale => " (stale)",
                State::Unauthorized => " (signed out)",
                State::Error => " (refresh failed)",
                _ => "",
            };
            Some(format!(
                "{} {}{}",
                p.display_name(),
                windows.join(" | "),
                stale
            ))
        })
        .collect();
    parts.join("  ")
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{RECORD_VERSION, Window};

    fn sample(observed_at: i64, windows: Vec<Window>) -> Sample {
        Sample {
            version: RECORD_VERSION,
            provider: "claude".into(),
            source: "test".into(),
            observed_at,
            client_version: None,
            windows,
            plan: None,
            usage_allowed: None,
        }
    }

    fn win(id: &str, used: f64, resets_at: Option<i64>) -> Window {
        Window {
            id: id.into(),
            duration_secs: None,
            used_percent: used,
            resets_at,
            pool: None,
        }
    }

    #[test]
    fn fresh_then_stale() {
        let s = sample(1000, vec![win("five_hour", 28.0, Some(10_000))]);
        assert_eq!(
            ProviderView::from_sample(&s, 1000 + 300).state,
            State::Fresh
        );
        assert_eq!(
            ProviderView::from_sample(&s, 1000 + 301).state,
            State::Stale
        );
    }

    #[test]
    fn twenty_eight_used_shows_seventy_two_left() {
        let s = sample(1000, vec![win("five_hour", 28.0, Some(1000 + 9240))]);
        let v = ProviderView::from_sample(&s, 1000);
        assert_eq!(v.windows[0].remaining_percent, 72.0);
        let report = StatusReport {
            version: 1,
            generated_at: 1000,
            providers: vec![v],
        };
        assert_eq!(render_line(&report), "Claude 5h 72% · 2h 34m");
    }

    #[test]
    fn crossing_reset_shows_pending() {
        let s = sample(1000, vec![win("five_hour", 90.0, Some(2000))]);
        let v = ProviderView::from_sample(&s, 2001);
        assert!(v.windows[0].reset_pending);
        let report = StatusReport {
            version: 1,
            generated_at: 2001,
            providers: vec![v],
        };
        assert_eq!(report.exit_code(), 2);
    }

    #[test]
    fn missing_weekly_is_shown_unavailable() {
        let s = sample(1000, vec![win("five_hour", 10.0, None)]);
        let report = StatusReport {
            version: 1,
            generated_at: 1000,
            providers: vec![ProviderView::from_sample(&s, 1000)],
        };
        let text = render_human(&report);
        assert!(text.contains("7-day   unavailable"), "{text}");
        assert!(text.contains("reset time unavailable"), "{text}");
    }

    #[test]
    fn codex_line_and_header() {
        let mut s = sample(
            1000,
            vec![
                Window {
                    id: "codex.primary".into(),
                    duration_secs: Some(18_000),
                    used_percent: 31.0,
                    resets_at: Some(1000 + 3600 * 4 + 600),
                    pool: None,
                },
                Window {
                    id: "codex.secondary".into(),
                    duration_secs: Some(604_800),
                    used_percent: 16.0,
                    resets_at: Some(1000 + 86_400 * 6),
                    pool: None,
                },
            ],
        );
        s.provider = "codex".into();
        s.plan = Some("plus".into());
        let v = ProviderView::from_sample(&s, 1000);
        let report = StatusReport {
            version: 1,
            generated_at: 1000,
            providers: vec![v],
        };
        assert_eq!(render_line(&report), "Codex 5h 69% · 4h 10m | 7d 84%");
        assert!(render_human(&report).starts_with("Codex (plus)  ·  fresh"));
    }

    #[test]
    fn unauthorized_keeps_last_known() {
        let s = sample(1000, vec![win("five_hour", 40.0, None)]);
        let v = ProviderView::from_sample(&s, 1060)
            .with_state(State::Unauthorized, Some("Run `codex login`.".into()));
        let report = StatusReport {
            version: 1,
            generated_at: 1060,
            providers: vec![v],
        };
        assert_eq!(render_line(&report), "Claude 5h 60% (signed out)");
        assert!(render_human(&report).contains("NOT SIGNED IN, last known values from 1m ago"));
        assert_eq!(report.exit_code(), 2);
    }

    #[test]
    fn line_shows_problems_without_data() {
        let report = StatusReport {
            version: 1,
            generated_at: 0,
            providers: vec![
                ProviderView::empty("claude", State::Waiting, None),
                ProviderView::empty("codex", State::Unauthorized, None),
                ProviderView::empty("gemini", State::NotInstalled, None),
            ],
        };
        assert_eq!(render_line(&report), "Claude waiting  Codex signed out");
    }

    #[test]
    fn exit_codes() {
        let fresh =
            ProviderView::from_sample(&sample(1000, vec![win("five_hour", 1.0, None)]), 1000);
        let missing = ProviderView::empty("codex", State::NotInstalled, None);
        let r = StatusReport {
            version: 1,
            generated_at: 1000,
            providers: vec![fresh, missing],
        };
        assert_eq!(r.exit_code(), 0);

        let waiting = ProviderView::empty("claude", State::Waiting, None);
        let r = StatusReport {
            version: 1,
            generated_at: 1000,
            providers: vec![waiting],
        };
        assert_eq!(r.exit_code(), 2);

        let none = ProviderView::empty("claude", State::NotInstalled, None);
        let r = StatusReport {
            version: 1,
            generated_at: 1000,
            providers: vec![none],
        };
        assert_eq!(r.exit_code(), 1);
    }
}
