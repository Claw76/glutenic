//! Build platform launch plans and hand Deadlock's `+connect` arguments to Steam.
//!
//! Windows launches `steam.exe -applaunch 1422450 +connect ...`; native Linux uses the same
//! arguments through the `steam` launcher script, and Flatpak uses
//! `flatpak run com.valvesoftware.Steam -applaunch 1422450 ...`. If the launcher binary is not
//! found, we fall back to the `steam://run/1422450//<percent-encoded args>` URL protocol.

use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};

use thiserror::Error;

use crate::fsutil::write_atomic;
#[cfg(target_os = "linux")]
use crate::steam::SteamFlavor;
use crate::steam::{DEADLOCK_APP_ID, SteamInstall};

const FLATPAK_APP_ID: &str = "com.valvesoftware.Steam";
/// File written under `<game_dir>/citadel/cfg/` for in-game `exec` reconnects.
pub const RECONNECT_CFG_NAME: &str = "glutenic_reconnect.cfg";
pub(crate) const RECONNECT_CFG_TEMP_NAME: &str = "glutenic_reconnect.cfg.glutenic.tmp";

/// Where the game connects to.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Target {
    address: String,
    password: Option<String>,
}

impl Target {
    pub fn new(address: impl Into<String>, password: Option<String>) -> Self {
        Self {
            address: address.into(),
            password: password.filter(|value| !value.is_empty()),
        }
    }
}

/// A program and argument vector to hand to the OS.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LaunchPlan {
    pub program: PathBuf,
    pub args: Vec<String>,
}

impl LaunchPlan {
    fn new(program: impl Into<PathBuf>, args: impl IntoIterator<Item = String>) -> Self {
        Self {
            program: program.into(),
            args: args.into_iter().collect(),
        }
    }
}

