//! Steam discovery and `libraryfolders.vdf` parsing for Deadlock (app id `1422450`).

use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use thiserror::Error;

pub const DEADLOCK_APP_ID: &str = "1422450";
const GAME_DIR_NAMES: [&str; 2] = ["Deadlock", "Project8Staging"];

/// How Steam is installed on this machine.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SteamFlavor {
    Native,
    Flatpak,
    Snap,
}

/// A located Steam installation.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SteamInstall {
    pub root: PathBuf,
    pub flavor: SteamFlavor,
}

/// Errors from Steam detection, folder validation, or VDF parsing.
#[derive(Debug, Error)]
pub enum SteamError {
    #[error("HOME is not set, so Steam could not be located")]
    HomeNotSet,
    #[error("Steam installation was not found")]
    SteamNotFound { checked: Vec<PathBuf> },
    #[error("could not read {path}: {source}")]
    ReadLibraryFolders {
        path: PathBuf,
        #[source]
        source: io::Error,
    },
    #[error("could not parse {path}: {reason}")]
    ParseLibraryFolders { path: PathBuf, reason: String },
    #[error("Deadlock was not found in any Steam library")]
    DeadlockNotInstalled { searched: Vec<PathBuf> },
    #[error("not a Deadlock folder: {0}")]
    NotAGameDir(PathBuf),
    #[error("Steam detection is only supported on Windows and Linux")]
    UnsupportedPlatform,
}

impl SteamInstall {
    /// Locate the Steam installation on this machine.
    pub fn find() -> Result<Self, SteamError> {
        find_steam_install()
    }
}

/// Locate Deadlock's `game` directory (the folder containing `citadel/`) in Steam libraries.
pub fn detect_game_dir() -> Result<PathBuf, SteamError> {
    let install = find_steam_install()?;
    find_deadlock_game_dir_in(&install.root)
}

/// Validate and normalize a user-chosen folder to Deadlock's `game` directory.
///
/// Accepts the `game` directory itself, its parent Deadlock folder, or the `citadel` folder.
pub fn normalize_game_dir(path: &Path) -> Result<PathBuf, SteamError> {
    if path.join("citadel").is_dir() {
        return Ok(path.to_path_buf());
    }
    let nested = path.join("game");
    if nested.join("citadel").is_dir() {
        return Ok(nested);
    }
    let is_citadel = path
        .file_name()
        .is_some_and(|name| name.eq_ignore_ascii_case("citadel"));
    if is_citadel
        && path.join("gameinfo.gi").is_file()
        && let Some(parent) = path.parent()
    {
        return Ok(parent.to_path_buf());
    }
    Err(SteamError::NotAGameDir(path.to_path_buf()))
}

