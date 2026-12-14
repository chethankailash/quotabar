//! QuotaBar proof of concept: a read-only CLI that shows how much Claude Code and Codex
//! allowance is left and when each window resets.

mod claude;
mod codex;
mod model;
mod setup;
mod status;
mod store;

use clap::{Parser, Subcommand, ValueEnum};
use status::{ProviderView, State, StatusReport};
use std::io::Read;
use std::path::Path;
use std::process::ExitCode;

#[derive(Parser)]
#[command(
    name = "quotabar",
    version,
    about = "Shows remaining AI coding allowance and reset times"
)]
struct Cli {
    #[command(subcommand)]
    command: Command,
}

#[derive(Clone, Copy, ValueEnum, PartialEq)]
enum Provider {
    Claude,
    Codex,
}

#[derive(Subcommand)]
enum Command {
    /// Show remaining allowance. Exit 0 = fresh, 2 = partial or stale, 1 = failure.
    Status {
        /// Machine-readable JSON on stdout.
        #[arg(long, conflicts_with = "line")]
        json: bool,
        /// Single-line summary (for Waybar, Polybar, tmux, shell prompts).
        #[arg(long)]
        line: bool,
        /// Only show one provider.
        #[arg(long, value_enum)]
        provider: Option<Provider>,
        /// Ask Codex again now, even after a recent failure (30-second minimum gap).
        #[arg(long)]
        refresh: bool,
    },
    /// Receive a provider's status payload on stdin (called by Claude Code, not by you).
    Hook {
        #[arg(value_enum)]
        provider: HookProvider,
        /// Print nothing; use when composing with your own statusLine script.
        #[arg(long)]
        quiet: bool,
    },
    /// Connect a provider. Previews the change unless --apply is given.
    Setup {
        #[arg(value_enum)]
        provider: HookProvider,
        #[arg(long, conflicts_with = "undo")]
        apply: bool,
        /// Remove QuotaBar's statusLine entry (only if QuotaBar owns it).
        #[arg(long)]
        undo: bool,
    },
    /// Delete all QuotaBar state (current samples and history).
    Purge {
        #[arg(long)]
        yes: bool,
    },
}

#[derive(Clone, Copy, ValueEnum)]
enum HookProvider {
    Claude,
}

fn now() -> i64 {
    chrono::Utc::now().timestamp()
}

/// The user's home directory: `HOME`, or `USERPROFILE` on Windows.
pub(crate) fn home_dir() -> std::io::Result<std::path::PathBuf> {
    let var = if cfg!(windows) { "USERPROFILE" } else { "HOME" };
    match std::env::var_os(var) {
        Some(h) if !h.is_empty() => Ok(std::path::PathBuf::from(h)),
        _ => Err(std::io::Error::other(format!("{var} is not set"))),
    }
}

#[cfg(unix)]
fn is_executable(p: &Path) -> bool {
    std::fs::metadata(p)
        .map(|m| {
            m.is_file() && std::os::unix::fs::PermissionsExt::mode(&m.permissions()) & 0o111 != 0
        })
        .unwrap_or(false)
}

#[cfg(not(unix))]
fn is_executable(p: &Path) -> bool {
    std::fs::metadata(p).map(|m| m.is_file()).unwrap_or(false)
}

/// File names `binary` may have on disk: itself on Unix; on Windows each `PATHEXT`
/// extension (`codex.cmd` from npm, `claude.exe`, ...).
fn executable_names(binary: &str) -> Vec<String> {
    if !cfg!(windows) {
        return vec![binary.to_string()];
    }
    let pathext = std::env::var("PATHEXT").unwrap_or_else(|_| ".COM;.EXE;.BAT;.CMD".into());
    pathext
        .split(';')
        .filter(|e| !e.is_empty())
        .map(|e| format!("{binary}{}", e.to_ascii_lowercase()))
        .collect()
}

/// Absolute path of an executable on PATH.
pub(crate) fn find_on_path(binary: &str) -> Option<std::path::PathBuf> {
    let paths = std::env::var_os("PATH")?;
    let names = executable_names(binary);
    std::env::split_paths(&paths)
        .filter(|dir| dir.is_absolute())
        .flat_map(|dir| names.iter().map(move |n| dir.join(n)))
        .find(|p| is_executable(p))
}