/// Errors from handing the launch to Steam.
#[derive(Debug, Error)]
pub enum LaunchError {
    #[error("could not start {program}: {source}")]
    Spawn {
        program: PathBuf,
        #[source]
        source: io::Error,
    },
    #[error("could not start the Steam launcher waiter: {0}")]
    Waiter(#[source] io::Error),
    #[error("the server {0} contains characters that Deadlock cannot read from a file")]
    InvalidReconnectArg(&'static str),
    #[error("could not write reconnect config at {path}: {source}")]
    ReconnectWrite {
        path: PathBuf,
        #[source]
        source: io::Error,
    },
}

/// Arguments passed after `-applaunch 1422450` (or after `steam://run/1422450//`).
#[must_use]
pub fn launch_options(target: &Target) -> Vec<String> {
    let mut args = vec!["+connect".to_owned(), target.address.clone()];
    if let Some(password) = &target.password {
        args.push("+password".to_owned());
        args.push(password.clone());
    }
    args
}

/// Complete argv after the Steam executable: `-applaunch 1422450 +connect ...`.
#[must_use]
pub fn game_args(target: &Target) -> Vec<String> {
    let mut args = vec!["-applaunch".to_owned(), DEADLOCK_APP_ID.to_owned()];
    args.extend(launch_options(target));
    args
}

/// `steam://run/1422450//<percent-encoded launch options>`.
#[must_use]
pub fn steam_run_url(target: &Target) -> String {
    let options = launch_options(target)
        .iter()
        .map(|arg| percent_encode(arg))
        .collect::<Vec<_>>()
        .join("%20");
    format!("steam://run/{DEADLOCK_APP_ID}//{options}")
}

fn percent_encode(value: &str) -> String {
    const HEX: &[u8; 16] = b"0123456789ABCDEF";
    let mut out = String::with_capacity(value.len());
    for &byte in value.as_bytes() {
        if byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'.' | b'_' | b'~') {
            out.push(char::from(byte));
        } else {
            out.push('%');
            out.push(char::from(HEX[usize::from(byte >> 4)]));
            out.push(char::from(HEX[usize::from(byte & 0x0F)]));
        }
    }
    out
}

/// Plan for a Windows Steam installation.
#[must_use]
pub fn plan_windows(steam_root: &Path, target: &Target) -> LaunchPlan {
    LaunchPlan::new(steam_root.join("steam.exe"), game_args(target))
}

/// Plan for a native or Snap Linux Steam installation (`steam -applaunch ...`).
#[must_use]
pub fn plan_native(target: &Target) -> LaunchPlan {
    LaunchPlan::new("steam", game_args(target))
}

/// Plan for a Flatpak Steam installation.
#[must_use]
pub fn plan_flatpak(target: &Target) -> LaunchPlan {
    let mut args = vec!["run".to_owned(), FLATPAK_APP_ID.to_owned()];
    args.extend(game_args(target));
    LaunchPlan::new("flatpak", args)
}

/// Fallback URL plan for Windows (`cmd /C start "" <steam url>`).
#[must_use]
pub fn plan_windows_url_fallback(target: &Target) -> LaunchPlan {
    LaunchPlan::new(
        "cmd",
        [
            "/C".to_owned(),
            "start".to_owned(),
            String::new(),
            steam_run_url(target),
        ],
    )
}

/// Fallback URL plan for Linux (`xdg-open <steam url>`).
#[must_use]
pub fn plan_linux_url_fallback(target: &Target) -> LaunchPlan {
    LaunchPlan::new("xdg-open", [steam_run_url(target)])
}

/// Pick the launch plan for the detected Steam installation.
#[must_use]
pub fn plan_for_install(install: &SteamInstall, target: &Target) -> LaunchPlan {
    #[cfg(windows)]
    {
        let _ = install.flavor;
        plan_windows(&install.root, target)
    }
    #[cfg(target_os = "linux")]
    {
        match install.flavor {
            SteamFlavor::Flatpak => plan_flatpak(target),
            SteamFlavor::Native | SteamFlavor::Snap => plan_native(target),
        }
    }
    #[cfg(not(any(windows, target_os = "linux")))]
    {
        let _ = install;
        plan_native(target)
    }
}

fn fallback_plan(target: &Target) -> LaunchPlan {
    #[cfg(windows)]
    {
        plan_windows_url_fallback(target)
    }
    #[cfg(not(windows))]
    {
        plan_linux_url_fallback(target)
    }
}

/// Launch Deadlock via Steam with the target's connect target and optional password.
pub fn launch(install: &SteamInstall, target: &Target) -> Result<(), LaunchError> {
    let primary = plan_for_install(install, target);
    match try_spawn(&primary) {
        Ok(child) => detach(child),
        Err((_program, error)) if error.kind() == io::ErrorKind::NotFound => {
            let fallback = fallback_plan(target);
            let child = try_spawn(&fallback)
                .map_err(|(program, source)| LaunchError::Spawn { program, source })?;
            detach(child)
        }
        Err((program, source)) => Err(LaunchError::Spawn { program, source }),
    }
}

fn try_spawn(plan: &LaunchPlan) -> Result<Child, (PathBuf, io::Error)> {
    let mut command = Command::new(&plan.program);
    command
        .args(&plan.args)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        command.creation_flags(CREATE_NO_WINDOW);
    }
    command
        .spawn()
        .map_err(|source| (plan.program.clone(), source))
}

/// Reap the fire-and-forget launcher process so the GUI leaves no zombies.
fn detach(mut child: Child) -> Result<(), LaunchError> {
    rune::task::spawn("glutenic steam launcher", move || {
        let _status = child.wait();
    })
    .map_err(LaunchError::Waiter)
}

/// `<game_dir>/citadel/cfg/glutenic_reconnect.cfg`.
#[must_use]
pub fn reconnect_cfg_path(game_dir: &Path) -> PathBuf {
    game_dir
        .join("citadel")
        .join("cfg")
        .join(RECONNECT_CFG_NAME)
}

fn is_safe_cfg_arg(value: &str) -> bool {
    !value.is_empty()
        && !value
            .bytes()
            .any(|b| b < 0x20 || b == 0x7F || matches!(b, b'"' | b';' | b'\r' | b'\n'))
}

/// Render the `exec glutenic_reconnect.cfg` contents for an already-running Deadlock client.
pub fn render_reconnect_cfg(target: &Target) -> Result<String, LaunchError> {
    if !is_safe_cfg_arg(&target.address) {
        return Err(LaunchError::InvalidReconnectArg("address"));
    }
    let mut cfg = String::from("// Generated by Glutenic Launcher for in-game reconnect.\n");
    if let Some(password) = &target.password {
        if !is_safe_cfg_arg(password) {
            return Err(LaunchError::InvalidReconnectArg("password"));
        }
        cfg.push_str("password \"");
        cfg.push_str(password);
        cfg.push_str("\"\n");
    }
    cfg.push_str("connect ");
    cfg.push_str(&target.address);
    cfg.push('\n');
    Ok(cfg)
}

