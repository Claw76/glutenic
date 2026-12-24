//! Installs a server's startup VPK into the game folder.

use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use sha2::{Digest, Sha256};
use thiserror::Error;

use crate::fsutil::write_atomic;
use crate::gameinfo;

pub(crate) const TEMP_NAME: &str = "pak01_dir.vpk.glutenic.tmp";

/// Errors from installing the startup VPK.
#[derive(Debug, Error)]
pub enum ModpackError {
    #[error("not a Deadlock game folder: {0}")]
    NotAGameDir(PathBuf),
    #[error("modpack file error at {path}: {source}")]
    Io {
        path: PathBuf,
        #[source]
        source: io::Error,
    },
}

/// SHA-256 digest of arbitrary bytes.
#[must_use]
pub fn sha256_bytes(data: &[u8]) -> [u8; 32] {
    Sha256::digest(data).into()
}

/// True when `<game_dir>/citadel/glutenic_mod/pak01_dir.vpk` is exactly `vpk`.
pub fn is_installed(game_dir: &Path, vpk: &[u8]) -> Result<bool, ModpackError> {
    if !game_dir.join("citadel").is_dir() {
        return Err(ModpackError::NotAGameDir(game_dir.to_path_buf()));
    }
    let target = gameinfo::modpack_path(game_dir);
    match fs::read(&target) {
        Ok(existing) => Ok(existing == vpk),
        Err(source) if source.kind() == io::ErrorKind::NotFound => Ok(false),
        Err(source) => Err(ModpackError::Io {
            path: target,
            source,
        }),
    }
}

/// Install `vpk` as `<game_dir>/citadel/glutenic_mod/pak01_dir.vpk`, unless it is already there.
pub fn install(game_dir: &Path, vpk: &[u8]) -> Result<(), ModpackError> {
    if is_installed(game_dir, vpk)? {
        return Ok(());
    }
    let target = gameinfo::modpack_path(game_dir);
    fs::create_dir_all(target.parent().unwrap_or(game_dir))
        .and_then(|()| write_atomic(&target, &target.with_file_name(TEMP_NAME), vpk, false))
        .map_err(|source| ModpackError::Io {
            path: target,
            source,
        })
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "test assertions")]
mod tests {
    use super::*;

    #[test]
    fn install_replaces_other_packs_and_skips_the_same_one() {
        let temp = tempfile::tempdir().unwrap();
        let game = temp.path();
        assert!(matches!(
            install(game, b"new"),
            Err(ModpackError::NotAGameDir(_))
        ));
        fs::create_dir_all(game.join("citadel")).unwrap();
        assert!(!is_installed(game, b"new").unwrap());

        install(game, b"stale").unwrap();
        install(game, b"new").unwrap();
        let target = gameinfo::modpack_path(game);
        assert_eq!(fs::read(&target).unwrap(), b"new");
        assert!(!target.with_file_name(TEMP_NAME).exists());
        assert!(is_installed(game, b"new").unwrap());

        let written = fs::metadata(&target).unwrap().modified().unwrap();
        install(game, b"new").unwrap();
        let after = fs::metadata(&target).unwrap().modified().unwrap();
        assert_eq!(after, written, "an identical VPK must not be rewritten");
    }
}
