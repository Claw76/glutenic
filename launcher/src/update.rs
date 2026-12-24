//! Launcher updates from the project's GitHub releases, signed with our release key.

use std::collections::BTreeMap;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::process::Command;

use minisign_verify::{PublicKey, Signature};
use serde::Deserialize;
use thiserror::Error;

use crate::http::{self, CancelToken, HttpError};
use crate::maps::encode_hex;
use crate::modpack::sha256_bytes;

const KEYS: &str = include_str!("../release-keys.txt");
/// `owner/name` on GitHub. The release workflow sets it, so local builds never update.
const REPOSITORY: Option<&str> = option_env!("GLUTENIC_REPOSITORY");
const PRODUCT: &str = "glutenic-launcher";
const LIST: &str = "release.json";
const PLATFORM: &str = if cfg!(windows) {
    "windows-x86_64"
} else {
    "linux-x86_64"
};
const MAX_LIST: usize = 64 * 1024;
const MAX_LAUNCHER: usize = 128 * 1024 * 1024;

#[derive(Debug, Error)]
pub enum UpdateError {
    #[error("Update not possible: {0}")]
    Http(#[from] HttpError),
    #[error("Update refused: it is not signed by the launcher's authors.")]
    Signature,
    #[error("Update refused: its release list is not valid.")]
    List,
    #[error("Update refused: the download is damaged.")]
    Damaged,
    #[error("Could not replace the launcher: {0}. Download the new version yourself.")]
    Replace(io::Error),
    #[error("Updated. Start the launcher again: {0}")]
    Restart(io::Error),
}

type Version = [u32; 3];

/// A newer launcher that our release key vouches for.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Update {
    pub version: String,
    url: String,
    size: usize,
    sha256: String,
}

impl Update {
    /// An example for the interface previews.
    pub(crate) fn sample() -> Self {
        Self {
            version: "9.9.9".into(),
            url: String::new(),
            size: 0,
            sha256: String::new(),
        }
    }
}

#[derive(Deserialize)]
struct ReleaseList {
    product: String,
    version: String,
    files: BTreeMap<String, ReleaseFile>,
}

#[derive(Deserialize)]
struct ReleaseFile {
    name: String,
    size: usize,
    sha256: String,
}

/// Look for a newer launcher. `None` when this one is current or cannot update itself.
///
/// # Errors
///
/// When GitHub cannot be reached, or the release list is not validly signed.
pub fn check(cancel: &CancelToken) -> Result<Option<Update>, UpdateError> {
    let Some(repository) = REPOSITORY.filter(|_| keys(KEYS).next().is_some()) else {
        return Ok(None);
    };
    let latest = format!("https://github.com/{repository}/releases/latest/download/{LIST}");
    let list = http::get_redirected(&latest, MAX_LIST, cancel)?;
    let signature = http::get_redirected(&format!("{latest}.minisig2"), MAX_LIST, cancel)?;
    read_list(
        &list,
        &signature,
        KEYS,
        repository,
        env!("CARGO_PKG_VERSION"),
    )
}

fn keys(text: &str) -> impl Iterator<Item = &str> {
    text.lines()
        .map(str::trim)
        .filter(|line| !line.is_empty() && !line.starts_with('#'))
}

fn read_list(
    list: &[u8],
    signature: &[u8],
    keys_text: &str,
    repository: &str,
    current: &str,
) -> Result<Option<Update>, UpdateError> {
    let signature = str::from_utf8(signature)
        .ok()
        .and_then(|text| Signature::decode(text).ok())
        .ok_or(UpdateError::Signature)?;
    let signed = keys(keys_text)
        .filter_map(|key| PublicKey::from_base64(key).ok())
        .any(|key| key.verify(list, &signature, false).is_ok());
    if !signed {
        return Err(UpdateError::Signature);
    }
    let mut list: ReleaseList = serde_json::from_slice(list).map_err(|_| UpdateError::List)?;
    let version = parse_version(&list.version).ok_or(UpdateError::List)?;
    if list.product != PRODUCT {
        return Err(UpdateError::List);
    }
    // Refuse older versions too: someone could offer an old list that we once signed.
    if parse_version(current).is_none_or(|current| version <= current) {
        return Ok(None);
    }
    let Some(file) = list.files.remove(PLATFORM) else {
        return Ok(None);
    };
    let safe = |c: char| c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.');
    if file.size > MAX_LAUNCHER || file.name.is_empty() || !file.name.chars().all(safe) {
        return Err(UpdateError::List);
    }
    Ok(Some(Update {
        url: format!(
            "https://github.com/{repository}/releases/download/v{}/{}",
            list.version, file.name
        ),
        version: list.version,
        size: file.size,
        sha256: file.sha256,
    }))
}

fn parse_version(text: &str) -> Option<Version> {
    let mut parts = text.split('.').map(|part| {
        let digits = !part.is_empty() && part.bytes().all(|byte| byte.is_ascii_digit());
        digits.then(|| part.parse().ok()).flatten()
    });
    let version = [parts.next()??, parts.next()??, parts.next()??];
    parts.next().is_none().then_some(version)
}

/// Download an update, replace this program with it and start it.
///
/// # Errors
///
/// When the download does not match the signed list, or the program cannot be replaced.
pub fn install(update: &Update) -> Result<(), UpdateError> {
    // Ask first: Linux reports another path once the file is replaced.
    let program = std::env::current_exe().map_err(UpdateError::Replace)?;
    let data = http::get_redirected(&update.url, update.size, &CancelToken::new())?;
    verify(update, &data)?;
    replace(&program, &data).map_err(UpdateError::Replace)?;
    Command::new(&program)
        .spawn()
        .map(drop)
        .map_err(UpdateError::Restart)
}