/// Atomically write `<game_dir>/citadel/cfg/glutenic_reconnect.cfg` (owner-only on Unix).
pub fn write_reconnect_cfg(game_dir: &Path, target: &Target) -> Result<PathBuf, LaunchError> {
    let cfg = render_reconnect_cfg(target)?;
    let path = reconnect_cfg_path(game_dir);
    let parent = path.parent().unwrap_or(game_dir);
    let temp = path.with_file_name(RECONNECT_CFG_TEMP_NAME);
    fs::create_dir_all(parent)
        .and_then(|()| write_atomic(&path, &temp, cfg.as_bytes(), true))
        .map_err(|source| LaunchError::ReconnectWrite {
            path: path.clone(),
            source,
        })?;
    Ok(path)
}

fn matches_deadlock_process_name(raw: &str) -> bool {
    let trimmed = raw.trim().trim_matches('"').trim_end_matches('\0');
    let base = trimmed.rsplit(['/', '\\']).next().unwrap_or(trimmed);
    base.eq_ignore_ascii_case("deadlock.exe")
        || base.eq_ignore_ascii_case("project8")
        || base.eq_ignore_ascii_case("project8.exe")
}

#[cfg(any(windows, test))]
fn tasklist_csv_contains_deadlock(output: &str) -> bool {
    output.lines().any(|line| {
        let trimmed = line.trim();
        let Some(first) = trimmed
            .strip_prefix('"')
            .and_then(|rest| rest.split('"').next())
        else {
            return false;
        };
        matches_deadlock_process_name(first)
    })
}

