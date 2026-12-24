//! Safe, idempotent `gameinfo.gi` patching for the Glutenic startup VPK.
//!
//! The launcher owns a single marker-delimited block inside `FileSystem/SearchPaths`:
//! `// glutenic-mod-start` … `// glutenic-mod-end`. Only that block and stray
//! `Game citadel/glutenic_mod` entries are ever removed or rewritten, so Deadlock Mod
//! Manager (`gameinfo.gi.bak`, `// Deadlock Mod Manager - Start`) and Deadworks
//! (`gameinfo.gi.deadworks.bak`, `// Deadworks Launcher - Start`) blocks are left intact.

use std::fs;
use std::io;
use std::path::{Path, PathBuf};

use thiserror::Error;

use crate::fsutil::write_atomic;

/// Directory under `citadel/` that holds the startup VPK.
pub const GLUTENIC_MOD_DIR: &str = "glutenic_mod";
/// Relative search path mounted above `citadel` in `gameinfo.gi`.
pub const GLUTENIC_SEARCH_PATH: &str = "citadel/glutenic_mod";
/// Vanilla anchor for the derived `MOD` and `DEFAULT_WRITE_PATH` keys.
const ANCHOR_PATH: &str = "citadel";

pub const BLOCK_START: &str = "// glutenic-mod-start";
pub const BLOCK_END: &str = "// glutenic-mod-end";
/// Backup name distinct from DMM's `gameinfo.gi.bak` and Deadworks' `gameinfo.gi.deadworks.bak`.
pub const BACKUP_NAME: &str = "gameinfo.gi.glutenic.bak";
/// Temp name distinct from DMM's `gameinfo.gi.tmp`.
pub const TEMP_NAME: &str = "gameinfo.gi.glutenic.tmp";

const MARKER_LINE_WIDTH: usize = 20;

/// Result of a patch attempt.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PatchOutcome {
    Patched,
    Unchanged,
}

/// What `restore_vanilla` changed.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RestoreOutcome {
    pub gameinfo_changed: bool,
    pub modpack_removed: bool,
}

impl RestoreOutcome {
    /// True when the install was already vanilla.
    #[must_use]
    pub const fn is_noop(self) -> bool {
        !self.gameinfo_changed && !self.modpack_removed
    }
}

/// Errors from reading, rendering, or writing `gameinfo.gi`.
#[derive(Debug, Error)]
pub enum GameInfoError {
    #[error("gameinfo.gi not found at {0}")]
    Missing(PathBuf),
    #[error("could not read {path}: {source}")]
    Read {
        path: PathBuf,
        #[source]
        source: io::Error,
    },
    #[error("could not write {path}: {reason}")]
    Write { path: PathBuf, reason: String },
    #[error("gameinfo.gi is locked. Close Deadlock and try again.")]
    Locked,
    #[error("{0}")]
    InvalidFormat(String),
}

/// `<game_dir>/citadel/gameinfo.gi`.
#[must_use]
pub fn gameinfo_path(game_dir: &Path) -> PathBuf {
    game_dir.join("citadel").join("gameinfo.gi")
}

/// `<game_dir>/citadel/glutenic_mod/pak01_dir.vpk`.
#[must_use]
pub fn modpack_path(game_dir: &Path) -> PathBuf {
    game_dir
        .join("citadel")
        .join(GLUTENIC_MOD_DIR)
        .join("pak01_dir.vpk")
}

