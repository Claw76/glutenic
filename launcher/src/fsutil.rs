//! Crash-safe file replacement shared by the installers.

use std::fs::{self, OpenOptions};
use std::io::{self, Write};
use std::path::{Path, PathBuf};

/// Write `data` to `temp`, then rename it over `path`. `private` makes it owner-only on Unix.
///
/// # Errors
///
/// Returns the I/O error after removing the temporary file.
pub fn write_atomic(path: &Path, temp: &Path, data: &[u8], private: bool) -> io::Result<()> {
    let mut options = OpenOptions::new();
    options.write(true).create(true).truncate(true);
    #[cfg(unix)]
    if private {
        std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o600);
    }
    #[cfg(not(unix))]
    let _ = private;
    let result = options
        .open(temp)
        .and_then(|mut file| file.write_all(data))
        .and_then(|()| fs::rename(temp, path));
    if result.is_err() {
        let _ = fs::remove_file(temp);
    }
    result
}

/// Folder for downloads that survive **Restore Vanilla**.
pub(crate) fn cache_dir() -> PathBuf {
    let var = |name| {
        std::env::var_os(name)
            .filter(|value| !value.is_empty())
            .map(PathBuf::from)
    };
    let base = if cfg!(windows) {
        var("LOCALAPPDATA").map(|dir| dir.join("glutenic-launcher/cache"))
    } else {
        var("XDG_CACHE_HOME")
            .or_else(|| var("HOME").map(|home| home.join(".cache")))
            .map(|dir| dir.join("glutenic-launcher"))
    };
    base.unwrap_or_else(|| std::env::temp_dir().join("glutenic-launcher"))
}
