//! Opt-in wiring of the Claude Code statusLine hook (IN-02).
//!
//! Preview by default. `--apply` backs up settings.json, changes only the `statusLine` key,
//! writes atomically and refuses if the file changed while we were working or if a
//! statusLine that QuotaBar does not own is already configured.

use serde_json::{Map, Value};
use std::fs;
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::time::SystemTime;

/// A statusLine is QuotaBar's if its command runs one of these binaries with `hook claude`.
const BINARY_NAMES: [&str; 2] = ["quotabar", "quotabar.exe"];
const HOOK_ARGS: &str = " hook claude";

pub fn claude_settings_path() -> io::Result<PathBuf> {
    if let Some(dir) = std::env::var_os("CLAUDE_CONFIG_DIR") {
        return Ok(PathBuf::from(dir).join("settings.json"));
    }
    Ok(crate::home_dir()?.join(".claude").join("settings.json"))
}

#[cfg_attr(windows, allow(dead_code))]
fn shell_quote(s: &str) -> String {
    if s.chars()
        .all(|c| c.is_ascii_alphanumeric() || "/._-+".contains(c))
    {
        s.to_string()
    } else {
        format!("'{}'", s.replace('\'', r"'\''"))
    }
}

/// The command written into settings.json. The binary path is absolute so the hook does
/// not depend on Claude Code's PATH.
pub fn hook_command() -> io::Result<String> {
    let exe = std::env::current_exe()?;
    let exe = exe
        .to_str()
        .ok_or_else(|| io::Error::other("binary path is not UTF-8"))?;
    Ok(format!("{} hook claude", command_path(exe)))
}

#[cfg(not(windows))]
fn command_path(exe: &str) -> String {
    shell_quote(exe)
}

/// On Windows the command may run under Git Bash or cmd. Forward slashes work in both
/// (a backslash is an escape in Bash), and double quotes, needed only for spaces and the
/// like, mean the same in both. `"` cannot occur in a Windows path.
#[cfg(windows)]
fn command_path(exe: &str) -> String {
    windows_command_path(exe)
}