fn verify(update: &Update, data: &[u8]) -> Result<(), UpdateError> {
    if data.len() == update.size && encode_hex(&sha256_bytes(data)) == update.sha256 {
        Ok(())
    } else {
        Err(UpdateError::Damaged)
    }
}

fn beside(program: &Path, extension: &str) -> PathBuf {
    let mut name = program.file_name().unwrap_or_default().to_owned();
    name.push(extension);
    program.with_file_name(name)
}

fn replace(program: &Path, data: &[u8]) -> io::Result<()> {
    let (new, old) = (beside(program, ".new"), beside(program, ".old"));
    let result = fs::write(&new, data)
        .and_then(|()| fs::set_permissions(&new, fs::metadata(program)?.permissions()))
        .and_then(|()| {
            // Windows cannot overwrite a running program, but it can rename one.
            fs::rename(program, &old)?;
            fs::rename(&new, program).inspect_err(|_| {
                let _ = fs::rename(&old, program);
            })
        });
    if result.is_err() {
        let _ = fs::remove_file(&new);
    }
    // Windows still runs it. The next start removes it.
    let _ = fs::remove_file(&old);
    result
}

/// Remove the previous version that an update left behind on Windows.
pub fn remove_old() {
    if let Ok(program) = std::env::current_exe() {
        let _ = fs::remove_file(beside(&program, ".old"));
    }
}

#[cfg(test)]
#[allow(clippy::unwrap_used, reason = "test assertions")]
mod tests {
    use super::*;

    const LIST: &[u8] = include_bytes!("../../tests/fixtures/release/release.json");
    const SIGNATURE: &[u8] = include_bytes!("../../tests/fixtures/release/release.json.minisig2");
    const KEY: &str = include_str!("../../tests/fixtures/release/key.txt");
    /// A valid key that did not sign the fixture.
    const OTHER_KEY: &str = "U0yV+0ypAWtC363ymalolx9LPI1YqHrziDHJNNaMG/68uZ42C9Ui71EP";

    fn read(list: &[u8], keys: &str, current: &str) -> Result<Option<Update>, UpdateError> {
        read_list(list, SIGNATURE, keys, "example/game", current)
    }

    #[test]
    fn a_signed_newer_version_is_offered() {
        // Either key may sign, so losing one does not stop updates.
        let keys = format!("# comment\n\n{OTHER_KEY}\n{KEY}");
        let update = read(LIST, &keys, "1.2.2").unwrap().unwrap();
        assert_eq!(update.version, "1.2.3");
        let url = "https://github.com/example/game/releases/download/v1.2.3/glutenic-launcher-";
        assert!(update.url.starts_with(&format!("{url}{PLATFORM}")));
        assert!(verify(&update, b"hello").is_ok());
        for wrong in [&b"hellO"[..], b"hell", b"hello!"] {
            assert!(matches!(verify(&update, wrong), Err(UpdateError::Damaged)));
        }
    }

    #[test]
    fn the_same_or_an_older_version_is_not_offered() {
        for current in ["1.2.3", "1.2.4", "1.10.0", "2.0.0", "broken"] {
            assert_eq!(read(LIST, KEY, current).unwrap(), None, "{current}");
        }
    }

    #[test]
    fn other_signatures_are_refused() {
        let changed = String::from_utf8_lossy(LIST).replace("1.2.3", "1.2.4");
        for (list, keys) in [
            (changed.as_bytes(), KEY),
            (LIST, OTHER_KEY),
            (LIST, ""),
            (LIST, "not a key"),
        ] {
            assert!(matches!(
                read(list, keys, "1.0.0"),
                Err(UpdateError::Signature)
            ));
        }
        let unsigned = read_list(LIST, b"", KEY, "example/game", "1.0.0");
        assert!(matches!(unsigned, Err(UpdateError::Signature)));
    }

    #[test]
    fn versions_have_three_numbers() {
        assert_eq!(parse_version("0.10.2"), Some([0, 10, 2]));
        for text in ["", "1.2", "1.2.3.4", "1.2.x", "+1.2.3", "1..3", "v1.2.3"] {
            assert_eq!(parse_version(text), None, "{text}");
        }
    }

    #[test]
    fn the_tracked_keys_can_be_read() {
        for key in keys(KEYS) {
            assert!(PublicKey::from_base64(key).is_ok(), "{key}");
        }
    }

    #[test]
    fn replacing_keeps_permissions_and_leaves_nothing_behind() {
        let folder = tempfile::tempdir().unwrap();
        let program = folder.path().join("launcher.exe");
        fs::write(&program, "old").unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&program, fs::Permissions::from_mode(0o750)).unwrap();
        }
        let before = fs::metadata(&program).unwrap().permissions();
        replace(&program, b"new").unwrap();
        assert_eq!(fs::read(&program).unwrap(), b"new");
        assert_eq!(fs::metadata(&program).unwrap().permissions(), before);
        assert_eq!(fs::read_dir(folder.path()).unwrap().count(), 1);

        assert!(replace(&folder.path().join("missing"), b"new").is_err());
        assert_eq!(fs::read_dir(folder.path()).unwrap().count(), 1);
    }
}