/// Find Deadlock's `game` directory using an already-located Steam root.
pub fn find_deadlock_game_dir_in(steam_root: &Path) -> Result<PathBuf, SteamError> {
    let vdf_path = steam_root.join("steamapps").join("libraryfolders.vdf");
    let mut libraries = if vdf_path.is_file() {
        let content =
            fs::read_to_string(&vdf_path).map_err(|source| SteamError::ReadLibraryFolders {
                path: vdf_path.clone(),
                source,
            })?;
        parse_library_folders(&content).map_err(|reason| SteamError::ParseLibraryFolders {
            path: vdf_path.clone(),
            reason,
        })?
    } else {
        Vec::new()
    };
    if !libraries.iter().any(|lib| lib.path == steam_root) {
        libraries.push(Library {
            path: steam_root.to_path_buf(),
            claims_deadlock: false,
        });
    }
    libraries.sort_by_key(|lib| !lib.claims_deadlock);
    let mut searched = Vec::with_capacity(libraries.len());
    for library in &libraries {
        searched.push(library.path.clone());
        let common = library.path.join("steamapps").join("common");
        for name in GAME_DIR_NAMES {
            let game_dir = common.join(name).join("game");
            if game_dir.join("citadel").is_dir() {
                return Ok(game_dir);
            }
        }
    }
    Err(SteamError::DeadlockNotInstalled { searched })
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct Library {
    path: PathBuf,
    claims_deadlock: bool,
}

enum VdfToken {
    Open,
    Close,
    Text(String),
}

fn tokenize_vdf(content: &str) -> Result<Vec<VdfToken>, String> {
    let mut chars = content.trim_start_matches('\u{feff}').chars().peekable();
    let mut tokens = Vec::new();
    while let Some(ch) = chars.next() {
        let token = match ch {
            '{' => VdfToken::Open,
            '}' => VdfToken::Close,
            '/' if chars.peek() == Some(&'/') => {
                chars.by_ref().find(|ch| *ch == '\n');
                continue;
            }
            '"' => {
                let mut text = String::new();
                loop {
                    match chars.next().ok_or("unterminated VDF string")? {
                        '"' => break VdfToken::Text(text),
                        '\\' => match chars.next().ok_or("dangling escape in VDF string")? {
                            'n' => text.push('\n'),
                            't' => text.push('\t'),
                            escaped @ ('\\' | '"') => text.push(escaped),
                            other => text.extend(['\\', other]),
                        },
                        other => text.push(other),
                    }
                }
            }
            _ if ch.is_whitespace() => continue,
            _ => {
                let mut text = String::from(ch);
                while let Some(next) =
                    chars.next_if(|ch| !ch.is_whitespace() && !matches!(ch, '{' | '}' | '"' | '/'))
                {
                    text.push(next);
                }
                VdfToken::Text(text)
            }
        };
        tokens.push(token);
    }
    Ok(tokens)
}

/// Modern files hold `{ "path" ... "apps" { id ... } }` blocks, legacy ones `"1" "path"` pairs.
fn parse_library_folders(content: &str) -> Result<Vec<Library>, String> {
    let mut libraries: Vec<Library> = Vec::new();
    let mut parents: Vec<String> = Vec::new();
    let mut key: Option<String> = None;
    let mut found = false;
    let add = |libraries: &mut Vec<Library>, path: &str| {
        libraries.push(Library {
            path: PathBuf::from(path.trim()),
            claims_deadlock: false,
        });
    };
    for token in tokenize_vdf(content)? {
        let text = match token {
            VdfToken::Open => {
                parents.push(
                    key.take()
                        .ok_or("VDF object without a name")?
                        .to_lowercase(),
                );
                let in_folders = parents[0] == "libraryfolders";
                found |= in_folders;
                if in_folders && parents.len() == 2 {
                    add(&mut libraries, "");
                }
                continue;
            }
            VdfToken::Close => {
                if key.is_some() || parents.pop().is_none() {
                    return Err("unexpected '}' in VDF".into());
                }
                continue;
            }
            VdfToken::Text(text) => text,
        };
        let Some(name) = key.take() else {
            key = Some(text);
            continue;
        };
        if parents.first().is_none_or(|root| root != "libraryfolders") {
            continue;
        }
        match (parents.len(), libraries.last_mut()) {
            (1, _) if name.bytes().all(|byte| byte.is_ascii_digit()) => add(&mut libraries, &text),
            (2, Some(library)) if name.eq_ignore_ascii_case("path") => {
                library.path = PathBuf::from(text.trim());
            }
            (3, Some(library)) if parents[2] == "apps" && name == DEADLOCK_APP_ID => {
                library.claims_deadlock = true;
            }
            _ => {}
        }
    }
    if !found || key.is_some() || !parents.is_empty() {
        return Err("libraryfolders.vdf is incomplete".into());
    }
    libraries.retain(|library| !library.path.as_os_str().is_empty());
    Ok(libraries)
}

#[cfg(target_os = "linux")]
fn find_steam_install() -> Result<SteamInstall, SteamError> {
    let home = std::env::var_os("HOME")
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
        .ok_or(SteamError::HomeNotSet)?;
    let candidates = [
        (".steam/steam", SteamFlavor::Native),
        (".local/share/Steam", SteamFlavor::Native),
        (
            ".var/app/com.valvesoftware.Steam/data/Steam",
            SteamFlavor::Flatpak,
        ),
        ("snap/steam/common/.local/share/Steam", SteamFlavor::Snap),
    ]
    .map(|(path, flavor)| (home.join(path), flavor));
    let mut checked = Vec::with_capacity(candidates.len());
    let mut first_existing: Option<SteamInstall> = None;
    for (root, flavor) in candidates {
        checked.push(root.clone());
        if root.join("steamapps").join("libraryfolders.vdf").is_file() {
            return Ok(SteamInstall { root, flavor });
        }
        if first_existing.is_none() && root.is_dir() {
            first_existing = Some(SteamInstall { root, flavor });
        }
    }
    first_existing.ok_or(SteamError::SteamNotFound { checked })
}

#[cfg(windows)]
fn find_steam_install() -> Result<SteamInstall, SteamError> {
    use winreg::RegKey;
    use winreg::enums::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE};

    let hkcu = RegKey::predef(HKEY_CURRENT_USER);
    let hklm = RegKey::predef(HKEY_LOCAL_MACHINE);
    let probes: [(&RegKey, &str, &str); 3] = [
        (&hkcu, "Software\\Valve\\Steam", "SteamPath"),
        (&hklm, "SOFTWARE\\WOW6432Node\\Valve\\Steam", "InstallPath"),
        (&hklm, "SOFTWARE\\Valve\\Steam", "InstallPath"),
    ];
    let mut checked = Vec::new();
    for (root_key, subkey, value_name) in probes {
        let Ok(key) = root_key.open_subkey(subkey) else {
            continue;
        };
        let Ok(value) = key.get_value::<String, _>(value_name) else {
            continue;
        };
        let trimmed = value.trim();
        if trimmed.is_empty() {
            continue;
        }
        let root = PathBuf::from(trimmed);
        checked.push(root.clone());
        if root.is_dir() {
            return Ok(SteamInstall {
                root,
                flavor: SteamFlavor::Native,
            });
        }
    }
    Err(SteamError::SteamNotFound { checked })
}