/// Insert (or refresh) the Glutenic block above the first plain `Game` entry.
pub fn render_patch(content: &str) -> Result<String, GameInfoError> {
    let cleaned = render_stripped(content)?;
    let located = locate_search_paths(&cleaned).ok_or_else(missing_block)?;
    let mut lines: Vec<String> = cleaned.split_inclusive('\n').map(str::to_owned).collect();
    let open = line_of_offset(&cleaned, located.open);
    let close = line_of_offset(&cleaned, located.close);
    if close <= open {
        return Err(single_line_block());
    }
    let (insert_at, has_mod, has_write, found_game) = scan_entries(&lines, open, close);
    let parent_indent = indent_of(&lines[open]).unwrap_or_default();
    let fallback_indent = format!("{parent_indent}\t");
    let indent = if found_game {
        indent_of(&lines[insert_at])
            .filter(|value| !value.is_empty())
            .unwrap_or_else(|| fallback_indent.clone())
    } else {
        fallback_indent
    };
    let newline = newline_for(&lines[open], &cleaned);
    let mut block = Vec::with_capacity(5);
    block.push(format!("{indent}{BLOCK_START}{newline}"));
    block.push(entry(&indent, "Game", GLUTENIC_SEARCH_PATH, newline));
    if !has_mod {
        block.push(entry(&indent, "Mod", ANCHOR_PATH, newline));
    }
    if !has_write {
        block.push(entry(&indent, "Write", ANCHOR_PATH, newline));
    }
    block.push(format!("{indent}{BLOCK_END}{newline}"));
    if insert_at > 0 && !lines[insert_at - 1].ends_with('\n') {
        lines[insert_at - 1].push_str(newline);
    }
    lines.splice(insert_at..insert_at, block);
    Ok(lines.concat())
}

/// Remove only the Glutenic marker block and stray owned `Game citadel/glutenic_mod` lines.
pub fn render_stripped(content: &str) -> Result<String, GameInfoError> {
    let located = locate_search_paths(content).ok_or_else(missing_block)?;
    let lines: Vec<&str> = content.split_inclusive('\n').collect();
    let open = line_of_offset(content, located.open);
    let close = line_of_offset(content, located.close);
    if close <= open {
        return Err(single_line_block());
    }
    let mut out = String::with_capacity(content.len());
    let mut in_block = false;
    for (index, line) in lines.iter().enumerate() {
        if index <= open || index >= close {
            out.push_str(line);
            continue;
        }
        let trimmed = line.trim();
        if trimmed.starts_with(BLOCK_START) {
            in_block = true;
            continue;
        }
        if trimmed.starts_with(BLOCK_END) {
            in_block = false;
            continue;
        }
        if in_block || is_owned_entry(line) {
            continue;
        }
        out.push_str(line);
    }
    Ok(out)
}

/// True when `<game_dir>/citadel/gameinfo.gi` already contains the exact Glutenic block.
pub fn is_patched(game_dir: &Path) -> Result<bool, GameInfoError> {
    let path = gameinfo_path(game_dir);
    let content = read_gameinfo(&path)?;
    let patched = render_patch(&content)?;
    Ok(patched == content)
}

/// Patch `<game_dir>/citadel/gameinfo.gi`, creating a one-time backup before the first edit.
pub fn patch_gameinfo(game_dir: &Path) -> Result<PatchOutcome, GameInfoError> {
    let path = gameinfo_path(game_dir);
    let content = read_gameinfo(&path)?;
    let patched = render_patch(&content)?;
    if patched == content {
        return Ok(PatchOutcome::Unchanged);
    }
    let backup = path.with_file_name(BACKUP_NAME);
    if !backup.exists() {
        write_gameinfo(&backup, &content)?;
    }
    write_gameinfo(&path, &patched)?;
    Ok(PatchOutcome::Patched)
}

/// Remove the Glutenic block from `gameinfo.gi` and delete the installed modpack VPK.
pub fn restore_vanilla(game_dir: &Path) -> Result<RestoreOutcome, GameInfoError> {
    let path = gameinfo_path(game_dir);
    let content = read_gameinfo(&path)?;
    let stripped = render_stripped(&content)?;
    let gameinfo_changed = if stripped == content {
        false
    } else {
        write_gameinfo(&path, &stripped)?;
        true
    };
    remove_file_if_present(&path.with_file_name(BACKUP_NAME))?;
    remove_file_if_present(&path.with_file_name(TEMP_NAME))?;
    let reconnect_cfg = crate::launch::reconnect_cfg_path(game_dir);
    remove_file_if_present(&reconnect_cfg)?;
    remove_file_if_present(&reconnect_cfg.with_file_name(crate::launch::RECONNECT_CFG_TEMP_NAME))?;
    let maps_removed = crate::maps::remove_installed_maps(game_dir).map_err(|source| {
        write_error(
            &crate::maps::installed_maps_dir(game_dir),
            "could not remove managed maps",
            &source,
        )
    })?;
    let modpack = modpack_path(game_dir);
    let modpack_removed = remove_modpack(&modpack)? || maps_removed;
    Ok(RestoreOutcome {
        gameinfo_changed,
        modpack_removed,
    })
}

