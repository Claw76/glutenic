# Develop Glutenic

Set up a Linux server first, as described in [HOSTING.md](HOSTING.md#host-on-linux). Run
`mise run check` before every commit.

Compatibility pins live in [compat.json](compat.json): Deadlock build 6965, the Deadworks v0.6.11 release image digest, the Deadworks commit and compiler image for the client files, OpenTunnel commit and launcher version. The server and SDK use the same release image.

The build compiles the Deadworks client scripts and images itself with Podman, in [client_files.py](scripts/client_files.py). The first build downloads a 2 GB image with Valve's ResourceCompiler ([s2tool](https://github.com/fathonyfath/s2tool)); later builds reuse `.local/client-build`. When you raise `deadworks_version`, set `deadworks_commit` to the commit of that release and review the script hooks. The build fails if a hook no longer fits.

## Folders

| Folder | Content |
| --- | --- |
| `server/plugin/` | The Deadworks plugin. `Lobby/`, `Match/` and `Join/` are the core, `Modes/` has one folder per mode. A `.js` file next to the C# code runs in the player's game. |
| `server/content/` | Library that builds the recipe of game data changes, for the plugin and `glutenic-host` |
| `server/host/` | `glutenic-host`, which builds the content and starts a Windows server |
| `server/config/` | Deadworks and game settings. All files here are copied to the Linux server. |
| `server/tests/` | C# tests that do not need the game |
| `server/engine-tests/` | Tests in a real, isolated Deadlock server, and their probe plugins |
| `launcher/` | The players' launcher, in Rust |
| `shared/fixtures/` | Test data that the C# and Rust code must both agree on |
| `scripts/` | Build, release and Linux server scripts, with their tests. `scripts/host` runs the Linux server and is not `server/host/`. |

## Commands

```sh
mise run status
mise run join
mise run test                  # C# variant + lobby state/UI tests
mise run check                 # full pre-deploy gate (also required by deploy)
mise run release               # Linux launcher
mise run launcher              # debug launcher with Rune headless tooling
mise run launcher-windows      # cross-compile Windows launcher (not runtime-tested here)
mise run hot-reload            # C# tests + plugin swap that keeps the running match
mise run check-updates         # compare the pins with the newest Deadlock and Deadworks
mise run test-hot-reload       # the same swap against bot matches in isolated servers
mise run test-warmup           # lobby, warmup, match start, takeover, late join and /ff
mise run test-free-for-all     # Free For All teams, combat, respawns, scores and win
mise run deploy                # check + plugin copy; refused while the server is in use
mise run console dw_plugin list
mise run console citadel_gamemode_streetbrawl_enabled
mise run stop
```

## Build the launcher

```sh
mise run release              # Linux launcher
mise run launcher-windows     # Windows launcher (not tested on Windows yet)
mise run launcher-test        # rustfmt + clippy + cargo test
mise run icons                # render the icons from assets/*.svg (needs ImageMagick)
```

See the [launcher README](launcher/README.md).

## Change the plugin during a match

Edit files in `server/plugin/`, then run `mise run hot-reload`. It runs the C# tests and swaps the plugin while the match keeps running. Teams, settings, Mayhem overrides, open lobby panels, item variants, crowd control protection, Lootbox offers, Battle Royale eliminations and Free For All scores carry over; the map, heroes, items and souls stay in the engine. If the new plugin fails to load, the previous one goes back automatically.

- The running plugin must already support this. Install the first supporting version with `mise run stop` and `mise run brawl`.
- The command refuses while a map loads or a match is starting. Retry a few seconds later.
- It also refuses during a match if `HotReload.Schema` changed. Deploy that version on an empty server.
- Changes to item data (`CorruptedContent.cs`), the client scripts (`*.js`) or maps still need a restart.
- A snapshot lives only in server memory, so it does not survive a server restart or crash.

## Rules and safety

- Keep `citadel_gamemode_streetbrawl_enabled` **false**. Enabling that replicated ConVar crashed both server startup and remote clients on build 6913. It has not been retested on the pinned build. The plugin selects Street Brawl through `CCitadelGameRules.m_eGameMode` when entering `WaitingForPlayersToJoin`.
- Street Brawl VData overrides must load from the startup VPK (`citadel/glutenic_mod` via `gameinfo.gi`). Runtime FastDL/addonroot mounts happen after VData indexing and do not override abilities/generic data.
- The lobby holds clients in `PreGameWait`, exposes server-driven Custom Match UI plus chat commands, uses Deadlock's native hero selector (hiding the custom panel first and reopening it after the pick), and allows duplicate heroes via `citadel_allow_duplicate_heroes=true`.
- Corrupted/Enhanced flags are applied through `DraftVariants` and the network-state-changing accessor. Synthetic Corrupted variants for T1/T2/T5 are server-side content work-in-progress; client tooltip/effect verification still needs real-client playtesting.
- The native draft-option panel only renders the Enhanced indicator, not the corrupted icon frame. The client bootstrap registers a layout-less `sb_draft_variants` panel; the server sends each player's team variant there and the bootstrap overlays the native corrupted item frame on main and bonus draft icons for Corrupted teams.

## Playtest checklist

1. On host: `mise run brawl`, then `mise run status`. Confirm that it shows the expected humans and bots and the map `dl_midtown`.
2. Share the launcher and the `mise run join` invite.
3. In the launcher: paste invite → Trust & Continue → Launch & Join. Confirm the lobby UI opens, team/hero changes persist, and **Change Hero** opens Deadlock's native selector and returns to the lobby after a pick.
4. Check Alt+Tab, reconnect during lobby and during a live match, `/end` → rematch reset, round 2 drafts, rerolls/bonus items, and one player per team before widening item edits.
5. Compare server logs against each client's main/bonus cards, inventory, imbuements and actual effects. Keep `citadel_gamemode_streetbrawl_enabled=false` and use `mise run check` before every deploy.

## Current limitations

- Live client verification is still required for native hero selection, Alt+Tab, reconnect continuity and full rematch state. Check that the replacement shop appears immediately, Esc and Close release the cursor before any purchase, imbue buttons work and pending offers survive reconnect. Automated tests cover lobby and lootbox state, UI messages, client script dispatch, invite examples and launch/restore flows; `mise run test-lootboxes` covers the offline engine hooks.
- Battle Royale has only been tested offline with bots. With real clients, check that your own bullets, tracers and hit markers look right, that others look like enemies, that shops open, breaking a crate by heavy melee, the item it gives, and what eliminated players and the winner see. `mise run test-battle-royale` covers the server side: every pair can hurt each other with guns, abilities and melee.
- Free For All has only been tested offline with bots. With real clients, check that your own bullets, tracers and hit markers look right, that other players look like enemies, that respawning at a street shop and late joining with a hero work, that reconnecting keeps your side and score, that Mayhem and Lootboxes work together with it, and what the winner sees when the match returns to the lobby. `mise run test-free-for-all` covers the server side: teams, guns, abilities and melee between players, late join, Lootboxes, kills, respawns, hot reload and the win.
- Warmup, takeover and `/ff` have not been played with real clients yet. `mise run test-warmup` covers the server side with bots. With real clients, check that Deadlock's hero picker works during the warmup, that the shop opens anywhere, how the status line and the countdown bar look, that everyone returns to their team after the reload, and that someone who reconnects within 3 minutes, also in another slot, gets their hero back.
- Launcher updates work only in release builds. An update has not run against GitHub or on Windows yet.
- No game files, credentials, `.local/` state or generated caches belong in git.
