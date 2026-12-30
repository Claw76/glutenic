# Glutenic Launcher

A tiny, single-window desktop launcher for modded Deadlock servers, built in Rust with
[anomalyco Rune](https://github.com/anomalyco/rune) (pinned rev
`5de132dcdcbfde5220b676dc88312c1f6c92bc75`). It builds one
self-contained executable for Linux and Windows, with no webview and no app-bundled runtime assets beside it (system graphics/Wayland libraries are noted below).

## What it does

- **Invite code** — paste a `GLTN-...` code or `glutenic://join/GLTN-...` link (or use **Paste**).
  The launcher asks the server for its content over HTTPS, asks you to trust a new server, and
  builds the pack from the server's recipe and your own game files. Changing the code or folder
  discards the pack. Use **Retry download** after an error.
- **Recent servers** — while the invite field is empty, the last five servers that **Launch & Join**
  succeeded for are listed, newest first. Choosing one fills in its invite and does the same as
  pasting it, with the same trust, download, password and update checks. Nothing is contacted or
  selected before that. **Forget** removes a server from the list and the trust in it. Only each
  server's ID, name and last use are saved (`recent_servers`), never a password or a Steam address.
- **Deadlock Folder** — auto-detected from Steam on startup, with a **Change** button that opens a
  folder picker. A valid manual selection is saved as a Rune app preference (`deadlock_game_dir`).
  The launcher accepts the `game` directory, its parent Deadlock directory, or the `citadel` directory.
- **Launch & Join** — asks the server for its current address, installs the pack as
  `citadel/glutenic_mod/pak01_dir.vpk` (skipped when it is already there), patches `gameinfo.gi`, and
  launches Deadlock through Steam with `+connect <address>` and, if the server has one,
  `+password <password>`. The button stays dimmed until the pack is ready.
- **Update** — release builds look for a newer signed release at startup and show this button. It
  replaces the launcher and restarts it.
- **Restore Vanilla** — removes only the launcher's block from `gameinfo.gi`, deletes its backup/temp
  files, and removes `citadel/glutenic_mod/pak01_dir.vpk` (and the folder when empty).

## Build and test

Requires Rust `1.100.1` with `rustfmt` and `clippy` (`rust-toolchain.toml` pins it; `mise install`
works from the repository root).

```sh
# Linux debug build with Rune's headless CLI/--snap tooling (the repo's `mise run launcher`
# also passes `--features tooling`; the feature is optional because release ships without it)
cd launcher
cargo build --features tooling

# Release single binary
cargo build --release

# Checks
cargo fmt --all -- --check
cargo clippy --all-targets --all-features -- -D warnings
cargo test --all-features
```

From the repository root: `mise run launcher`, `mise run release`,
`mise run launcher-test`.

### Windows

