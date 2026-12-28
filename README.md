<img src="assets/icon.svg" width="64" height="64" alt="">

# Glutenic

Custom Deadlock matches: Street Brawl with item variants, Lootboxes, Total Mayhem, Battle Royale, Free For All and more. The server is a [Deadworks](https://deadworks.net) plugin. Players join with the Glutenic Launcher and a `GLTN-` invite.

Free software under the [AGPL-3.0](LICENSE) with [exceptions and notices](NOTICE.md). Not affiliated with Valve. No game files are included.

<a href="https://0rwx.com/"><picture><source media="(prefers-color-scheme: dark)" srcset="assets/ai-w-dark.svg"><img src="assets/ai-w-light.svg" width="64" height="64" alt="AI:W"></picture></a>

Made in [AI:W](https://0rwx.com/) collaboration: AI has read and write access to this project.

- **Play:** get the launcher from the releases page, paste the invite and click **Launch & Join**.
- **Host on Windows:** see [below](#host-on-windows). Not tested on a real Windows PC yet.
- **Host on Linux or develop:** see [below](#host-on-linux).

Compatibility pins live in [compat.json](compat.json): Deadlock build 6965, the Deadworks v0.6.10 release image digest, bootstrap v9, OpenTunnel commit and launcher version. The server and SDK use the same release image.

**Christmas Broker** defaults on. Admins can toggle it with the sidebar or `/christmas` before starting. Valve controls offers, stock and mode restrictions. Broker grants retain their native flags regardless of team variant.

## Host on Windows

The server runs from its own folder next to your game. Setup links the large game files instead of
copying them, so the folder needs about 1.5 GB. Your own Deadlock is only read, never changed.

1. Create a folder for the server on the same drive as Deadlock, but outside your Steam library,
   for example `C:\GlutenicServer`. The drive must use NTFS, which is normal on Windows.
2. Unpack [Deadworks v0.6.10](https://github.com/Deadworks-net/deadworks/releases/tag/v0.6.10)
   into it. Use exactly this version.
3. Unpack `glutenic-server-windows-x86_64.zip` into it.
4. Install the [.NET 10 Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0).
   Deadworks needs it and does not include it.
5. Open a terminal in the server folder and set it up with the path of your game. To find it, use
   **Manage > Browse local files** in Steam.

   ```
   .\glutenic-host.exe setup --server . --game "C:\Program Files (x86)\Steam\steamapps\common\Deadlock"
   ```

   Mods and personal settings stay out of the server, which gets its own `gameinfo.gi`. If mods
   changed yours, setup downloads the original. Do not edit `.vpk` files in the server folder,
   because they are the same files as in your game.

6. Start the server:

   ```
   $env:STREET_BRAWL = "1"
   .\glutenic-host.exe run --server . -- -dedicated -console -dev -insecure -allow_no_lobby_connect -usercon +hostname "My server" +map dl_midtown
   ```

7. When the map has loaded, type `dw_invite` in the server console. Send the `GLTN-` invite to
   your friends. They need the Glutenic Launcher.

Players connect through Steam's network and OpenTunnel, so you do not open a port.

- **Admins:** without a connected admin, the player who joined first starts and ends matches. To
  change settings, give yourself the permission `brawl.variants.configure` in
  `game\bin\win64\configs\permissions`.
- **Password:** add `+sv_password <password>`. The launcher asks players for it.
- **Keep** `game\bin\win64\configs\opentunnel`. It holds the keys of your invite.
- **After a game update,** wait for a Glutenic release for that build. Stop the server and run setup
  again. Until then the server does not start.
- If you change Glutenic, you must offer players your source code. See [NOTICE.md](NOTICE.md).

## Host on Linux

Our host runs Deadworks under Wine in rootless Podman. Install mise, Podman, Python 3, curl, Node and Rust with `cargo-xwin`, then:

```sh
mise trust
mise install
mise run game                 # link the Deadlock from your Steam library (after each game update)
mise run opentunnel           # build opentunnel.exe (once)
mise run check                # C#, Rust, Python, client script and repo gates
mise run brawl                # build + check + deploy + start Street Brawl with team variants
mise run status               # health check
mise run join                 # print the invite
```

`mise run game` copies nothing. It links the files that Steam lists for the installed build into `.local/game`, so mods and personal settings stay out, and writes a separate, original `gameinfo.gi`. The server mounts your Steam folder read-only and cannot change it. To allow this without relabeling your game, its container runs without an SELinux label. Stop the server before Steam updates Deadlock. After an update it refuses to start until you run `mise run game` again. Set `DEADLOCK_DIR` to the Steam `Deadlock` directory for another library. Treat `.local/` as generated/runtime state; it is ignored by git and preserved across rebuilds.

Players connect over Steam's relay network, so no port needs forwarding. Run `mise run stop` before restarting. `mise run deploy` is refused unless the server is stopped, or has 0 humans, 0 bots and is hibernating.

The invite stays the same after a restart, as long as `.local/configs/opentunnel` exists. Anyone who has it can join. To require a password, write one to `.local/password` and restart; the launcher asks players for it.

### Enable Harbor

The 4v4 community map Harbor is off by default, because every player must then download about 680 MB from GameBanana. The launcher does this in the background while they play other maps. Only when the match is set to Harbor must they wait for it before joining. To enable it, install the map on the server (`mise run stage-harbor --download` on Linux) and start the server with the environment variable `GLUTENIC_MAPS=dl_harbor`, for example `GLUTENIC_MAPS=dl_harbor mise run brawl`, or `$env:GLUTENIC_MAPS = "dl_harbor"` before `glutenic-host.exe run` on Windows.

### Change the plugin during a match

Edit files in `src/`, then run `mise run hot-reload`. It runs the C# tests and swaps the plugin while the match keeps running. Teams, settings, Mayhem overrides, open lobby panels, item variants, crowd control protection, Lootbox offers, Battle Royale eliminations and Free For All scores carry over; the map, heroes, items and souls stay in the engine. If the new plugin fails to load, the previous one goes back automatically.

- The running plugin must already support this. Install the first supporting version with `mise run stop` and `mise run brawl`.
- The command refuses while a map loads or a match is starting. Retry a few seconds later.
- It also refuses during a match if `HotReload.Schema` changed. Deploy that version on an empty server.
- Changes to item data (`CorruptedContent.cs`), `scripts/lootbox_shop.js` or maps still need a restart.
- A snapshot lives only in server memory, so it does not survive a server restart or crash.

## Joining with the launcher

```sh
mise run release              # Linux launcher
mise run launcher-windows     # Windows launcher (not tested on Windows yet)
mise run launcher-test        # rustfmt + clippy + cargo test
```

One launcher works with every server. It downloads the server's recipe, a list of changes to game data, applies it to the player's own game files, installs the result under `citadel/glutenic_mod` and starts Deadlock through Steam. It asks before it trusts a new server. See the [launcher README](launcher/README.md). No real client has joined this way yet.

The installed pack also loads when Deadlock is started from Steam. **Restore Vanilla** removes it.

If Deadlock is already open, paste the invite and wait for **Reconnect ready**, then click **Play → Reconnect Glutenic** in Deadlock. The same tile rejoins after leaving a server. If the server has a password, enter it and click **Launch & Join** to update the tile. If the launcher requests a restart, close Deadlock first. The launcher checks files on disk and cannot tell what the game has loaded.

The address and password are stored in `citadel/cfg/glutenic_reconnect.cfg`. Keep this file private. **Restore Vanilla** removes it.

## Street Brawl rules and safety

- Keep `citadel_gamemode_streetbrawl_enabled` **false**. Enabling that replicated ConVar crashed both server startup and remote clients on build 6913. It has not been retested on the pinned build. The plugin selects Street Brawl through `CCitadelGameRules.m_eGameMode` when entering `WaitingForPlayersToJoin`.
- Street Brawl VData overrides must load from the startup VPK (`citadel/glutenic_mod` via `gameinfo.gi`). Runtime FastDL/addonroot mounts happen after VData indexing and do not override abilities/generic data.
- The lobby holds clients in `PreGameWait`, exposes server-driven Custom Match UI plus chat commands, uses Deadlock's native hero selector (hiding the custom panel first and reopening it after the pick), and allows duplicate heroes via `citadel_allow_duplicate_heroes=true`.
- Only the lobby host can start, end, swap, shuffle or randomize a match. Hosts are the connected admins, who have the permission `brawl.match.control` or `brawl.variants.configure`. Without one, it is the player who joined first, until they hand the role over with `/host <player name or #slot>`. Settings always need an admin.
- Lootboxes mode (Normal rules) replaces the shop contents with tier-priced boxes. Admins configure it with `/lootboxes` or the lobby controls. The server reads item names and descriptions from its own game files at startup. Open the shop with the usual key. For an imbue, choose a compatible ability or use `/lootbox take <1-4>`. Press Esc or Close to leave without buying. Reopen the shop to resume a pending draw, including after reconnecting.
- Admins can keep match settings across server restarts with `/preset <save|load|delete> <name>` and `/preset list`. The file is `configs/glutenic-presets.json`; it contains no players and nothing loads automatically.
- Battle Royale (Midtown, 2 to 12 players) starts with `/mode royale` or the lobby button. Everyone fights alone, including players on the same lobby side, which only decides the base they start in. The last survivor wins. A player who dies or disconnects is out, and nobody can join late. Whoever breaks a Tough Crate gets a random ordinary item, and everyone can use every shop. There are no troopers, Guardians, Walkers, Patrons or mid-boss, and no shrinking circle.
- Free For All (Midtown, up to 12 players) starts with `/mode ffa`, `/ffa <kill limit>` (1 to 99, default 15), or the lobby button. Everyone fights alone, including players on the same lobby side; each player gets their own team, so guns ignore their shooter and melee and abilities hit every other player. The first to reach the kill limit wins. After dying, a player respawns at the street shop farthest from living enemies. There are no troopers or objectives, and every shop sells to everyone. Players can join late as spectators with `/amber <hero>` or `/sapphire <hero>`. `/ffa` during a match shows the scores. Free For All works with Lootboxes and Total Mayhem, cannot be combined with Battle Royale, and uses Midtown only.
- Corrupted/Enhanced flags are applied through `DraftVariants` and the network-state-changing accessor. Synthetic Corrupted variants for T1/T2/T5 are server-side content work-in-progress; client tooltip/effect verification still needs real-client playtesting.
- The native draft-option panel only renders the Enhanced indicator, not the corrupted icon frame. The client bootstrap registers a layout-less `sb_draft_variants` panel; the server sends each player's team variant there and the bootstrap overlays the native corrupted item frame on main and bonus draft icons for Corrupted teams.

## Playtest checklist

1. On host: `mise run brawl`, then `mise run status`. Confirm that it shows the expected humans and bots and the map `dl_midtown`.
2. Share the launcher and the `mise run join` invite.
3. In the launcher: paste invite → Trust & Continue → Launch & Join. Confirm the lobby UI opens, team/hero changes persist, and **Change Hero** opens Deadlock's native selector and returns to the lobby after a pick.
4. Check Alt+Tab, reconnect during lobby and during a live match, `/end` → rematch reset, round 2 drafts, rerolls/bonus items, and one player per team before widening item edits.
5. Compare server logs against each client's main/bonus cards, inventory, imbuements and actual effects. Keep `citadel_gamemode_streetbrawl_enabled=false` and use `mise run check` before every deploy.

Useful commands:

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
mise run test-free-for-all     # Free For All teams, combat, respawns, scores and win
mise run deploy                # check + plugin copy; refused while the server is in use
mise run console dw_plugin list
mise run console citadel_gamemode_streetbrawl_enabled
mise run stop
```

## Current limitations

- Live client verification is still required for native hero selection, Alt+Tab, reconnect continuity and full rematch state. Check that the replacement shop appears immediately, Esc and Close release the cursor before any purchase, imbue buttons work and pending offers survive reconnect. Automated tests cover lobby and lootbox state, UI messages, client script dispatch, invite examples and launch/restore flows; `mise run test-lootboxes` covers the offline engine hooks.
- Battle Royale has only been tested offline with bots. With real clients, check that your own bullets, tracers and hit markers look right, that others look like enemies, that shops open, breaking a crate by heavy melee, the item it gives, and what eliminated players and the winner see. `mise run test-battle-royale` covers the server side: every pair can hurt each other with guns, abilities and melee.
- Free For All has only been tested offline with bots. With real clients, check that your own bullets, tracers and hit markers look right, that other players look like enemies, that respawning at a street shop and late joining with a hero work, that reconnecting keeps your side and score, that Mayhem and Lootboxes work together with it, and what the winner sees when the match returns to the lobby. `mise run test-free-for-all` covers the server side: teams, guns, abilities and melee between players, late join, Lootboxes, kills, respawns, hot reload and the win.
- Launcher updates work only in release builds. There is no release yet, so the update has not run against GitHub or on Windows.
- No game files, credentials, `.local/` state or generated caches belong in git.
