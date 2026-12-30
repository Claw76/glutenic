# License and notices

Glutenic. Copyright (C) 2026 Claw76 and contributors.

This program is free software: you can redistribute it and/or modify it under the terms of
version 3 of the GNU Affero General Public License, as published by the Free Software
Foundation, with the additional permission below. It comes without any warranty. See
[LICENSE](LICENSE).

If you run a modified version for others, you must offer them its source code. The `/source`
command does this. Release builds link to their commit. For your own build, publish the source
and set `GLUTENIC_SOURCE_URL` to its address when you run `dotnet build`.

## Additional permission under section 7

If you modify this program, or any covered work, by linking or combining it with Deadlock,
Steam, the Steamworks SDK or other software from Valve that Deadlock needs (or a modified
version of those), the licensors of this program grant you additional permission to convey the
resulting work. You do not have to provide the source code of Valve's software.

## Parts under other licenses

| Part | License |
| --- | --- |
| JavaScript in [server/plugin](server/plugin) (`*.js`) and the code that [client_files.py](scripts/client_files.py) inserts, which becomes part of the Deadworks client scripts, and the scripts built from them | [GPL-3.0](third_party/deadworks/client-bootstrap-LICENSE.txt) |
| Patches in [third_party/opentunnel](third_party/opentunnel) | [MIT](third_party/opentunnel/LICENSE) |

Used from others:

- [Deadworks](https://github.com/Deadworks-net/deadworks): [MIT](third_party/deadworks/LICENSE).
  Its client scripts `dw_bootstrap.js` and `dw_addon.js` are GPL-3.0. The server plugin contains
  its compiled client scripts and images. Their source is `client-bootstrap` in the Deadworks
  repository, at the `deadworks_commit` in [compat.json](compat.json). `mise run client-files`
  compiles them.
- [OpenTunnel](https://github.com/anomalyco/opentunnel): [MIT](third_party/opentunnel/LICENSE).
- [ZstdSharp](https://github.com/oleg-st/ZstdSharp): [MIT](third_party/zstdsharp/LICENSE),
  ported from Zstandard ([BSD](third_party/zstdsharp/LICENSE-zstd)).
- [AI:W logo](https://github.com/NamtaoProductions/0rwx.com) from 0rwx: CC0.
- Rust crates in the launcher and OpenTunnel, and the .NET runtime in `glutenic-host.exe`. Every
  release has their licenses in `THIRD-PARTY-NOTICES.txt`.

The map `dl_harbor` is not part of this project. Players and hosts download it from its
[GameBanana page](https://gamebanana.com/mods/719980).

## Valve

This project is not affiliated with, endorsed by or supported by Valve. Deadlock and Steam are
trademarks of Valve Corporation. This repository and its releases contain none of Valve's files.
Servers and launchers work on the Deadlock installation that is already on the computer.