fn missing_block() -> GameInfoError {
    GameInfoError::InvalidFormat(
        "Could not find the FileSystem/SearchPaths block in gameinfo.gi".into(),
    )
}

fn single_line_block() -> GameInfoError {
    GameInfoError::InvalidFormat(
        "SearchPaths block in gameinfo.gi is on a single line; refusing to edit".into(),
    )
}

fn scan_entries(lines: &[String], open: usize, close: usize) -> (usize, bool, bool, bool) {
    let mut insert_at = close;
    let mut found_game = false;
    let mut has_mod = false;
    let mut has_write = false;
    for (index, line) in lines.iter().enumerate().take(close).skip(open + 1) {
        let Some(key) = first_token(line) else {
            continue;
        };
        if key.eq_ignore_ascii_case("Mod") {
            has_mod = true;
        } else if key.eq_ignore_ascii_case("Write") {
            has_write = true;
        } else if !found_game && key.eq_ignore_ascii_case("Game") {
            insert_at = index;
            found_game = true;
        }
    }
    (insert_at, has_mod, has_write, found_game)
}

fn entry(indent: &str, key: &str, value: &str, newline: &str) -> String {
    format!("{indent}{key:<MARKER_LINE_WIDTH$}{value}{newline}")
}

fn is_owned_entry(line: &str) -> bool {
    let Some(key) = first_token(line) else {
        return false;
    };
    key.eq_ignore_ascii_case("Game")
        && value_token(line).is_some_and(|value| value.eq_ignore_ascii_case(GLUTENIC_SEARCH_PATH))
}

// ── gameinfo.gi lexing ──

struct Located {
    open: usize,
    close: usize,
}

fn locate_search_paths(content: &str) -> Option<Located> {
    locate_block(content, &["FileSystem", "SearchPaths"])
        .or_else(|| locate_block(content, &["SearchPaths"]))
}

fn locate_block(content: &str, path: &[&str]) -> Option<Located> {
    let bytes = content.as_bytes();
    let mut index = 0usize;
    let mut stack: Vec<String> = Vec::new();
    let mut last: Option<String> = None;
    let mut open: Option<usize> = None;
    let mut open_depth = 0usize;
    while index < bytes.len() {
        match bytes[index] {
            b'/' if bytes.get(index + 1) == Some(&b'/') => {
                while index < bytes.len() && bytes[index] != b'\n' {
                    index += 1;
                }
            }
            b'"' => {
                index += 1;
                let start = index;
                while index < bytes.len() && bytes[index] != b'"' {
                    index += 1;
                }
                last = Some(String::from_utf8_lossy(&bytes[start..index]).into_owned());
                if index < bytes.len() {
                    index += 1;
                }
            }
            b'{' => {
                stack.push(last.take().unwrap_or_default());
                if open.is_none() && ends_with_path(&stack, path) {
                    open = Some(index);
                    open_depth = stack.len();
                }
                index += 1;
            }
            b'}' => {
                if let Some(start) = open
                    && stack.len() == open_depth
                {
                    return Some(Located {
                        open: start,
                        close: index,
                    });
                }
                stack.pop();
                last = None;
                index += 1;
            }
            byte if byte.is_ascii_whitespace() => index += 1,
            _ => {
                let start = index;
                while index < bytes.len() {
                    let current = bytes[index];
                    if current.is_ascii_whitespace()
                        || current == b'{'
                        || current == b'}'
                        || current == b'"'
                    {
                        break;
                    }
                    if current == b'/' && bytes.get(index + 1) == Some(&b'/') {
                        break;
                    }
                    index += 1;
                }
                last = Some(String::from_utf8_lossy(&bytes[start..index]).into_owned());
            }
        }
    }
    None
}

