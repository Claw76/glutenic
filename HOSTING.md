# Host a server

Players need only the Glutenic Launcher and your `GLTN-` invite. You can host on
[Windows](#host-on-windows) or [Linux](#host-on-linux).

## Host on Windows

Not tested on a real Windows PC yet.

The server runs from its own folder next to your game. Setup links the large game files instead of
copying them, so the folder needs about 1.5 GB. Your own Deadlock is only read, never changed.

1. Create a folder for the server on the same drive as Deadlock, but outside your Steam library,
   for example `C:\GlutenicServer`. The drive must use NTFS, which is normal on Windows.
2. Unpack [Deadworks v0.6.11](https://github.com/Deadworks-net/deadworks/releases/tag/v0.6.11)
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

## Run a match

- Only the lobby host can start, end, swap, shuffle or randomize a match. Hosts are the connected admins, who have the permission `brawl.match.control` or `brawl.variants.configure`. Without one, it is the player who joined first, until they hand the role over with `/host <player name or #slot>`. Settings always need an admin.
- **Warmup:** players with a team and a hero can fight on the map while the others still choose. Warmup uses Normal rules, with 50,000 souls, 3-second respawns, a shop that works anywhere, and no troopers or objectives. `/lobby` shows and hides the lobby. Admins can turn warmup off with `/warmup` or in the lobby.
- **Start:** after a warmup, or with another map or mode, `/start` reloads the map first. The match then starts when everyone is back, or after 90 seconds without those who are still missing. A second `/start` does not wait. With Normal rules, everyone begins with the starting souls and no items.
- **Leaving:** a player's place is kept for 3 minutes. After that, a spectator can take over their hero, with its souls and items, by typing `/amber` or `/sapphire` without a hero. Until somebody does, the player can still come back to it. In Free For All the place opens for a new hero instead. A match without players ends after 3 minutes.
- **Joining late:** spectators join with `/amber <hero>` or `/sapphire <hero>`. With Normal rules they get enough souls to reach their team's average.
- **Giving up:** `/ff` starts a vote. The match ends when more than half of the team's connected players agree within a minute. It does not work in Battle Royale and Free For All.
- Admins can keep match settings across server restarts with `/preset <save|load|delete> <name>` and `/preset list`. The file is `configs/glutenic-presets.json`; it contains no players and nothing loads automatically.
- Lootboxes mode (Normal rules) replaces the shop contents with tier-priced boxes. Admins configure it with `/lootboxes` or the lobby controls. The server reads item names and descriptions from its own game files at startup. Open the shop with the usual key. For an imbue, choose a compatible ability or use `/lootbox take <1-4>`. Press Esc or Close to leave without buying. Reopen the shop to resume a pending draw, including after reconnecting.
- Battle Royale (Midtown, 2 to 12 players) starts with `/mode royale` or the lobby button. Everyone fights alone, including players on the same lobby side, which only decides the base they start in. The last survivor wins. A player who dies or disconnects is out, and nobody can join late. Whoever breaks a Tough Crate gets a random ordinary item, and everyone can use every shop. There are no troopers, Guardians, Walkers, Patrons or mid-boss, and no shrinking circle.
- Free For All (Midtown, up to 12 players) starts with `/mode ffa`, `/ffa <kill limit>` (1 to 99, default 15), or the lobby button. Everyone fights alone, including players on the same lobby side; each player gets their own team, so guns ignore their shooter and melee and abilities hit every other player. The first to reach the kill limit wins. After dying, a player respawns at the street shop farthest from living enemies. There are no troopers or objectives, and every shop sells to everyone. Players can join late as spectators with `/amber <hero>` or `/sapphire <hero>`. `/ffa` during a match shows the scores. Free For All works with Lootboxes and Total Mayhem, cannot be combined with Battle Royale, and uses Midtown only.

**Christmas Broker** defaults on. Admins can toggle it with the sidebar or `/christmas` before starting. Valve controls offers, stock and mode restrictions. Broker grants retain their native flags regardless of team variant.

## Enable Harbor

The 4v4 community map Harbor is off by default, because every player must then download about 680 MB from GameBanana. The launcher does this in the background while they play other maps. Only when the match is set to Harbor must they wait for it before joining. To enable it, install the map on the server (`mise run stage-harbor --download` on Linux) and start the server with the environment variable `GLUTENIC_MAPS=dl_harbor`, for example `GLUTENIC_MAPS=dl_harbor mise run brawl`, or `$env:GLUTENIC_MAPS = "dl_harbor"` before `glutenic-host.exe run` on Windows.

## How players join

One launcher works with every server. It downloads the server's recipe, a list of changes to game data, applies it to the player's own game files, installs the result under `citadel/glutenic_mod` and starts Deadlock through Steam. It asks before it trusts a new server. See the [launcher README](launcher/README.md). No real client has joined this way yet.

The installed pack also loads when Deadlock is started from Steam. **Restore Vanilla** removes it.

If Deadlock is already open, paste the invite and wait for **Reconnect ready**, then click **Play → Reconnect Glutenic** in Deadlock. The same tile rejoins after leaving a server. If the server has a password, enter it and click **Launch & Join** to update the tile. If the launcher requests a restart, close Deadlock first. The launcher checks files on disk and cannot tell what the game has loaded.

The address and password are stored in `citadel/cfg/glutenic_reconnect.cfg`. Keep this file private. **Restore Vanilla** removes it.
