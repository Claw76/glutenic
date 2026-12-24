//! Rune UI for Glutenic Launcher: invite code, Deadlock folder, and two actions.

use std::f32::consts::FRAC_PI_4;
use std::path::{Path, PathBuf};
use std::sync::Arc;

use rune::prefs::Prefs;
use rune::{
    Align, App, AppHandle, AppSpec, ClipboardContent, CloseResponse, Color, Cursor, Curve, Cx,
    Easing, El, FileDialogOptions, QuitReason, QuitResponse, TextEdit, TextStyle, Tx, col, el, row,
    text, text_input,
};

use crate::flow;
use crate::http::CancelToken;
use crate::invite::ServerId;
use crate::server::{self, Pack, Progress, Server, ServerError};
use crate::steam;
use crate::theme::{Palette, palette};
use crate::update::{self, Update, UpdateError};

const RECONNECT_READY: &str = "Reconnect ready — in Deadlock click Play → Reconnect Glutenic";

const WINDOW_SIZE: (f32, f32) = (500.0, 318.0);
const WINDOW_MIN: (f32, f32) = (460.0, 304.0);
const APP_ID: &str = "dev.glutenic.launcher";
const PREF_GAME_DIR: &str = "deadlock_game_dir";
/// IDs of the servers that the player trusts, separated by spaces.
const PREF_TRUSTED: &str = "trusted_servers";
const TRUST_QUESTION: &str = "You have not joined this server before. Its interface files are \
    code that runs inside Deadlock. Continue only if you trust the host.";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum LineTone {
    Hint,
    Ok,
    Warn,
    Error,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct InviteAnalysis {
    id: Option<ServerId>,
    line: String,
    tone: LineTone,
    can_join: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum FolderState {
    Detecting,
    Found,
    Unavailable,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum StatusTone {
    Info,
    Success,
    Error,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct StatusMessage {
    tone: StatusTone,
    text: String,
}

/// Defers window closes and app quits until the active background task has finished.
#[derive(Debug, Default)]
struct QuitGate {
    close_when_idle: bool,
}

impl QuitGate {
    const fn request_close(&mut self, busy: bool) -> CloseResponse {
        if busy {
            self.close_when_idle = true;
            CloseResponse::Defer
        } else {
            self.close_when_idle = false;
            CloseResponse::Close
        }
    }

    const fn request_quit(&mut self, busy: bool, reason: QuitReason) -> QuitResponse {
        if reason.is_session_end() {
            return QuitResponse::Quit;
        }
        if busy {
            self.close_when_idle = true;
            QuitResponse::Defer
        } else {
            self.close_when_idle = false;
            QuitResponse::Quit
        }
    }

    const fn task_finished(&mut self) -> bool {
        let close = self.close_when_idle;
        self.close_when_idle = false;
        close
    }
}

#[derive(Default)]
enum Transfer {
    #[default]
    Idle,
    Active(Progress),
    /// Nothing is downloaded until the player trusts this server.
    Ask(Server),
    Ready(Arc<Pack>),
    Failed(String),
}

/// What the download thread came back with.
enum Fetched {
    Pack(Pack),
    Untrusted(Server),
}

struct State {
    invite: TextEdit,
    password: TextEdit,
    trusted: Vec<String>,
    transfer: Transfer,
    cancel: Option<CancelToken>,
    game_dir: Option<PathBuf>,
    folder: FolderState,
    folder_error: Option<String>,
    status: Option<StatusMessage>,
    update: Option<Update>,
    busy: bool,
    quit: QuitGate,
    seq: u64,
    handle: AppHandle<Self>,
}

struct ResolvedStartup {
    path: PathBuf,
    note: Option<String>,
}

fn fetch(
    id: ServerId,
    trusted: bool,
    game: &Path,
    cancel: &CancelToken,
    report: &dyn Fn(Progress),
) -> Result<Fetched, ServerError> {
    let manifest = server::manifest(&id, cancel)?;
    let server = Server { id, manifest };
    if !trusted {
        return Ok(Fetched::Untrusted(server));
    }
    server::prepare(server, game, cancel, &mut |step| report(step)).map(Fetched::Pack)
}

impl State {
    fn new(handle: AppHandle<Self>) -> Self {
        Self {
            invite: TextEdit::new(""),
            password: TextEdit::new("").secure(),
            trusted: Vec::new(),
            transfer: Transfer::Idle,
            cancel: None,
            game_dir: None,
            folder: FolderState::Detecting,
            folder_error: None,
            status: None,
            update: None,
            busy: false,
            quit: QuitGate::default(),
            seq: 0,
            handle,
        }
    }

    fn set_status(&mut self, tone: StatusTone, text: impl Into<String>) {
        self.status = Some(StatusMessage {
            tone,
            text: text.into(),
        });
    }

    const fn next_seq(&mut self) -> u64 {
        self.seq = self.seq.wrapping_add(1);
        self.seq
    }

    fn note_close_pending(&mut self) {
        self.set_status(StatusTone::Info, "Finishing up, then closing…");
    }

    fn invalidate_pack(&mut self) {
        if let Some(cancel) = &self.cancel {
            cancel.cancel();
        }
        self.transfer = Transfer::Idle;
    }

    /// The invite or folder changed, so the password belongs to another server.
    fn invite_changed(&mut self) {
        self.password.replace_text("");
        self.refresh_pack();
    }

    fn refresh_pack(&mut self) {
        self.invalidate_pack();
        if self.busy {
            return;
        }
        let (Ok(id), Some(game)) = (ServerId::parse(&self.invite.text), self.game_dir.clone())
        else {
            return;
        };
        // Two downloads could write the same cache files. A cancelled worker
        // starts the latest request when it is done.
        if self.cancel.is_some() {
            return;
        }
        let trusted = self.trusted.iter().any(|other| other == id.as_str());
        let cancel = CancelToken::new();
        self.cancel = Some(cancel.clone());
        self.transfer = Transfer::Active(Progress::Connecting);
        let handle = self.handle.clone();
        let spawned = rune::task::spawn("glutenic modpack", move || {
            let report = |step| {
                let ticket = cancel.clone();
                handle.update(move |s, tx| {
                    let current = s.cancel.as_ref().is_some_and(|other| other.ptr_eq(&ticket));
                    if current && !ticket.is_cancelled() {
                        s.transfer = Transfer::Active(step);
                        tx.instant();
                    }
                });
            };
            let result = fetch(id, trusted, &game, &cancel, &report).map(|fetched| {
                let check = match &fetched {
                    Fetched::Pack(pack) => {
                        let running =
                            !cancel.is_cancelled() && crate::launch::is_deadlock_running();
                        flow::check_auto_reconnect(pack, running)
                    }
                    Fetched::Untrusted(_) => Ok(false),
                };
                (fetched, check)
            });
            handle.update(move |s, tx| {
                s.cancel = None;
                if cancel.is_cancelled() {
                    s.refresh_pack();
                } else {
                    s.transfer = match result {
                        Ok((Fetched::Pack(pack), check)) => {
                            match flow::finish_auto_reconnect(&pack, check, &cancel) {
                                Ok(true) => s.set_status(StatusTone::Success, RECONNECT_READY),
                                Ok(false) => {}
                                Err(error) => s.set_status(StatusTone::Error, error.to_string()),
                            }
                            Transfer::Ready(Arc::new(pack))
                        }
                        Ok((Fetched::Untrusted(server), _)) => Transfer::Ask(server),
                        Err(error) => Transfer::Failed(error.to_string()),
                    };
                }
                tx.instant();
            });
        });
        if spawned.is_err() {
            self.cancel = None;
            self.transfer = Transfer::Failed("Could not start the download.".into());
        }
    }

    /// Remember the player's decision, then download the server's files.
    fn trust(&mut self, id: &ServerId) {
        self.trusted.push(id.as_str().to_owned());
        let trusted = self.trusted.join(" ");
        let save = move || Prefs::open(APP_ID).set(PREF_TRUSTED, &trusted);
        self.run_task("trust", true, save, |s, result| {
            if let Err(error) = result {
                let text = format!("Could not remember this server: {error}");
                s.set_status(StatusTone::Error, text);
            }
        });
    }

    fn close_requested(&mut self) -> CloseResponse {
        self.invalidate_pack();
        let response = self.quit.request_close(self.busy);
        if response == CloseResponse::Defer {
            self.note_close_pending();
        }
        response
    }

    fn quit_requested(&mut self, reason: QuitReason) -> QuitResponse {
        self.invalidate_pack();
        let response = self.quit.request_quit(self.busy, reason);
        if response == QuitResponse::Defer {
            self.note_close_pending();
        }
        response
    }

    /// Mark the active task done; returns true when the window should now close.
    const fn finish_task(&mut self) -> bool {
        self.busy = false;
        self.quit.task_finished()
    }

    /// Run `work` off the UI thread, then `done` on it. `refresh` restarts the modpack
    /// transfer afterwards. Only one task runs at a time.
    fn run_task<T: Send + 'static>(
        &mut self,
        name: &'static str,
        refresh: bool,
        work: impl FnOnce() -> T + Send + 'static,
        done: impl FnOnce(&mut Self, T) + Send + 'static,
    ) -> bool {
        self.busy = true;
        let seq = self.next_seq();
        let handle = self.handle.clone();
        let spawned = rune::task::spawn(name, move || {
            let result = work();
            handle.update(move |s, tx| {
                if s.seq != seq {
                    return;
                }
                done(s, result);
                if s.finish_task() {
                    s.handle.quit();
                } else if refresh {
                    s.refresh_pack();
                }
                tx.instant();
            });
        });
        if let Err(error) = &spawned {
            let close = self.finish_task();
            self.set_status(
                StatusTone::Error,
                format!("Could not start {name}: {error}"),
            );
            if close {
                self.handle.quit();
            }
        }
        spawned.is_ok()
    }

    fn begin_startup(&mut self) {
        if self.folder != FolderState::Detecting || self.busy {
            return;
        }
        let trusted = Prefs::open(APP_ID).get::<String>(PREF_TRUSTED);
        let trusted = trusted.unwrap_or_default();
        self.trusted = trusted.split_whitespace().map(str::to_owned).collect();
        let started = self.run_task(
            "startup check",
            true,
            resolve_startup,
            |s, result| match result {
                Ok(resolved) => {
                    s.game_dir = Some(resolved.path);
                    s.folder = FolderState::Found;
                    s.folder_error = None;
                    if let Some(note) = resolved.note {
                        s.set_status(StatusTone::Error, note);
                    }
                }
                Err(error) => {
                    s.folder = FolderState::Unavailable;
                    s.folder_error = Some(error.clone());
                    s.set_status(StatusTone::Error, error);
                }
            },
        );
        if !started {
            self.folder = FolderState::Unavailable;
            self.folder_error = self.status.as_ref().map(|status| status.text.clone());
        }
    }

    /// Look for a newer launcher in the background. Without a connection nothing changes.
    fn check_for_update(&self) {
        let handle = self.handle.clone();
        let _ = rune::task::spawn("update check", move || {
            update::remove_old();
            let result = update::check(&CancelToken::new());
            handle.update(move |s, tx| {
                match result {
                    Ok(update) => s.update = update,
                    Err(error @ (UpdateError::Signature | UpdateError::List)) => {
                        s.set_status(StatusTone::Error, error.to_string());
                    }
                    Err(_) => {}
                }
                tx.instant();
            });
        });
    }

    fn start_update(&mut self) {
        if self.busy {
            return;
        }
        let Some(update) = self.update.clone() else {
            return;
        };
        self.invalidate_pack();
        let text = format!("Updating to version {}…", update.version);
        self.set_status(StatusTone::Info, text);
        let install = move || update::install(&update);
        self.run_task("update", true, install, |s, result| match result {
            Ok(()) => s.handle.quit(),
            Err(error) => s.set_status(StatusTone::Error, error.to_string()),
        });
    }

    fn start_folder_check(&mut self, path: PathBuf) {
        if self.busy {
            return;
        }
        self.invalidate_pack();
        self.set_status(StatusTone::Info, "Checking Deadlock folder…");
        let check = move || {
            let game_dir = steam::normalize_game_dir(&path).map_err(|error| error.to_string())?;
            let save_error = Prefs::open(APP_ID)
                .set(PREF_GAME_DIR, &game_dir.to_string_lossy().into_owned())
                .err()
                .map(|error| format!("Folder set, but could not save it: {error}"));
            Ok::<_, String>((game_dir, save_error))
        };
        self.run_task("folder check", true, check, |s, outcome| match outcome {
            Ok((game_dir, save_error)) => {
                s.game_dir = Some(game_dir);
                s.folder = FolderState::Found;
                s.folder_error = None;
                s.status = save_error.map(|text| StatusMessage {
                    tone: StatusTone::Error,
                    text,
                });
            }
            Err(error) => s.set_status(StatusTone::Error, error),
        });
    }

    fn open_folder_dialog(&self, tx: &mut Tx) {
        if self.busy {
            return;
        }
        let options = FileDialogOptions {
            title: "Choose Deadlock game folder".to_owned(),
            directory: self.game_dir.clone(),
            confirm_label: Some("Choose".to_owned()),
            ..FileDialogOptions::default()
        };
        tx.open_folder(options, |s: &mut Self, result, _tx: &mut Tx| match result {
            Ok(Some(path)) => s.start_folder_check(path),
            Ok(None) => {}
            Err(error) => s.set_status(
                StatusTone::Error,
                format!("Could not open folder picker: {error}"),
            ),
        });
    }

    fn paste_clipboard(&self, tx: &mut Tx) {
        if self.busy {
            return;
        }
        tx.read_clipboard(|s: &mut Self, content: &ClipboardContent, tx: &mut Tx| {
            let value = content.text().trim();
            if value.is_empty() {
                s.set_status(StatusTone::Error, "Clipboard has no text to paste.");
            } else {
                s.invite.replace_text(value);
                s.status = None;
                s.invite_changed();
            }
            tx.focus("invite-code", false);
        });
    }

    fn start_join(&mut self) {
        if self.busy {
            return;
        }
        let id = match ServerId::parse(&self.invite.text) {
            Ok(id) => id,
            Err(error) => return self.set_status(StatusTone::Error, error.to_string()),
        };
        if self.game_dir.is_none() {
            let message = if self.folder == FolderState::Detecting {
                "Still detecting the Deadlock folder."
            } else {
                "Choose your Deadlock folder first."
            };
            self.set_status(StatusTone::Error, message);
            return;
        }
        match &self.transfer {
            Transfer::Active(_) => {}
            Transfer::Ask(server) if server.id == id => self.trust(&id),
            Transfer::Ready(pack) if pack.server.id == id => {
                let password = self.password.text.trim().to_owned();
                if pack.server.manifest.password_required && password.is_empty() {
                    self.set_status(StatusTone::Error, "Enter the server's password first.");
                    return;
                }
                let pack = Arc::clone(pack);
                self.launch(pack, password);
            }
            Transfer::Idle | Transfer::Ask(_) | Transfer::Ready(_) | Transfer::Failed(_) => {
                self.refresh_pack();
            }
        }
    }

    fn launch(&mut self, pack: Arc<Pack>, password: String) {
        self.set_status(StatusTone::Info, "Preparing Deadlock…");
        let join = move || flow::join(&pack, &password);
        self.run_task("launch", false, join, |s, result| match result {
            Ok(mode) => {
                let text = match mode {
                    flow::LaunchMode::LaunchedSteam => "Launching Deadlock…",
                    flow::LaunchMode::ReconnectReady => RECONNECT_READY,
                };
                s.set_status(StatusTone::Success, text);
            }
            Err(error @ flow::JoinError::ServerChanged) => {
                s.status = None;
                s.transfer = Transfer::Failed(error.to_string());
            }
            Err(error) => s.set_status(StatusTone::Error, error.to_string()),
        });
    }

    fn start_restore(&mut self) {
        if self.busy {
            return;
        }
        let Some(game_dir) = self.game_dir.clone() else {
            self.set_status(StatusTone::Error, "Choose your Deadlock folder first.");
            return;
        };
        self.set_status(StatusTone::Info, "Restoring vanilla Deadlock files…");
        let restore = move || flow::restore_game(&game_dir);
        self.run_task("restore", false, restore, |s, result| match result {
            Ok(outcome) if outcome.is_noop() => {
                s.set_status(StatusTone::Info, "Already vanilla — nothing to change.");
            }
            Ok(_) => s.set_status(StatusTone::Success, "Vanilla restored. Modpack removed."),
            Err(error) => s.set_status(StatusTone::Error, format!("Could not restore: {error}")),
        });
    }
}

fn resolve_startup() -> Result<ResolvedStartup, String> {
    let mut prefs = Prefs::open(APP_ID);
    let mut note = None;
    if let Some(saved) = prefs.get::<String>(PREF_GAME_DIR) {
        let saved_path = PathBuf::from(saved);
        if let Ok(path) = steam::normalize_game_dir(&saved_path) {
            return Ok(ResolvedStartup { path, note });
        }
        if let Err(error) = prefs.remove(PREF_GAME_DIR) {
            note = Some(format!(
                "Stored Deadlock folder could not be cleared: {error}"
            ));
        }
    }
    let path = steam::detect_game_dir().map_err(|error| error.to_string())?;
    Ok(ResolvedStartup { path, note })
}

fn analyze_invite(text: &str) -> InviteAnalysis {
    if text.trim().is_empty() {
        return InviteAnalysis {
            id: None,
            line: "Paste an invite code to join a server.".to_owned(),
            tone: LineTone::Hint,
            can_join: false,
        };
    }
    match ServerId::parse(text) {
        Ok(id) => InviteAnalysis {
            id: Some(id),
            line: "Waiting for Deadlock folder…".to_owned(),
            tone: LineTone::Ok,
            can_join: true,
        },
        Err(error) => InviteAnalysis {
            id: None,
            line: error.to_string(),
            tone: LineTone::Error,
            can_join: false,
        },
    }
}

// ── Scene helpers for headless previews ──

const SAMPLE_INVITE: &str = "GLTN-ABCD-EFGH-2345-M";

fn show_scene(s: &mut State, invite: &str) {
    let example = || PathBuf::from("/home/player/.steam/steam/steamapps/common/Deadlock/game");
    s.invite.replace_text(invite);
    s.game_dir = Some(steam::detect_game_dir().unwrap_or_else(|_| example()));
    s.folder = FolderState::Found;
    s.folder_error = None;
    s.status = None;
    s.busy = false;
}

fn show_ready(s: &mut State, name: &str, password_required: bool) {
    show_scene(s, SAMPLE_INVITE);
    if let (Some(server), Some(game)) = (Server::sample(name, password_required), &s.game_dir) {
        s.transfer = Transfer::Ready(Arc::new(Pack {
            server,
            game: game.clone(),
            bytes: Vec::new(),
            maps: Vec::new(),
        }));
    }
}

fn scene_preview(s: &mut State) {
    show_ready(s, "Glutenic Street Brawl", false);
}

fn scene_invalid(s: &mut State) {
    show_scene(s, "GLTN-ABCD-EFGH-2345-N");
}

fn scene_empty(s: &mut State) {
    show_scene(s, "");
}

fn scene_download(s: &mut State) {
    show_scene(s, SAMPLE_INVITE);
    s.transfer = Transfer::Active(Progress::Downloading {
        received: 983_040,
        total: 1_601_793,
    });
}

fn scene_trust(s: &mut State) {
    show_scene(s, SAMPLE_INVITE);
    s.transfer =
        Server::sample("Glutenic Street Brawl", false).map_or(Transfer::Idle, Transfer::Ask);
}

fn scene_password(s: &mut State) {
    show_ready(s, "Friday Night Brawl", true);
    s.password.replace_text("synthetic");
}

fn scene_update(s: &mut State) {
    scene_empty(s);
    s.update = Some(Update::sample());
}

fn scene_worst(s: &mut State) {
    show_ready(s, &"W".repeat(48), false);
    s.game_dir = Some(PathBuf::from(
        "/home/player/.var/app/com.valvesoftware.Steam/data/Steam/steamapps/common/Deadlock/game",
    ));
}

type SceneFn = fn(&mut State);

const SCENES: &[(&str, SceneFn)] = &[
    ("download", scene_download),
    ("preview", scene_preview),
    ("invalid", scene_invalid),
    ("empty", scene_empty),
    ("trust", scene_trust),
    ("password", scene_password),
    ("update", scene_update),
    ("worst", scene_worst),
];

// ── View ──

const fn body_font(size: f32, weight: f32) -> TextStyle {
    TextStyle::new(size, weight)
}

const fn label_font(size: f32, weight: f32, tracking: f32) -> TextStyle {
    TextStyle::new(size, weight).tracking(tracking)
}

fn view(s: &State, cx: &mut Cx<State>) -> El {
    let p = palette();
    col()
        .key("root")
        .w_full()
        .h_full()
        .items_center()
        .fill(p.bg_top)
        .gradient(p.bg_top, p.bg_bottom)
        .radial_gradient(
            [0.14, 0.0],
            360.0,
            [(0.0, p.glow), (1.0, Color::TRANSPARENT)],
        )
        .child(content_view(s, cx).max_w(500.0).h_full())
}

fn content_view(s: &State, cx: &Cx<State>) -> El {
    let p = palette();
    let mut analysis = analyze_invite(&s.invite.text);
    let width = cx.window_size().0.min(500.0) - 52.0;
    let divider = transfer_feedback(s, &mut analysis, &p, width);
    let gap = el().grow(1.0).min_h(4.0);
    let (above, below) = if matches!(s.transfer, Transfer::Active(_) | Transfer::Ready(_)) {
        (divider.mt(10.0), gap)
    } else {
        (gap.min_h(14.0), divider)
    };
    col()
        .key("content")
        .w_full()
        .h_full()
        .px(26.0)
        .py(22.0)
        .child(header(s, &p))
        .child(
            col()
                .w_full()
                .mt(21.0)
                .gap(7.0)
                .child(invite_row(s, &analysis, &p))
                .child(validation_line(&analysis, &p)),
        )
        .child(above)
        .child(below)
        .child(details_block(s, &p).mt(14.0))
        .child(status_line(s, &p).mt(13.0))
        .child(actions_row(s, &analysis, &p).mt(9.0))
}

fn transfer_feedback(s: &State, analysis: &mut InviteAnalysis, p: &Palette, width: f32) -> El {
    let plain = el().w_full().h(1.0).fill(p.hairline);
    let (percent, color) = match &s.transfer {
        Transfer::Idle => {
            if analysis.id.is_some() {
                analysis.can_join = false;
                analysis.tone = LineTone::Hint;
                if s.cancel.is_some() {
                    analysis.line = "Switching servers…".into();
                }
            }
            return plain;
        }
        Transfer::Failed(reason) => {
            analysis.tone = LineTone::Error;
            analysis.line.clone_from(reason);
            return plain;
        }
        Transfer::Ask(server) => {
            analysis.tone = LineTone::Warn;
            analysis.line = format!("{} · new server", server.manifest.name);
            return plain;
        }
        Transfer::Ready(pack) => {
            analysis.line = format!("{} · ready", pack.server.manifest.name);
            (100, p.success)
        }
        Transfer::Active(step) => {
            analysis.can_join = false;
            analysis.tone = LineTone::Hint;
            let (line, percent) = active_progress_line(*step);
            analysis.line = line;
            (percent, p.accent)
        }
    };
    el().key("pack-progress")
        .role("progressbar")
        .label(analysis.line.clone())
        .w_full()
        .h(4.0)
        .radius(2.0)
        .fill(p.border_strong)
        .child(
            el().w(width * f32::from(percent) / 100.0)
                .h(4.0)
                .radius(2.0)
                .fill(color),
        )
}

fn active_progress_line(step: Progress) -> (String, u16) {
    match step {
        Progress::Connecting => ("Connecting to the server…".into(), 0),
        Progress::Checking => ("Checking the server's files…".into(), 0),
        Progress::Downloading { total: 0, .. } => ("Downloading the Deadworks files…".into(), 0),
        Progress::Building => ("Building the modpack from your game files…".into(), 100),
        Progress::Downloading { received, total } => {
            let percent = u16::try_from(received * 100 / total).unwrap_or_default();
            (
                format!(
                    "Downloading modpack · {} / {} KiB · {percent}%",
                    received / 1024,
                    total.div_ceil(1024)
                ),
                percent,
            )
        }
        Progress::CheckingMaps => ("Checking cached map pack…".into(), 100),
        Progress::DownloadingMap { received, total } => {
            let percent =
                u16::try_from(received.saturating_mul(100) / total.max(1)).unwrap_or_default();
            let recv_mib = received / (1024 * 1024);
            let total_mib = total.div_ceil(1024 * 1024);
            (
                format!(
                    "Downloading map from GameBanana · {recv_mib} / {total_mib} MiB · {percent}%"
                ),
                percent,
            )
        }
        Progress::ExtractingMap { written, total } => {
            let percent =
                u16::try_from(written.saturating_mul(100) / total.max(1)).unwrap_or_default();
            let done_mib = written / (1024 * 1024);
            let total_mib = total.div_ceil(1024 * 1024);
            (
                format!("Extracting map pack · {done_mib} / {total_mib} MiB · {percent}%"),
                percent,
            )
        }
    }
}

fn header(s: &State, p: &Palette) -> El {
    let corner = s.update.as_ref().map_or_else(
        || {
            text("CUSTOM MATCHES")
                .font(label_font(10.0, 600.0, 1.15))
                .color(p.muted_dim)
        },
        |update| {
            ghost_button("update", "Update", p, s.busy, 22.0)
                .help(format!("Install version {} and restart", update.version))
                .on_press(|s: &mut State, _tx: &mut Tx| s.start_update())
        },
    );
    row()
        .key("header")
        .w_full()
        .h(22.0)
        .justify_between()
        .items_center()
        .child(
            row()
                .items_center()
                .gap(9.0)
                .child(
                    el().size(7.0, 7.0)
                        .radius(1.5)
                        .fill(p.accent)
                        .rotate(FRAC_PI_4),
                )
                .child(
                    text("Glutenic")
                        .font(label_font(16.0, 650.0, 0.15))
                        .color(p.text),
                )
                .child(
                    text(concat!("v", env!("CARGO_PKG_VERSION")))
                        .key("launcher-version")
                        .font(body_font(11.5, 500.0))
                        .color(p.muted_dim),
                ),
        )
        .child(corner)
}

fn invite_row(s: &State, analysis: &InviteAnalysis, p: &Palette) -> El {
    let border = match analysis.tone {
        LineTone::Error => p.danger,
        LineTone::Warn => p.warn,
        LineTone::Hint | LineTone::Ok => p.border,
    };
    let field = text_input(&s.invite, body_font(13.0, 450.0))
        .key("invite-code")
        .disabled(s.busy && s.folder != FolderState::Detecting)
        .label("Invite code")
        .placeholder("Paste invite code or glutenic://join/ link", p.muted)
        .color(p.text)
        .autofocus()
        .single_line()
        .align_y(Align::Center)
        .w_full()
        .h(40.0)
        .px(12.0)
        .radius(9.0)
        .fill(p.field)
        .border(1.0, border)
        .focus_border(p.accent)
        .caret(p.accent, p.accent)
        .on_edit(|s: &mut State| &mut s.invite)
        .on_input_change(|s: &mut State, _| {
            if !s.busy {
                s.status = None;
            }
            s.invite_changed();
        })
        .on_submit(|s: &mut State, _| {
            // Enter must not answer the question about trust by accident.
            if !matches!(s.transfer, Transfer::Ask(_)) {
                s.start_join();
            }
        });
    let field_box = el()
        .key("invite-field")
        .grow(1.0)
        .shrink()
        .min_w(0.0)
        .h(40.0)
        .child(field);
    row()
        .w_full()
        .gap(4.0)
        .items_center()
        .child(field_box)
        .child(
            ghost_button("paste-code", "Paste", p, s.busy, 40.0)
                .on_press(|s: &mut State, tx: &mut Tx| s.paste_clipboard(tx)),
        )
}

fn validation_line(analysis: &InviteAnalysis, p: &Palette) -> El {
    let (color, dot) = match analysis.tone {
        LineTone::Hint => (p.muted, p.muted_dim),
        LineTone::Ok => (p.success, p.success),
        LineTone::Warn => (p.warn, p.warn),
        LineTone::Error => (p.danger, p.danger),
    };
    row()
        .w_full()
        .h(18.0)
        .items_center()
        .gap(7.0)
        .child(el().size(5.0, 5.0).radius(2.5).fill(dot))
        .child(
            text(analysis.line.clone())
                .key("invite-feedback")
                .font(body_font(12.0, 450.0))
                .color(color)
                .truncate()
                .help(analysis.line.clone())
                .grow(1.0)
                .shrink()
                .min_w(0.0),
        )
}

/// The question or field that needs the player's attention, otherwise the game folder.
fn details_block(s: &State, p: &Palette) -> El {
    match &s.transfer {
        Transfer::Ask(_) => text(TRUST_QUESTION)
            .wrap()
            .key("trust-question")
            .font(body_font(12.5, 450.0))
            .color(p.text)
            .w_full(),
        Transfer::Ready(pack) if pack.server.manifest.password_required => password_field(s, p),
        Transfer::Idle | Transfer::Active(_) | Transfer::Ready(_) | Transfer::Failed(_) => {
            folder_block(s, p)
        }
    }
}

fn password_field(s: &State, p: &Palette) -> El {
    text_input(&s.password, body_font(13.0, 450.0))
        .key("server-password")
        .disabled(s.busy)
        .label("Server password")
        .placeholder("Server password", p.muted)
        .color(p.text)
        .single_line()
        .align_y(Align::Center)
        .w_full()
        .h(38.0)
        .px(12.0)
        .radius(9.0)
        .fill(p.field)
        .border(1.0, p.border)
        .focus_border(p.accent)
        .caret(p.accent, p.accent)
        .on_edit(|s: &mut State| &mut s.password)
        .on_submit(|s: &mut State, _| s.start_join())
}

fn folder_block(s: &State, p: &Palette) -> El {
    let (path_text, path_color, help_text) = folder_display(s, p);
    let mut path_el = text(path_text)
        .key("folder-path")
        .font(body_font(12.5, 450.0))
        .color(path_color)
        .truncate_middle()
        .w_full();
    if !help_text.is_empty() {
        path_el = path_el.help(help_text);
    }
    let info = col()
        .key("folder-info")
        .grow(1.0)
        .shrink()
        .min_w(0.0)
        .gap(3.0)
        .child(
            text("DEADLOCK FOLDER")
                .font(label_font(10.0, 600.0, 0.9))
                .color(p.muted_dim),
        )
        .child(path_el);
    row().w_full().gap(12.0).items_center().child(info).child(
        ghost_button("change-folder", "Change", p, s.busy, 30.0)
            .on_press(|s: &mut State, tx: &mut Tx| s.open_folder_dialog(tx)),
    )
}

fn folder_display(s: &State, p: &Palette) -> (String, Color, String) {
    match s.folder {
        FolderState::Detecting => (
            "Detecting Deadlock folder…".to_owned(),
            p.muted,
            String::new(),
        ),
        FolderState::Found => s.game_dir.as_ref().map_or_else(
            || {
                (
                    "Not found — click Change".to_owned(),
                    p.danger,
                    s.folder_error.clone().unwrap_or_default(),
                )
            },
            |path| {
                let value = path.display().to_string();
                (value.clone(), p.text, value)
            },
        ),
        FolderState::Unavailable => (
            "Not found — click Change".to_owned(),
            p.danger,
            s.folder_error.clone().unwrap_or_default(),
        ),
    }
}

fn status_line(s: &State, p: &Palette) -> El {
    let (value, color) = s.status.as_ref().map_or_else(
        || (String::new(), p.muted),
        |status| {
            let color = match status.tone {
                StatusTone::Info => p.muted,
                StatusTone::Success => p.success,
                StatusTone::Error => p.danger,
            };
            (status.text.clone(), color)
        },
    );
    let full = value.clone();
    let label = text(value)
        .key("status-text")
        .font(body_font(12.0, 500.0))
        .color(color)
        .truncate()
        .w_full();
    let label = if full.is_empty() {
        label
    } else {
        label.help(full)
    };
    row()
        .key("status-row")
        .w_full()
        .h(17.0)
        .items_center()
        .child(label)
}

fn actions_row(s: &State, analysis: &InviteAnalysis, p: &Palette) -> El {
    let join_disabled = s.busy || !analysis.can_join;
    let label = match &s.transfer {
        Transfer::Failed(_) => "Retry download",
        Transfer::Ask(_) => "Trust & Continue",
        Transfer::Idle | Transfer::Active(_) | Transfer::Ready(_) => "Launch & Join",
    };
    row()
        .key("actions")
        .w_full()
        .gap(8.0)
        .child(
            primary_button("launch-join", label, p, join_disabled, 42.0)
                .grow(1.0)
                .on_press(|s: &mut State, _tx: &mut Tx| s.start_join()),
        )
        .child(
            secondary_button(
                "restore-vanilla",
                "Restore Vanilla",
                p,
                s.busy || s.cancel.is_some(),
                42.0,
            )
            .w(142.0)
            .on_press(|s: &mut State, _tx: &mut Tx| s.start_restore()),
        )
}

/// Shared shape and input behaviour of every button; callers add colours.
fn button(key: &'static str, label: &'static str, p: &Palette, disabled: bool, height: f32) -> El {
    el().key(key)
        .role("button")
        .label(label)
        .focusable(true)
        .press_on_return()
        .disabled(disabled)
        .cursor(Cursor::Pointer)
        .h(height)
        .center()
        .radius(9.0)
        .press_scale(0.985)
        .press_motion(
            Curve::tween(0.08, Easing::EASE_OUT),
            Curve::tween(0.16, Easing::EASE_OUT),
        )
        .focus_ring(2.0, 2.0, p.focus)
}

fn primary_button(
    key: &'static str,
    label: &'static str,
    p: &Palette,
    disabled: bool,
    height: f32,
) -> El {
    let (fill, ink) = if disabled {
        (p.hover, p.muted_dim)
    } else {
        (p.accent, p.accent_ink)
    };
    button(key, label, p, disabled, height)
        .px(18.0)
        .fill(fill)
        .hover_fill(p.accent_hover)
        .press_fill(p.accent_press)
        .child(text(label).font(body_font(13.0, 650.0)).color(ink))
}

fn secondary_button(
    key: &'static str,
    label: &'static str,
    p: &Palette,
    disabled: bool,
    height: f32,
) -> El {
    button(key, label, p, disabled, height)
        .px(16.0)
        .fill(Color::TRANSPARENT)
        .border(1.0, p.border)
        .hover_fill(p.hover)
        .hover_border(p.border_strong)
        .press_fill(p.press)
        .opacity(if disabled { 0.5 } else { 1.0 })
        .child(text(label).font(body_font(12.5, 550.0)).color(p.text))
}

fn ghost_button(
    key: &'static str,
    label: &'static str,
    p: &Palette,
    disabled: bool,
    height: f32,
) -> El {
    button(key, label, p, disabled, height)
        .px(10.0)
        .radius(8.0)
        .press_scale(0.97)
        .fill(Color::TRANSPARENT)
        .hover_fill(p.hover)
        .press_fill(p.press)
        .opacity(if disabled { 0.45 } else { 1.0 })
        .child(text(label).font(body_font(12.0, 600.0)).color(p.accent))
}

/// Build and run the native window.
pub fn run() {
    let spec = AppSpec::<State> {
        min_size: Some(WINDOW_MIN),
        scenes: SCENES,
        ..AppSpec::without_init("Glutenic", WINDOW_SIZE, view)
    };
    let app = App::new(spec);
    let handle = app.handle();
    let init_handle = handle.clone();
    let ready_handle = handle;
    app.init(move || State::new(init_handle))
        .on_ready(move |_| {
            let handle = ready_handle.clone();
            handle.update(|s, _| {
                s.begin_startup();
                s.check_for_update();
            });
        })
        .on_close_request(|s: &mut State, _tx: &mut Tx| s.close_requested())
        .on_quit_request_with_reason(|s: &mut State, reason: QuitReason, _tx: &mut Tx| {
            s.quit_requested(reason)
        })
        .run();
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn quit_gate_defers_close_until_task_finishes() {
        let mut gate = QuitGate::default();
        assert_eq!(gate.request_close(true), CloseResponse::Defer);
        assert_eq!(
            gate.request_close(true),
            CloseResponse::Defer,
            "repeated close requests stay deferred"
        );
        assert!(gate.task_finished(), "pending close fires once task ends");
        assert!(!gate.task_finished(), "pending close is consumed once");
        assert_eq!(gate.request_close(false), CloseResponse::Close);
    }

    #[test]
    fn quit_gate_allows_idle_close_and_clears_stale_pending_close() {
        let mut gate = QuitGate::default();
        assert_eq!(gate.request_close(true), CloseResponse::Defer);
        assert_eq!(gate.request_close(false), CloseResponse::Close);
        assert!(!gate.task_finished());
    }

    #[test]
    fn quit_gate_defers_user_quit_until_task_finishes() {
        let mut gate = QuitGate::default();
        assert_eq!(
            gate.request_quit(true, QuitReason::User),
            QuitResponse::Defer
        );
        assert!(gate.task_finished());
        assert_eq!(
            gate.request_quit(false, QuitReason::User),
            QuitResponse::Quit
        );
    }

    #[test]
    fn quit_gate_never_blocks_os_session_end() {
        let mut gate = QuitGate::default();
        assert_eq!(
            gate.request_quit(true, QuitReason::SessionEnd),
            QuitResponse::Quit
        );
        assert!(!gate.task_finished());
    }

    #[test]
    fn invite_analysis_explains_what_to_do() {
        let analysis = analyze_invite("   ");
        assert!(!analysis.can_join && analysis.id.is_none());
        assert_eq!(analysis.tone, LineTone::Hint);
        let analysis = analyze_invite(" gltn-abcd-efgh-2345-m ");
        assert!(analysis.can_join && analysis.id.is_some());
        let analysis = analyze_invite("GLTN-ABCD-EFGH-2345-N");
        assert!(!analysis.can_join && analysis.id.is_none());
        assert_eq!(analysis.tone, LineTone::Error);
        assert_eq!(analysis.line, "The invite code has a typo.");
    }
}