#[cfg_attr(not(windows), allow(dead_code))]
fn windows_command_path(exe: &str) -> String {
    let exe = exe.strip_prefix(r"\\?\").unwrap_or(exe).replace('\\', "/");
    if exe
        .chars()
        .all(|c| c.is_ascii_alphanumeric() || "/._-+:".contains(c))
    {
        exe
    } else {
        format!("\"{exe}\"")
    }
}

fn is_owned(status_line: &Value) -> bool {
    status_line
        .get("command")
        .and_then(Value::as_str)
        .is_some_and(is_owned_command)
}

/// True if `command` runs the QuotaBar binary with `hook claude`. The binary may be bare
/// or a path, quoted or not, and on Windows ends in `.exe` (matched case-insensitively).
fn is_owned_command(command: &str) -> bool {
    command.match_indices(HOOK_ARGS).any(|(i, _)| {
        let after = &command[i + HOOK_ARGS.len()..];
        let ends_here = after.is_empty() || after.starts_with(char::is_whitespace);
        ends_here && is_quotabar_binary(&command[..i])
    })
}

/// Whether the text before `hook claude` ends with the QuotaBar binary.
fn is_quotabar_binary(before: &str) -> bool {
    let path = before.trim_end_matches(['"', '\'']);
    let name = path
        .rsplit(|c: char| c == '/' || c == '\\' || c.is_whitespace() || "\"'|;&(".contains(c))
        .next()
        .unwrap_or(path);
    BINARY_NAMES.iter().any(|b| name.eq_ignore_ascii_case(b))
}

struct Loaded {
    root: Map<String, Value>,
    mtime: Option<SystemTime>,
    raw: Option<Vec<u8>>,
}

fn load(path: &Path) -> io::Result<Loaded> {
    match fs::read(path) {
        Ok(raw) => {
            let mtime = fs::metadata(path)?.modified().ok();
            let root = if raw.iter().all(u8::is_ascii_whitespace) {
                Map::new()
            } else {
                match serde_json::from_slice::<Value>(&raw) {
                    Ok(Value::Object(m)) => m,
                    Ok(_) => return Err(io::Error::other("settings.json is not a JSON object")),
                    Err(e) => {
                        return Err(io::Error::other(format!(
                            "settings.json is not valid JSON: {e}"
                        )));
                    }
                }
            };
            Ok(Loaded {
                root,
                mtime,
                raw: Some(raw),
            })
        }
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(Loaded {
            root: Map::new(),
            mtime: None,
            raw: None,
        }),
        Err(e) => Err(e),
    }
}

fn write_private(path: &Path, bytes: &[u8]) -> io::Result<()> {
    let mut f = crate::store::private_file_options()
        .write(true)
        .create_new(true)
        .open(path)?;
    f.write_all(bytes)?;
    f.sync_all()
}

/// Back up, then atomically replace settings.json, unless it changed since `loaded` was read.
fn save(
    path: &Path,
    loaded: &Loaded,
    new_root: &Map<String, Value>,
) -> io::Result<Option<PathBuf>> {
    let current_mtime = fs::metadata(path).ok().and_then(|m| m.modified().ok());
    if current_mtime != loaded.mtime {
        return Err(io::Error::other(
            "settings.json changed while QuotaBar was editing it; nothing was written, try again",
        ));
    }
    let dir = path
        .parent()
        .ok_or_else(|| io::Error::other("settings path has no parent"))?;
    fs::create_dir_all(dir)?;

    let backup = match &loaded.raw {
        Some(raw) => {
            let stamp = chrono::Utc::now().format("%Y%m%dT%H%M%SZ");
            let mut n = 0;
            loop {
                let suffix = if n == 0 {
                    String::new()
                } else {
                    format!("-{n}")
                };
                let b = dir.join(format!("settings.json.quotabar-backup-{stamp}{suffix}"));
                match write_private(&b, raw) {
                    Ok(()) => break Some(b),
                    Err(e) if e.kind() == io::ErrorKind::AlreadyExists && n < 100 => n += 1,
                    Err(e) => return Err(e),
                }
            }
        }
        None => None,
    };

    let mut bytes =
        serde_json::to_vec_pretty(&Value::Object(new_root.clone())).map_err(io::Error::other)?;
    bytes.push(b'\n');
    let tmp = dir.join(format!(
        ".settings.json.quotabar.{}.tmp",
        std::process::id()
    ));
    let result =
        write_private(&tmp, &bytes).and_then(|()| crate::store::rename_replacing(&tmp, path));
    if result.is_err() {
        let _ = fs::remove_file(&tmp);
    }
    result.map(|()| backup)
}

pub fn run(apply: bool, undo: bool) -> io::Result<()> {
    let path = claude_settings_path()?;
    let loaded = load(&path)?;
    let existing = loaded.root.get("statusLine");

    if undo {
        match existing {
            Some(sl) if is_owned(sl) => {
                let mut root = loaded.root.clone();
                root.shift_remove("statusLine");
                let backup = save(&path, &loaded, &root)?;
                println!("Removed QuotaBar's statusLine from {}.", path.display());
                if let Some(b) = backup {
                    println!("Backup of the previous file: {}", b.display());
                }
            }
            Some(_) => println!("The configured statusLine is not QuotaBar's; left unchanged."),
            None => println!("No statusLine configured; nothing to undo."),
        }
        return Ok(());
    }

    let command = hook_command()?;
    let proposed = serde_json::json!({ "type": "command", "command": command });

    println!("Claude Code settings: {}", path.display());
    match existing {
        Some(sl) if is_owned(sl) && sl == &proposed => {
            println!("QuotaBar's statusLine is already configured. Nothing to do.");
            return Ok(());
        }
        Some(sl) if !is_owned(sl) => {
            println!("\nA statusLine you configured already exists:");
            println!("{}", serde_json::to_string_pretty(sl).unwrap_or_default());
            println!(
                "\nQuotaBar will not replace it. To keep your status line and feed QuotaBar too,\n\
                 add this near the top of your statusLine script, which reads stdin once:\n\n  \
                 input=$(cat)\n  printf '%s' \"$input\" | {command} --quiet\n\n\
                 then use \"$input\" wherever your script read stdin."
            );
            return Ok(());
        }
        _ => {}
    }

    println!("\nProposed change (only the \"statusLine\" key is touched):\n");
    println!(
        "  \"statusLine\": {}",
        serde_json::to_string_pretty(&proposed)
            .unwrap_or_default()
            .replace('\n', "\n  ")
    );
    println!(
        "\nWhat it does: Claude Code pipes its status JSON to QuotaBar after each response.\n\
         QuotaBar keeps only the 5-hour and 7-day percentages, reset times and the Claude Code\n\
         version. Paths, session ids and prompts are discarded."
    );

    if !apply {
        println!("\nThis was a preview. Run `quotabar setup claude --apply` to write it.");
        return Ok(());
    }

    let mut root = loaded.root.clone();
    root.insert("statusLine".into(), proposed);
    let backup = save(&path, &loaded, &root)?;
    println!("\nWrote {}.", path.display());
    if let Some(b) = backup {
        println!("Backup: {}", b.display());
    }
    println!(
        "Undo any time with `quotabar setup claude --undo`. New Claude Code sessions pick it up."
    );
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn windows_paths_work_in_bash_and_cmd() {
        assert_eq!(
            windows_command_path(r"C:\Users\ana\.cargo\bin\quotabar.exe"),
            "C:/Users/ana/.cargo/bin/quotabar.exe"
        );
        assert_eq!(
            windows_command_path(r"\\?\C:\Users\Ana Lee\bin\quotabar.exe"),
            "\"C:/Users/Ana Lee/bin/quotabar.exe\""
        );
    }

    #[test]
    fn ownership_detection() {
        assert!(is_owned(
            &serde_json::json!({"command": "/usr/bin/quotabar hook claude"})
        ));
        assert!(is_owned(
            &serde_json::json!({"command": "/x/quotabar hook claude --quiet"})
        ));
        assert!(!is_owned(
            &serde_json::json!({"command": "~/.claude/statusline.sh"})
        ));
        assert!(!is_owned(&serde_json::json!({"type": "command"})));
    }

    fn owned(command: &str) -> bool {
        is_owned(&serde_json::json!({"type": "command", "command": command}))
    }

    #[test]
    fn ownership_detection_unix_forms() {
        assert!(owned("/home/ana/.local/bin/quotabar hook claude"));
        assert!(owned("quotabar hook claude"));
        assert!(owned("'/home/a b/quotabar' hook claude"));
        assert!(owned(&format!(
            "{} hook claude",
            shell_quote("/home/it's/quotabar")
        )));
        assert!(owned("cat | /usr/bin/quotabar hook claude --quiet"));
    }

    #[test]
    fn ownership_detection_windows_forms() {
        assert!(owned("C:/Users/ana/.local/bin/quotabar.exe hook claude"));
        assert!(owned("C:/Users/ana/.local/bin/QuotaBar.EXE hook claude"));
        assert!(owned(r"C:\Users\ana\.cargo\bin\quotabar.exe hook claude"));
        assert!(owned("\"C:/Users/Ana Lee/bin/quotabar.exe\" hook claude"));
        assert!(owned("quotabar.exe hook claude --quiet"));
        // Exactly what setup writes on Windows.
        for exe in [
            r"C:\Users\ana\.local\bin\quotabar.exe",
            r"\\?\C:\Users\Ana Lee\bin\quotabar.exe",
        ] {
            assert!(owned(&format!("{} hook claude", windows_command_path(exe))));
        }
    }

    #[test]
    fn ownership_rejects_other_commands() {
        assert!(!owned("~/.claude/statusline.sh"));
        assert!(!owned("C:/tools/statusline.exe"));
        assert!(!owned("/usr/bin/notquotabar hook claude"));
        assert!(!owned("C:/bin/quotabar.exe.bak hook claude"));
        assert!(!owned("C:/bin/quotabar-old.exe hook claude"));
        assert!(!owned("/usr/bin/quotabar hook claudex"));
        assert!(!owned("/usr/bin/quotabar hook codex"));
        assert!(!owned("/usr/bin/quotabar status"));
        assert!(!owned(""));
    }

    #[test]
    fn quoting() {
        assert_eq!(shell_quote("/usr/bin/quotabar"), "/usr/bin/quotabar");
        assert_eq!(shell_quote("/home/a b/quotabar"), "'/home/a b/quotabar'");
        assert_eq!(shell_quote("/it's"), r"'/it'\''s'");
    }

    #[test]
    fn save_preserves_other_keys_and_refuses_concurrent_edit() {
        let dir = std::env::temp_dir().join(format!("quotabar-setup-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("settings.json");
        fs::write(&path, r#"{"theme":"auto","permissions":{"allow":["x"]}}"#).unwrap();

        let loaded = load(&path).unwrap();
        let mut root = loaded.root.clone();
        root.insert(
            "statusLine".into(),
            serde_json::json!({"type":"command","command":"q hook claude"}),
        );
        let backup = save(&path, &loaded, &root).unwrap().unwrap();
        assert!(backup.exists());

        let written: Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
        assert_eq!(written["theme"], "auto");
        assert_eq!(written["permissions"]["allow"][0], "x");
        let keys: Vec<_> = written.as_object().unwrap().keys().cloned().collect();
        assert_eq!(keys, ["theme", "permissions", "statusLine"]);

        // Simulate another editor touching the file after we loaded it.
        let stale = load(&path).unwrap();
        std::thread::sleep(std::time::Duration::from_millis(20));
        fs::write(&path, r#"{"theme":"dark"}"#).unwrap();
        assert!(save(&path, &stale, &root).is_err());
        assert_eq!(fs::read_to_string(&path).unwrap(), r#"{"theme":"dark"}"#);

        fs::remove_dir_all(&dir).unwrap();
    }
}