fn ends_with_path(stack: &[String], path: &[&str]) -> bool {
    stack.len() >= path.len()
        && stack[stack.len() - path.len()..]
            .iter()
            .zip(path)
            .all(|(actual, expected)| actual.eq_ignore_ascii_case(expected))
}

fn line_of_offset(content: &str, offset: usize) -> usize {
    content[..offset].matches('\n').count()
}

/// The line with any trailing `//` comment removed, ignoring `//` inside quotes.
fn code_part(line: &str) -> &str {
    let bytes = line.as_bytes();
    let mut quoted = false;
    let mut index = 0usize;
    while index < bytes.len() {
        match bytes[index] {
            b'"' => quoted = !quoted,
            b'/' if !quoted && bytes.get(index + 1) == Some(&b'/') => return &line[..index],
            _ => {}
        }
        index += 1;
    }
    line
}

fn first_token(line: &str) -> Option<&str> {
    let text = code_part(line).trim();
    if text.is_empty() {
        return None;
    }
    text.strip_prefix('"').map_or_else(
        || text.split_whitespace().next(),
        |rest| rest.split('"').next().filter(|token| !token.is_empty()),
    )
}

fn value_token(line: &str) -> Option<&str> {
    let text = code_part(line).trim();
    let rest = match text.strip_prefix('"') {
        Some(rest) => &rest[rest.find('"')? + 1..],
        None => &text[text.find(char::is_whitespace)?..],
    };
    let rest = rest.trim();
    if rest.is_empty() {
        return None;
    }
    rest.strip_prefix('"').map_or_else(
        || rest.split_whitespace().next(),
        |inner| inner.split('"').next(),
    )
}

fn indent_of(line: &str) -> Option<String> {
    let stripped = line.trim_start();
    if stripped.is_empty() {
        return None;
    }
    Some(line[..line.len() - stripped.len()].to_string())
}

fn newline_for(line: &str, content: &str) -> &'static str {
    if line.ends_with("\r\n") || (!line.ends_with('\n') && content.contains("\r\n")) {
        "\r\n"
    } else {
        "\n"
    }
}

// ── Disk I/O ──

fn read_gameinfo(path: &Path) -> Result<String, GameInfoError> {
    match fs::read_to_string(path) {
        Ok(content) => Ok(content),
        Err(source) if source.kind() == io::ErrorKind::NotFound => {
            Err(GameInfoError::Missing(path.to_path_buf()))
        }
        Err(source) => Err(GameInfoError::Read {
            path: path.to_path_buf(),
            source,
        }),
    }
}

fn write_gameinfo(path: &Path, data: &str) -> Result<(), GameInfoError> {
    write_atomic(
        path,
        &path.with_file_name(TEMP_NAME),
        data.as_bytes(),
        false,
    )
    .map_err(|source| write_error(path, "could not replace gameinfo.gi", &source))
}

fn remove_file_if_present(path: &Path) -> Result<(), GameInfoError> {
    match fs::remove_file(path) {
        Ok(()) => Ok(()),
        Err(source) if source.kind() == io::ErrorKind::NotFound => Ok(()),
        Err(source) => Err(write_error(
            path,
            "could not remove launcher artifact",
            &source,
        )),
    }
}

fn remove_modpack(modpack: &Path) -> Result<bool, GameInfoError> {
    let removed = match fs::remove_file(modpack) {
        Ok(()) => true,
        Err(source) if source.kind() == io::ErrorKind::NotFound => false,
        Err(source) => return Err(write_error(modpack, "could not remove modpack", &source)),
    };
    if let Some(dir) = modpack.parent() {
        remove_file_if_present(&dir.join(crate::modpack::TEMP_NAME))?;
        match fs::remove_dir(dir) {
            Ok(()) => {}
            Err(source)
                if source.kind() == io::ErrorKind::NotFound
                    || source.kind() == io::ErrorKind::DirectoryNotEmpty => {}
            Err(source) => return Err(write_error(dir, "could not tidy modpack folder", &source)),
        }
    }
    Ok(removed)
}