/// True when a Deadlock (`deadlock.exe` / `project8`) process is currently running.
#[must_use]
pub fn is_deadlock_running() -> bool {
    #[cfg(target_os = "linux")]
    {
        let self_pid = std::process::id();
        let Ok(entries) = fs::read_dir("/proc") else {
            return false;
        };
        for entry in entries.flatten() {
            let Ok(name) = entry.file_name().into_string() else {
                continue;
            };
            let Ok(pid) = name.parse::<u32>() else {
                continue;
            };
            if pid == self_pid {
                continue;
            }
            let proc_dir = entry.path();
            if let Ok(comm) = fs::read_to_string(proc_dir.join("comm"))
                && matches_deadlock_process_name(&comm)
            {
                return true;
            }
            if let Ok(cmdline) = fs::read(proc_dir.join("cmdline"))
                && let Some(argv0) = cmdline.split(|&b| b == 0).next()
                && !argv0.is_empty()
                && matches_deadlock_process_name(&String::from_utf8_lossy(argv0))
            {
                return true;
            }
        }
        false
    }
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        const CREATE_NO_WINDOW: u32 = 0x0800_0000;
        for image in ["deadlock.exe", "project8.exe"] {
            let filter = format!("IMAGENAME eq {image}");
            let output = Command::new("tasklist")
                .args(["/FO", "CSV", "/NH", "/FI", &filter])
                .stdin(Stdio::null())
                .stderr(Stdio::null())
                .creation_flags(CREATE_NO_WINDOW)
                .output();
            if let Ok(out) = output
                && out.status.success()
                && tasklist_csv_contains_deadlock(&String::from_utf8_lossy(&out.stdout))
            {
                return true;
            }
        }
        false
    }
    #[cfg(not(any(target_os = "linux", windows)))]
    {
        false
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn server(password: Option<&str>) -> Target {
        Target::new("[A:1:123456789:12345]", password.map(str::to_owned))
    }

    #[test]
    fn launch_options_add_the_password_only_when_set() {
        let args = ["+connect", "[A:1:123456789:12345]", "+password", "pw"];
        assert_eq!(launch_options(&server(Some("pw"))), args);
        assert_eq!(launch_options(&server(None)), args[..2]);
        assert_eq!(launch_options(&server(Some(""))), args[..2]);
    }

    #[test]
    fn steam_run_url_percent_encodes_arguments() {
        let url = steam_run_url(&server(Some("pw")));
        assert_eq!(
            url,
            "steam://run/1422450//%2Bconnect%20%5BA%3A1%3A123456789%3A12345%5D%20%2Bpassword%20pw"
        );
        assert!(!url.contains(' '));
        assert!(!url.contains('['));
        let url = steam_run_url(&server(Some("päss")));
        assert!(url.ends_with("%2Bpassword%20p%C3%A4ss"));
    }

    #[test]
    fn plans_for_each_launcher_shape() {
        let target = server(Some("pw"));
        let args = game_args(&target);
        assert_eq!(args[..2], ["-applaunch", "1422450"]);
        assert_eq!(args[2..], launch_options(&target));

        let flatpak = plan_flatpak(&target);
        assert_eq!(flatpak.program, PathBuf::from("flatpak"));
        assert_eq!(flatpak.args[..2], ["run", "com.valvesoftware.Steam"]);
        assert_eq!(flatpak.args[2..], args);
        let native = plan_native(&target);
        assert_eq!(
            (native.program, native.args),
            ("steam".into(), args.clone())
        );
        let root = Path::new(r"C:\Program Files (x86)\Steam");
        let windows = plan_windows(root, &target);
        assert_eq!(
            (windows.program, windows.args),
            (root.join("steam.exe"), args)
        );

        let url = steam_run_url(&target);
        let windows = plan_windows_url_fallback(&target);
        assert_eq!(windows.program, PathBuf::from("cmd"));
        assert_eq!(windows.args, ["/C", "start", "", url.as_str()]);
        let linux = plan_linux_url_fallback(&target);
        assert_eq!((linux.program, linux.args), ("xdg-open".into(), vec![url]));
    }

    #[cfg(target_os = "linux")]
    #[test]
    fn plan_for_install_selects_flatpak_or_native() {
        let target = server(None);
        for (flavor, expected) in [
            (SteamFlavor::Native, plan_native(&target)),
            (SteamFlavor::Snap, plan_native(&target)),
            (SteamFlavor::Flatpak, plan_flatpak(&target)),
        ] {
            let install = SteamInstall {
                root: PathBuf::from("/steam"),
                flavor,
            };
            assert_eq!(plan_for_install(&install, &target), expected);
        }
    }

    #[test]
    fn reconnect_cfg_renders_writes_and_rejects_unsafe_chars() {
        let target = server(Some("0123456789abcdef01234567"));
        let rendered = render_reconnect_cfg(&target).unwrap();
        assert!(rendered.contains("password \"0123456789abcdef01234567\"\n"));
        assert!(rendered.contains("connect [A:1:123456789:12345]\n"));

        let no_pw = render_reconnect_cfg(&server(None)).unwrap();
        assert!(!no_pw.contains("password"));
        assert!(no_pw.contains("connect [A:1:123456789:12345]\n"));

        for bad in ["pw;quit", "pw\"bad", "pw\nquit"] {
            assert!(matches!(
                render_reconnect_cfg(&server(Some(bad))),
                Err(LaunchError::InvalidReconnectArg("password"))
            ));
        }

        let temp = tempfile::tempdir().unwrap();
        let game = temp.path().join("game");
        fs::create_dir_all(game.join("citadel")).unwrap();
        let path = write_reconnect_cfg(&game, &target).unwrap();
        assert_eq!(path, reconnect_cfg_path(&game));
        assert_eq!(fs::read_to_string(&path).unwrap(), rendered);
        assert!(!path.with_file_name(RECONNECT_CFG_TEMP_NAME).exists());
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = fs::metadata(&path).unwrap().permissions().mode() & 0o777;
            assert_eq!(mode, 0o600, "reconnect cfg must be owner-only");
        }
    }

    #[test]
    fn process_name_and_tasklist_matching() {
        assert!(matches_deadlock_process_name("deadlock.exe"));
        assert!(matches_deadlock_process_name(
            r"Z:\games\Deadlock\game\bin\win64\deadlock.exe"
        ));
        assert!(matches_deadlock_process_name(
            "/home/user/Deadlock/game/bin/linuxsteamrt64/project8"
        ));
        assert!(matches_deadlock_process_name("Project8.EXE\n"));
        assert!(!matches_deadlock_process_name("glutenic-launcher.exe"));
        assert!(!matches_deadlock_process_name(
            "/home/user/deadlock-glutenic-play/vim"
        ));

        let csv = "\"deadlock.exe\",\"1234\",\"Console\",\"1\",\"2,048,000 K\"\r\n";
        assert!(tasklist_csv_contains_deadlock(csv));
        let empty = "INFO: No tasks are running which match the specified criteria.\r\n";
        assert!(!tasklist_csv_contains_deadlock(empty));
    }
}
