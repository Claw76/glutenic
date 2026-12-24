//! Join and restore flows for the UI.

use std::path::Path;

use thiserror::Error;

use crate::gameinfo::{self, GameInfoError, RestoreOutcome};
use crate::http::CancelToken;
use crate::launch::{self, LaunchError, Target};
use crate::maps::{self, MapError};
use crate::modpack::{self, ModpackError};
use crate::server::{self, Pack, ServerError};
use crate::steam::{SteamError, SteamInstall};

/// How the join handoff completed.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LaunchMode {
    /// Launched Deadlock via Steam (`-applaunch 1422450 +connect ...`).
    LaunchedSteam,
    /// Deadlock was already running with the right pack; wrote `glutenic_reconnect.cfg`.
    ReconnectReady,
}

/// Errors from preparing or starting a join.
#[derive(Debug, Error)]
pub enum JoinError {
    #[error(transparent)]
    Server(#[from] ServerError),
    #[error("The server changed its content. Download it again.")]
    ServerChanged,
    #[error("Modpack needs a fresh launch — close Deadlock, then click Launch & Join.")]
    RestartRequired,
    #[error(transparent)]
    Modpack(#[from] ModpackError),
    #[error(transparent)]
    Map(#[from] MapError),
    #[error(transparent)]
    GameInfo(#[from] GameInfoError),
    #[error(transparent)]
    Steam(#[from] SteamError),
    #[error(transparent)]
    Launch(#[from] LaunchError),
}

/// Install the pack and its maps, and patch `gameinfo.gi`.
fn install(pack: &Pack, target: &Target) -> Result<(), JoinError> {
    modpack::install(&pack.game, &pack.bytes)?;
    maps::install_verified_maps(&pack.game, &pack.maps)?;
    gameinfo::patch_gameinfo(&pack.game)?;
    // Leaving a match returns to Play without another launcher handoff.
    launch::write_reconnect_cfg(&pack.game, target)?;
    Ok(())
}

/// A running game keeps the files it started with, so they must already be right.
fn check_installed(pack: &Pack) -> Result<(), JoinError> {
    let ready = modpack::is_installed(&pack.game, &pack.bytes)?
        && maps::are_verified_maps_installed(&pack.game, &pack.maps)?
        && gameinfo::is_patched(&pack.game)?;
    ready.then_some(()).ok_or(JoinError::RestartRequired)
}

/// Check the installed files on the download thread. Only the current UI request
/// may publish the new address after this potentially slow map verification.
pub(crate) fn check_auto_reconnect(pack: &Pack, running: bool) -> Result<bool, JoinError> {
    if running {
        check_installed(pack)?;
    }
    Ok(running)
}

pub(crate) fn finish_auto_reconnect(
    pack: &Pack,
    check: Result<bool, JoinError>,
    cancel: &CancelToken,
) -> Result<bool, JoinError> {
    // Without the password, the tile in the game could not connect.
    if cancel.is_cancelled() || !check? || pack.server.manifest.password_required {
        return Ok(false);
    }
    launch::write_reconnect_cfg(&pack.game, &pack.server.manifest.target(None))?;
    Ok(true)
}

/// Join with a finished pack. The server's address changes with every start, so ask again.
/// Also returns the name from that newest manifest.
pub(crate) fn join(pack: &Pack, password: &str) -> Result<(LaunchMode, String), JoinError> {
    let manifest = server::manifest(&pack.server.id, &CancelToken::new())?;
    if manifest.recipe != pack.server.manifest.recipe {
        return Err(JoinError::ServerChanged);
    }
    let password = manifest.password_required.then(|| password.to_owned());
    let target = manifest.target(password);
    let mode = join_target(pack, &target, launch::is_deadlock_running())?;
    Ok((mode, manifest.name))
}

fn join_target(pack: &Pack, target: &Target, running: bool) -> Result<LaunchMode, JoinError> {
    if running {
        check_installed(pack)?;
        launch::write_reconnect_cfg(&pack.game, target)?;
        return Ok(LaunchMode::ReconnectReady);
    }
    let steam = SteamInstall::find()?;
    install(pack, target)?;
    launch::launch(&steam, target)?;
    Ok(LaunchMode::LaunchedSteam)
}

/// Restore vanilla `gameinfo.gi` and remove the installed modpack.
pub fn restore_game(game_dir: &Path) -> Result<RestoreOutcome, GameInfoError> {
    gameinfo::restore_vanilla(game_dir)
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "test assertions")]
mod tests {
    use super::*;
    use crate::server::Server;
    use std::fs;

    const STOCK_GAMEINFO: &str = r#""GameInfo"
{
	FileSystem
	{
		SearchPaths
		{
			Game				citadel
			Game				core
		}
	}
}
"#;

    fn make_game() -> tempfile::TempDir {
        let temp = tempfile::tempdir().unwrap();
        fs::create_dir_all(temp.path().join("citadel")).unwrap();
        fs::write(gameinfo::gameinfo_path(temp.path()), STOCK_GAMEINFO).unwrap();
        temp
    }

    fn make_pack(game: &Path, bytes: &[u8], password_required: bool) -> Pack {
        Pack {
            server: Server::sample("Test", password_required).unwrap(),
            game: game.to_owned(),
            bytes: bytes.to_vec(),
            maps: Vec::new(),
        }
    }

    #[test]
    fn install_and_restore_leave_a_vanilla_game() {
        let temp = make_game();
        let game = temp.path();
        let pack = make_pack(game, b"pack", false);
        let target = pack.server.manifest.target(None);
        for _ in 0..2 {
            install(&pack, &target).unwrap();
            check_installed(&pack).unwrap();
        }
        assert_eq!(fs::read(gameinfo::modpack_path(game)).unwrap(), b"pack");
        assert!(launch::reconnect_cfg_path(game).exists());

        let restored = restore_game(game).unwrap();
        assert!(restored.gameinfo_changed && restored.modpack_removed);
        let gameinfo_path = gameinfo::gameinfo_path(game);
        assert_eq!(fs::read_to_string(&gameinfo_path).unwrap(), STOCK_GAMEINFO);
        let backup = gameinfo_path.with_file_name(gameinfo::BACKUP_NAME);
        for path in [
            gameinfo::modpack_path(game),
            launch::reconnect_cfg_path(game),
            backup,
        ] {
            assert!(!path.exists(), "{}", path.display());
        }
        assert!(restore_game(game).unwrap().is_noop());
    }

    #[test]
    fn running_game_needs_the_same_pack() {
        let temp = make_game();
        let game = temp.path();
        let pack = make_pack(game, b"pack", true);
        let target = pack.server.manifest.target(Some("synthetic".to_owned()));
        let needs_restart = |pack: &Pack| {
            let result = join_target(pack, &target, true);
            matches!(result, Err(JoinError::RestartRequired))
        };
        assert!(needs_restart(&pack));
        modpack::install(game, b"pack").unwrap();
        assert!(needs_restart(&pack), "gameinfo.gi is not patched");
        assert!(!launch::reconnect_cfg_path(game).exists());
        assert_eq!(
            fs::read_to_string(gameinfo::gameinfo_path(game)).unwrap(),
            STOCK_GAMEINFO
        );

        gameinfo::patch_gameinfo(game).unwrap();
        assert!(needs_restart(&make_pack(game, b"other", true)));
        let mode = join_target(&pack, &target, true).unwrap();
        assert_eq!(mode, LaunchMode::ReconnectReady);
        let cfg = fs::read_to_string(launch::reconnect_cfg_path(game)).unwrap();
        assert!(cfg.ends_with("password \"synthetic\"\nconnect [A:1:1:1]\n"));
    }

    #[test]
    fn only_a_current_download_updates_the_reconnect_tile() {
        let temp = make_game();
        let game = temp.path();
        let pack = make_pack(game, b"pack", false);
        let previous = Target::new("[A:1:9:9]", None);
        install(&pack, &previous).unwrap();
        let cfg = || fs::read_to_string(launch::reconnect_cfg_path(game)).unwrap();
        let before = cfg();

        let current = CancelToken::new();
        let cancelled = CancelToken::new();
        cancelled.cancel();
        let finish = |pack: &Pack, running, cancel| {
            finish_auto_reconnect(pack, check_auto_reconnect(pack, running), cancel)
        };
        assert!(!finish(&pack, true, &cancelled).unwrap());
        assert!(!finish(&pack, false, &current).unwrap());
        assert!(!finish(&make_pack(game, b"pack", true), true, &current).unwrap());
        assert!(matches!(
            finish(&make_pack(game, b"other", false), true, &current),
            Err(JoinError::RestartRequired)
        ));
        assert_eq!(cfg(), before);

        assert!(finish(&pack, true, &current).unwrap());
        assert!(cfg().ends_with("connect [A:1:1:1]\n"));
    }
}