/// Whether Claude Code looks installed: `claude` on PATH, or its config folder exists.
/// The folder covers installs whose binary is not on PATH, such as the Claude desktop app.
fn claude_detected() -> bool {
    find_on_path("claude").is_some()
        || setup::claude_settings_path()
            .ok()
            .and_then(|p| p.parent().map(Path::is_dir))
            .unwrap_or(false)
}

fn claude_view(dir: &Path, now: i64) -> ProviderView {
    match store::load_sample(dir, "claude") {
        Ok(Some(sample)) => ProviderView::from_sample(&sample, now),
        Ok(None) if claude_detected() => ProviderView::empty(
            "claude",
            State::Waiting,
            Some(
                "No data yet. Run `quotabar setup claude`, then send a message in Claude Code; \
                 values update only while Claude Code is active."
                    .into(),
            ),
        ),
        Ok(None) => ProviderView::empty("claude", State::NotInstalled, None),
        Err(e) => ProviderView::empty("claude", State::Error, Some(e.to_string())),
    }
}

/// A successful Codex read is reused for this long; also the minimum gap for --refresh (NF-02).
const CODEX_CACHE_SECS: i64 = 30;
/// Wait this long after a failed read before asking again.
const CODEX_RETRY_AFTER_ERROR_SECS: i64 = 120;
/// Never retry a rejected login continuously (SE-05).
const CODEX_RETRY_AFTER_UNAUTHORIZED_SECS: i64 = 15 * 60;

fn codex_error_state(kind: &str) -> (State, String) {
    let err = match kind {
        "unauthorized" => codex::FetchError::Unauthorized,
        "unsupported" => codex::FetchError::Unsupported,
        "timeout" => codex::FetchError::Timeout,
        _ => codex::FetchError::Failed("the last attempt failed".into()),
    };
    let state = match err {
        codex::FetchError::Unauthorized => State::Unauthorized,
        codex::FetchError::Unsupported => State::Unsupported,
        _ => State::Error,
    };
    (state, err.describe())
}

fn codex_failure_view(cached: Option<&model::Sample>, kind: &str, now: i64) -> ProviderView {
    let (state, message) = codex_error_state(kind);
    match cached {
        Some(sample) => ProviderView::from_sample(sample, now).with_state(state, Some(message)),
        None => ProviderView::empty("codex", state, Some(message)),
    }
}

fn codex_view(dir: &Path, now: i64, refresh: bool) -> ProviderView {
    let Some(binary) = codex::find_codex() else {
        return ProviderView::empty("codex", State::NotInstalled, None);
    };
    // A corrupt cache is simply ignored; a fresh read replaces it.
    let cached = store::load_sample(dir, "codex").ok().flatten();
    let last = store::load_attempt(dir, "codex");

    if let Some(last) = &last {
        let since = now - last.at;
        let backoff = match last.outcome.as_str() {
            "ok" => CODEX_CACHE_SECS,
            "unauthorized" => CODEX_RETRY_AFTER_UNAUTHORIZED_SECS,
            _ => CODEX_RETRY_AFTER_ERROR_SECS,
        };
        let within_cooldown = (0..CODEX_CACHE_SECS).contains(&since);
        let within_backoff = (0..backoff).contains(&since);
        if within_cooldown || (within_backoff && !refresh) {
            return if last.outcome == "ok" {
                match &cached {
                    Some(sample) => ProviderView::from_sample(sample, now),
                    None => codex_failure_view(None, "failed", now),
                }
            } else {
                let mut view = codex_failure_view(cached.as_ref(), &last.outcome, now);
                if let Some(msg) = &mut view.message {
                    msg.push_str(&format!(
                        " Next automatic try in {}; `quotabar status --refresh` tries sooner.",
                        model::format_duration(backoff - since)
                    ));
                }
                view
            };
        }
    }

    let result = codex::fetch(&binary, self::now);
    let outcome = match &result {
        Ok(_) => "ok",
        Err(e) => e.kind(),
    };
    let _ = store::save_attempt(
        dir,
        "codex",
        &store::Attempt {
            at: now,
            outcome: outcome.into(),
        },
    );
    match result {
        Ok(sample) => {
            if let Err(e) = store::store_sample(dir, &sample) {
                eprintln!("quotabar: cannot store Codex sample: {e}");
            }
            ProviderView::from_sample(&sample, self::now())
        }
        Err(e) => codex_failure_view(cached.as_ref(), e.kind(), now),
    }
}