#[cfg(not(any(target_os = "linux", windows)))]
fn find_steam_install() -> Result<SteamInstall, SteamError> {
    Err(SteamError::UnsupportedPlatform)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_game(library: &Path, dir_name: &str) {
        let citadel = library
            .join("steamapps")
            .join("common")
            .join(dir_name)
            .join("game")
            .join("citadel");
        fs::create_dir_all(&citadel).unwrap();
    }

    #[test]
    fn parses_modern_library_folders() {
        let vdf = r#"
"libraryfolders"
{
    "0"
    {
        "path"        "/home/player/.steam/steam"
        "label"       ""
        "apps"
        {
            "228980"  "12345"
            "1422450" "987654"
        }
    }
    "1"
    {
        "path"        "/mnt/games/Steam Library"
        "apps"
        {
            "730" "111"
        }
    }
}
"#;
        let libraries = parse_library_folders(vdf).unwrap();
        assert_eq!(libraries.len(), 2);
        assert_eq!(
            libraries[0].path,
            PathBuf::from("/home/player/.steam/steam")
        );
        assert!(libraries[0].claims_deadlock);
        assert_eq!(libraries[1].path, PathBuf::from("/mnt/games/Steam Library"));
        assert!(!libraries[1].claims_deadlock);
    }

    #[test]
    fn parses_legacy_and_escaped_library_folders() {
        let vdf = "\u{feff}\"LibraryFolders\"\n{\n\t\"TimeNextStatsReport\"\t\"1\"\n\t\"1\"\t\"C:\\\\Steam Library\"\n\t\"2\"\t\"/opt/Steam\"\n}\n";
        let libraries = parse_library_folders(vdf).unwrap();
        assert_eq!(libraries.len(), 2);
        assert_eq!(libraries[0].path, PathBuf::from("C:\\Steam Library"));
        assert_eq!(libraries[1].path, PathBuf::from("/opt/Steam"));
        assert!(libraries.iter().all(|lib| !lib.claims_deadlock));
    }

    #[test]
    fn parses_comments_and_bare_tokens() {
        let vdf = "// header\nlibraryfolders { 0 { path \"/games/steam\" // trailing\n apps { 1422450 \"x\" } } }";
        let libraries = parse_library_folders(vdf).unwrap();
        assert_eq!(libraries.len(), 1);
        assert_eq!(libraries[0].path, PathBuf::from("/games/steam"));
        assert!(libraries[0].claims_deadlock);
    }

    #[test]
    fn rejects_malformed_vdf() {
        assert!(parse_library_folders("{\"libraryfolders\" {").is_err());
        assert!(parse_library_folders("\"apps\" { }").is_err());
        assert!(parse_library_folders("").is_err());
        assert!(parse_library_folders("\"libraryfolders\" \"nope\"").is_err());
    }

    #[test]
    fn finds_game_in_claimed_library_before_other_libraries() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("steam");
        let other = temp.path().join("other");
        make_game(&root, "Deadlock");
        make_game(&other, "Deadlock");
        fs::create_dir_all(root.join("steamapps")).unwrap();
        let vdf = format!(
            "\"libraryfolders\"\n{{\n\t\"0\"\n\t{{\n\t\t\"path\" \"{}\"\n\t\t\"apps\" {{ \"730\" \"1\" }}\n\t}}\n\t\"1\"\n\t{{\n\t\t\"path\" \"{}\"\n\t\t\"apps\" {{ \"1422450\" \"2\" }}\n\t}}\n}}\n",
            root.display(),
            other.display()
        );
        fs::write(root.join("steamapps").join("libraryfolders.vdf"), vdf).unwrap();
        let found = find_deadlock_game_dir_in(&root).unwrap();
        assert_eq!(found, other.join("steamapps/common/Deadlock/game"));
    }

    #[test]
    fn finds_project8staging_in_secondary_library_and_accepts_missing_vdf() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("steam");
        let library = temp.path().join("lib two");
        make_game(&library, "Project8Staging");
        fs::create_dir_all(root.join("steamapps")).unwrap();
        let vdf = format!(
            "\"libraryfolders\"\n{{\n\t\"0\"\n\t{{\n\t\t\"path\" \"{}\"\n\t}}\n}}\n",
            library.display()
        );
        fs::write(root.join("steamapps").join("libraryfolders.vdf"), vdf).unwrap();
        assert_eq!(
            find_deadlock_game_dir_in(&root).unwrap(),
            library.join("steamapps/common/Project8Staging/game")
        );

        let bare_root = temp.path().join("bare-steam");
        make_game(&bare_root, "Deadlock");
        assert_eq!(
            find_deadlock_game_dir_in(&bare_root).unwrap(),
            bare_root.join("steamapps/common/Deadlock/game")
        );
    }

    #[test]
    fn reports_missing_game_and_malformed_vdf() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("steam");
        fs::create_dir_all(root.join("steamapps")).unwrap();
        let missing = find_deadlock_game_dir_in(&root);
        assert!(matches!(
            missing,
            Err(SteamError::DeadlockNotInstalled { .. })
        ));

        fs::write(
            root.join("steamapps").join("libraryfolders.vdf"),
            "\"libraryfolders\" {",
        )
        .unwrap();
        let broken = find_deadlock_game_dir_in(&root);
        assert!(matches!(
            broken,
            Err(SteamError::ParseLibraryFolders { .. })
        ));
    }

    #[test]
    fn normalizes_game_folder_selections() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("Deadlock");
        let game = root.join("game");
        let citadel = game.join("citadel");
        fs::create_dir_all(&citadel).unwrap();
        fs::write(citadel.join("gameinfo.gi"), "").unwrap();
        assert_eq!(normalize_game_dir(&game).unwrap(), game);
        assert_eq!(normalize_game_dir(&root).unwrap(), game);
        assert_eq!(normalize_game_dir(&citadel).unwrap(), game);
        let empty = temp.path().join("empty");
        fs::create_dir_all(&empty).unwrap();
        assert!(matches!(
            normalize_game_dir(&empty),
            Err(SteamError::NotAGameDir(_))
        ));
    }
}