Use the MSVC toolchain (`x86_64-pc-windows-msvc`, rustup's default on Windows; Rune's README also
covers the GNU toolchain's MinGW `dlltool` requirement). `winreg` is compiled only on Windows; the
launcher reads `HKCU\Software\Valve\Steam\SteamPath` and falls back to
`HKLM\SOFTWARE\WOW6432Node\Valve\Steam\InstallPath` / `HKLM\SOFTWARE\Valve\Steam\InstallPath`.
Release builds use `windows_subsystem = "windows"` (no console window). Cross-checked from Linux
with `cargo check --target x86_64-pc-windows-msvc --all-targets` and the same Clippy gate; the
Windows binary itself has not been run-tested on this machine.

### Linux runtime libraries

Rune loads `libxkbcommon.so.0` and `libwayland-client.so.0` at runtime via `dlopen`. On Arch:
`libxkbcommon wayland`; Debian/Ubuntu: `libxkbcommon0 libwayland-client0` (plus
`libxkbcommon-x11-0` and `mesa-vulkan-drivers` for X11/software Vulkan). The `x11` feature is
enabled so X11 and XWayland work; `cpu-boot` gives a software fallback when Vulkan is unavailable.

## Headless previews

Builds with `--features tooling` accept Rune's headless CLI (`mise run launcher` enables it):

```sh
target/debug/glutenic-launcher --snap preview.png --scene preview
target/debug/glutenic-launcher --snap invalid.png --scene invalid
target/debug/glutenic-launcher --snap trust.png --scene trust
target/debug/glutenic-launcher --snap password.png --scene password
RUNE_PREFS_DIR=/tmp/glutenic-prefs target/debug/glutenic-launcher --realtime --snap live.png --at 1.0
```

Scenes: `preview` (ready to join), `later` (ready while a map downloads), `trust`, `password`, `download`, `invalid` (typo in the code),
`empty`, `update` (new version available), `worst` (long server name and folder path), and
`recent-one` and `recent-five` (saved servers, including the longest names). The scenes may detect the local Deadlock folder at scene setup; use a
fake `HOME`/Steam tree for hermetic snapshots or Join/Restore action-script tests.
For example, with a temp `HOME` whose `~/.steam/steam/steamapps/libraryfolders.vdf` points at a
temp Deadlock copy and a fake `steam` executable earlier on `PATH`, a script tapping `launch-join`
runs the full install/patch/launch flow without touching the real game.

## How detection and launching work

- **Steam libraries (Linux):** checks `~/.steam/steam`, `~/.local/share/Steam`,
  `~/.var/app/com.valvesoftware.Steam/data/Steam` (Flatpak), and
  `~/snap/steam/common/.local/share/Steam` (Snap). Parses `steamapps/libraryfolders.vdf` (modern
  `libraryfolders` with `path`/`apps`, legacy numeric entries, quoted escapes, comments, CRLF/BOM),
  prefers the library whose `apps` map lists `1422450`, then falls back to any library containing
  `steamapps/common/Deadlock/game/citadel` or `Project8Staging/game/citadel`.
- **Launch arguments:** `-applaunch 1422450 +connect <target>[ +password <token>]`, where `<target>`
  is the server's Steam address, `[A:1:account:instance]`.
  - Windows: `steam.exe -applaunch ...`
  - Linux native/Snap: `steam -applaunch ...`
  - Linux Flatpak: `flatpak run com.valvesoftware.Steam -applaunch ...`
  - If the launcher executable is missing, falls back to the Steam URL protocol:
    `steam://run/1422450//<percent-encoded options>` (Windows via `cmd /C start`, Linux via
    `xdg-open`).
- **`gameinfo.gi` safety:** inserts a marker block (`// glutenic-mod-start` /
  `// glutenic-mod-end`) above the first plain `Game` entry inside `FileSystem/SearchPaths`, with
  `Game citadel/glutenic_mod`. If no `Mod`/`Write` key exists yet, it adds `Mod citadel` and
  `Write citadel` anchors so vanilla write paths do not shift to the mod folder. It does not add DMM marker strings (`citadel/addons`, `// Deadlock Mod Manager`); it
  inserts only its own block inside the existing `SearchPaths` and preserves existing DMM/Deadworks
  blocks. It uses its own backup (`gameinfo.gi.glutenic.bak`) and temp
  (`gameinfo.gi.glutenic.tmp`) names, and strips only its own block/stray
  `Game citadel/glutenic_mod` lines on restore. Deadworks blocks and DMM blocks are preserved.
- **UI threading:** startup detection, folder validation/preference saving, Join, and Restore run
  on Rune tasks; the UI thread only builds views and receives results through `AppHandle::update`.
- **Closing while busy:** closing the window or quitting during a background task is deferred with
  `Finishing up, then closing…` in the status line, then the app exits automatically as soon as the
  task finishes (the quit gate is unit-tested; an OS session end is never blocked). File writes use
  temp-file + rename, the `gameinfo.gi` backup is staged the same way, and Restore also removes a
  stale VPK temp file left by an interrupted install. The VPK install and `gameinfo.gi` patch are
  separate atomic steps; a kill between them can leave the VPK installed without the patch until Join or
  Restore Vanilla runs again.

## Server recipes

`src/server.rs` downloads and caches a server's content, `src/recipe.rs` checks and applies the
recipe, and `src/kv3.rs`, `src/resource.rs` and `src/vpk.rs` read and
write Valve's formats. The C# versions are in `server/content/`; both must reach the hashes in
`shared/fixtures/recipe`. `mise run test-content` starts the game's server with a pack built here,
and `mise run test-join` builds one from a real invite.

## Notes and caveats

- Rune is pre-release and pinned to a dev revision. The crate enables only the features it uses
  (`full-runtime`, `text-edit`, `json` for prefs, `native-file-dialog`; plus `cpu-boot`,
  `embedded-fonts`, and `x11` on non-Windows targets); `--features tooling` adds release headless
  tooling, `accessibility`, and `embedded-fonts`.
- Windows release builds use system UI fonts and `opt-level = "z"` with `lto = "thin"` to stay
  compact without slow fat-LTO builds. No runtime assets are needed beside the executable.
- The **Change** folder picker uses Rune's native file dialog (`native-file-dialog`): Windows/macOS
  native or Linux XDG desktop portal over D-Bus. On a Linux session without a portal, the button
  reports the dialog error instead of falling back to a terminal prompt.
- The password is passed to Steam as a command-line argument, so it is
  visible in local process listings while launching (the same way a manual `+password` launch is).
- `Restore Vanilla` only removes Glutenic's own files/markers; it does not disable Deadworks, DMM,
  or other mods.
- The launcher has only been runtime-tested on Linux (including headless UI snapshots and a fake
  Steam end-to-end Join/Restore run). Windows is compile/Clippy-checked against
  `x86_64-pc-windows-msvc` but not executed here.