fn build_report(filter: Option<Provider>, refresh: bool) -> Result<StatusReport, String> {
    let dir = store::state_dir().map_err(|e| e.to_string())?;
    let now = now();
    let mut providers = Vec::new();
    if filter.is_none_or(|p| p == Provider::Claude) {
        providers.push(claude_view(&dir, now));
    }
    if filter.is_none_or(|p| p == Provider::Codex) {
        providers.push(codex_view(&dir, now, refresh));
    }
    Ok(StatusReport {
        version: model::RECORD_VERSION,
        generated_at: now,
        providers,
    })
}

fn cmd_status(json: bool, line: bool, provider: Option<Provider>, refresh: bool) -> ExitCode {
    let report = match build_report(provider, refresh) {
        Ok(r) => r,
        Err(e) => {
            eprintln!("quotabar: {e}");
            return ExitCode::from(1);
        }
    };
    if json {
        println!(
            "{}",
            serde_json::to_string_pretty(&report).expect("report serializes")
        );
    } else if line {
        println!("{}", status::render_line(&report));
    } else {
        print!("{}", status::render_human(&report));
    }
    ExitCode::from(report.exit_code() as u8)
}

/// Called by Claude Code after each response. Must be fast, must never fail loudly, and
/// prints a one-line status so the user's Claude Code status bar shows something useful.
fn cmd_hook_claude(quiet: bool) -> ExitCode {
    let mut input = Vec::new();
    let read = std::io::stdin()
        .lock()
        .take(claude::MAX_INPUT_BYTES as u64 + 1)
        .read_to_end(&mut input);
    if let Err(e) = read {
        eprintln!("quotabar hook: cannot read stdin: {e}");
        return ExitCode::SUCCESS;
    }

    let now = now();
    match claude::parse_statusline(&input, now) {
        Ok(Some(sample)) => match store::state_dir().and_then(|d| store::store_sample(&d, &sample))
        {
            Ok(_) => {}
            Err(e) => eprintln!("quotabar hook: cannot store sample: {e}"),
        },
        Ok(None) => {}
        Err(e) => eprintln!("quotabar hook: {e}"),
    }

    if !quiet && let Ok(report) = build_report(Some(Provider::Claude), false) {
        let line = status::render_line(&report);
        println!(
            "{}",
            if line.is_empty() {
                "QuotaBar: waiting for usage data".into()
            } else {
                line
            }
        );
    }
    ExitCode::SUCCESS
}

fn cmd_purge(yes: bool) -> ExitCode {
    let dir = match store::state_dir() {
        Ok(d) => d,
        Err(e) => {
            eprintln!("quotabar: {e}");
            return ExitCode::from(1);
        }
    };
    if !yes {
        println!(
            "This deletes {} and everything in it. Re-run with --yes to confirm.",
            dir.display()
        );
        return ExitCode::SUCCESS;
    }
    match std::fs::remove_dir_all(&dir) {
        Ok(()) => println!("Deleted {}.", dir.display()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => println!("Nothing to delete."),
        Err(e) => {
            eprintln!("quotabar: {e}");
            return ExitCode::from(1);
        }
    }
    println!(
        "Claude Code's statusLine setting is unchanged; remove it with `quotabar setup claude --undo`."
    );
    ExitCode::SUCCESS
}

fn main() -> ExitCode {
    match Cli::parse().command {
        Command::Status {
            json,
            line,
            provider,
            refresh,
        } => cmd_status(json, line, provider, refresh),
        Command::Hook {
            provider: HookProvider::Claude,
            quiet,
        } => cmd_hook_claude(quiet),
        Command::Setup {
            provider: HookProvider::Claude,
            apply,
            undo,
        } => match setup::run(apply, undo) {
            Ok(()) => ExitCode::SUCCESS,
            Err(e) => {
                eprintln!("quotabar: {e}");
                ExitCode::from(1)
            }
        },
        Command::Purge { yes } => cmd_purge(yes),
    }
}