fn write_error(path: &Path, action: &str, source: &io::Error) -> GameInfoError {
    if is_sharing_violation(source) {
        GameInfoError::Locked
    } else {
        GameInfoError::Write {
            path: path.to_path_buf(),
            reason: format!("{action}: {source}"),
        }
    }
}

fn is_sharing_violation(error: &io::Error) -> bool {
    #[cfg(windows)]
    {
        // ERROR_SHARING_VIOLATION = 32, ERROR_ACCESS_DENIED = 5
        matches!(error.raw_os_error(), Some(32 | 5))
    }
    #[cfg(not(windows))]
    {
        error.kind() == io::ErrorKind::PermissionDenied
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    const VANILLA: &str = r#""GameInfo"
{
	game 		"citadel"
	FileSystem
	{
		//
		// 3. If no "Mod" key, for the first "Game" search path, it adds a search path called "MOD".
		//
		SearchPaths
		{
			// These are optional language paths.
			Game_Language		citadel_*LANGUAGE*

			Game_LowViolence	citadel_lv

			Game				citadel
			Game				core
		}
	}
}
"#;

    const DMM_PATCHED: &str = r#""GameInfo"
{
	FileSystem
	{
// Deadlock Mod Manager - Start

		SearchPaths
        {
            Game_Language       citadel_*LANGUAGE*
            Game                citadel/addons
            Mod                 citadel
            Write               citadel
            Game                citadel
            Mod                 core
            Write               core
            Game                core
        }
// Deadlock Mod Manager - End
	}
}
"#;

    const DEADWORKS_PATCHED: &str = r#""GameInfo"
{
	FileSystem
	{
		SearchPaths
		{
			// Deadworks Launcher - Start
			Game                citadel/deadworks_mods
			Mod                 citadel
			Write               citadel
			addonroot           citadel/deadworks_addons
			// Deadworks Launcher - End
			Game_Language		citadel_*LANGUAGE*
			Game				citadel
			Game				core
		}
	}
}
"#;

    fn body_tokens(content: &str) -> Vec<String> {
        let located = locate_search_paths(content).unwrap();
        let lines: Vec<&str> = content.split_inclusive('\n').collect();
        let open = line_of_offset(content, located.open);
        let close = line_of_offset(content, located.close);
        lines[open + 1..close]
            .iter()
            .filter_map(|line| {
                first_token(line).map(|key| format!("{key} {}", value_token(line).unwrap_or("")))
            })
            .collect()
    }

    #[test]
    fn vanilla_gets_entry_above_first_plain_game_with_anchors() {
        let out = render_patch(VANILLA).unwrap();
        assert_eq!(
            body_tokens(&out),
            [
                "Game_Language citadel_*LANGUAGE*",
                "Game_LowViolence citadel_lv",
                "Game citadel/glutenic_mod",
                "Mod citadel",
                "Write citadel",
                "Game citadel",
                "Game core",
            ]
        );
        assert!(out.contains(BLOCK_START));
        assert!(out.contains(BLOCK_END));
    }

    #[test]
    fn patch_is_idempotent_and_strip_restores_original() {
        let once = render_patch(VANILLA).unwrap();
        assert_eq!(render_patch(&once).unwrap(), once);
        assert_eq!(render_patch(&render_patch(&once).unwrap()).unwrap(), once);
        assert_eq!(render_stripped(&once).unwrap(), VANILLA);
        assert_eq!(render_stripped(VANILLA).unwrap(), VANILLA);
    }

    #[test]
    fn coexists_with_dmm_without_duplicating_anchors_or_clobbering_entries() {
        let out = render_patch(DMM_PATCHED).unwrap();
        let body = body_tokens(&out);
        assert_eq!(
            body.iter().filter(|line| line.starts_with("Mod ")).count(),
            2,
            "DMM's two Mod keys, none added"
        );
        assert_eq!(
            body.iter()
                .filter(|line| line.starts_with("Write "))
                .count(),
            2,
            "DMM's two Write keys, none added"
        );
        let ours = out.find(GLUTENIC_SEARCH_PATH).unwrap();
        let dmm = out.find("citadel/addons").unwrap();
        assert!(ours < dmm, "Glutenic startup content outranks DMM addons");
        assert!(out.contains("// Deadlock Mod Manager - Start"));
        assert!(out.contains("// Deadlock Mod Manager - End"));
        assert_eq!(render_stripped(&out).unwrap(), DMM_PATCHED);
        assert_eq!(render_patch(&out).unwrap(), out);
    }

    #[test]
    fn coexists_with_deadworks_block() {
        let out = render_patch(DEADWORKS_PATCHED).unwrap();
        let body = body_tokens(&out);
        assert_eq!(
            body.iter().filter(|line| line.starts_with("Mod ")).count(),
            1
        );
        assert_eq!(
            body.iter()
                .filter(|line| line.starts_with("Write "))
                .count(),
            1
        );
        assert!(out.contains("// Deadworks Launcher - Start"));
        assert!(out.contains("// Deadworks Launcher - End"));
        assert!(out.contains("Game                citadel/deadworks_mods"));
        assert!(out.contains("addonroot           citadel/deadworks_addons"));
        let ours = out.find(GLUTENIC_SEARCH_PATH).unwrap();
        let deadworks = out.find("citadel/deadworks_mods").unwrap();
        assert!(ours < deadworks, "startup VPK mounts above other mods");
        assert_eq!(render_stripped(&out).unwrap(), DEADWORKS_PATCHED);
        assert_eq!(render_patch(&out).unwrap(), out);
    }

    #[test]
    fn preserves_crlf_and_missing_trailing_newline() {
        let crlf = VANILLA.replace('\n', "\r\n");
        let out = render_patch(&crlf).unwrap();
        assert!(!out.contains("\n\n"), "no bare LF introduced");
        assert_eq!(out.matches('\n').count(), out.matches("\r\n").count());
        assert_eq!(render_stripped(&out).unwrap(), crlf);

        let no_trailing = VANILLA.trim_end_matches('\n');
        let out = render_patch(no_trailing).unwrap();
        assert!(!out.ends_with('\n'), "trailing newline state preserved");
        assert_eq!(render_stripped(&out).unwrap(), no_trailing);
    }

    #[test]
    fn block_with_no_plain_game_entry_appends_before_close() {
        let odd = "\"GameInfo\"\n{\n\tFileSystem\n\t{\n\t\tSearchPaths\n\t\t{\n\t\t\tGame_Language\tcitadel_*LANGUAGE*\n\t\t}\n\t}\n}\n";
        let out = render_patch(odd).unwrap();
        assert_eq!(
            body_tokens(&out),
            [
                "Game_Language citadel_*LANGUAGE*",
                "Game citadel/glutenic_mod",
                "Mod citadel",
                "Write citadel",
            ]
        );
        assert_eq!(render_stripped(&out).unwrap(), odd);
        assert_eq!(render_patch(&out).unwrap(), out);
    }

    #[test]
    fn stray_glutenic_entry_is_adopted_not_duplicated() {
        let stray = VANILLA.replace(
            "\t\t\tGame\t\t\t\tcitadel\n",
            "\t\t\tGame citadel/glutenic_mod\n\t\t\tGame\t\t\t\tcitadel\n",
        );
        let out = render_patch(&stray).unwrap();
        assert_eq!(out.matches(GLUTENIC_SEARCH_PATH).count(), 1);
        assert_eq!(render_stripped(&out).unwrap(), VANILLA);
    }

    #[test]
    fn markers_inside_block_are_stripped_even_without_markers_around_stray_entries() {
        let half = VANILLA.replace(
            "\t\t\tGame\t\t\t\tcitadel\n",
            "\t\t\tGame citadel/glutenic_mod\n\t\t\t// glutenic-mod-start\n\t\t\tGame citadel/glutenic_mod\n\t\t\t// glutenic-mod-end\n\t\t\tGame\t\t\t\tcitadel\n",
        );
        assert_eq!(render_stripped(&half).unwrap(), VANILLA);
    }

    #[test]
    fn missing_or_single_line_block_is_an_error() {
        assert!(matches!(
            render_patch("\"GameInfo\"\n{\n\tgame \"citadel\"\n}\n"),
            Err(GameInfoError::InvalidFormat(_))
        ));
        let single = "\"GameInfo\" {\n FileSystem { SearchPaths { Game citadel } }\n}\n";
        assert!(matches!(
            render_patch(single),
            Err(GameInfoError::InvalidFormat(_))
        ));
        assert!(matches!(
            render_stripped(single),
            Err(GameInfoError::InvalidFormat(_))
        ));
    }

    #[test]
    fn comments_cannot_be_mistaken_for_entries() {
        assert_eq!(first_token("\t\t// Game citadel/glutenic_mod"), None);
        assert!(!is_owned_entry("\t\t// Game citadel/glutenic_mod"));
        assert!(is_owned_entry(
            "\t\t\tGame\t\tcitadel/glutenic_mod\t// ours"
        ));
        assert!(!is_owned_entry("\t\t\tGame\t\tcitadel/addons"));
        assert!(!is_owned_entry("\t\t\tGame_Language\t\tcitadel_*LANGUAGE*"));
        let commented = VANILLA.replace(
            "\t\t\tGame\t\t\t\tcitadel\n",
            "\t\t\t// Game citadel/glutenic_mod\n\t\t\tGame\t\t\t\tcitadel\n",
        );
        let out = render_patch(&commented).unwrap();
        assert_eq!(out.matches("// Game citadel/glutenic_mod").count(), 1);
        assert_eq!(
            out.matches("\t\t\tGame                citadel/glutenic_mod")
                .count(),
            1
        );
        assert_eq!(render_stripped(&out).unwrap(), commented);
    }

    #[test]
    fn disk_patch_and_restore_roundtrip_with_backup() {
        let temp = tempfile::tempdir().unwrap();
        let game = temp.path().join("game");
        let citadel = game.join("citadel");
        fs::create_dir_all(&citadel).unwrap();
        let gameinfo = citadel.join("gameinfo.gi");
        fs::write(&gameinfo, VANILLA).unwrap();
        let modpack = modpack_path(&game);
        fs::create_dir_all(modpack.parent().unwrap()).unwrap();
        fs::write(&modpack, b"old-vpk").unwrap();
        let stale_vpk_temp = modpack.with_file_name(crate::modpack::TEMP_NAME);
        fs::write(&stale_vpk_temp, b"half-written").unwrap();

        assert_eq!(patch_gameinfo(&game).unwrap(), PatchOutcome::Patched);
        assert_eq!(
            fs::read_to_string(&gameinfo).unwrap(),
            render_patch(VANILLA).unwrap()
        );
        let backup = citadel.join(BACKUP_NAME);
        assert_eq!(fs::read_to_string(&backup).unwrap(), VANILLA);
        assert!(!citadel.join(TEMP_NAME).exists());

        // Second patch is a no-op and leaves the original backup untouched.
        fs::write(&backup, "sentinel-backup").unwrap();
        assert_eq!(patch_gameinfo(&game).unwrap(), PatchOutcome::Unchanged);
        assert_eq!(fs::read_to_string(&backup).unwrap(), "sentinel-backup");

        let restored = restore_vanilla(&game).unwrap();
        assert_eq!(
            restored,
            RestoreOutcome {
                gameinfo_changed: true,
                modpack_removed: true
            }
        );
        assert_eq!(fs::read_to_string(&gameinfo).unwrap(), VANILLA);
        assert!(!modpack.exists());
        assert!(!modpack.parent().unwrap().exists());
        assert!(!backup.exists());
        assert!(!citadel.join(TEMP_NAME).exists());

        let again = restore_vanilla(&game).unwrap();
        assert!(again.is_noop());
        assert_eq!(fs::read_to_string(&gameinfo).unwrap(), VANILLA);
    }

    #[test]
    fn missing_gameinfo_reports_missing() {
        let temp = tempfile::tempdir().unwrap();
        let game = temp.path().join("game");
        fs::create_dir_all(game.join("citadel")).unwrap();
        assert!(matches!(
            patch_gameinfo(&game),
            Err(GameInfoError::Missing(_))
        ));
        assert!(matches!(
            restore_vanilla(&game),
            Err(GameInfoError::Missing(_))
        ));
    }
}
