#!/usr/bin/env bash
# Create the two keys that sign launcher updates and add their public halves to the launcher.
# The private halves stay in the folder given here, outside the repository.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
folder=${1:-$HOME/glutenic-release-keys}
keys=$root/launcher/release-keys.txt
case "$(realpath -m "$folder")/" in
  "$root"/*) echo "Keep the private keys outside the repository." >&2; exit 1 ;;
esac
if grep -qv '^#' "$keys"; then
  echo "launcher/release-keys.txt already has keys. Released launchers trust only those." >&2
  exit 1
fi
umask 077
mkdir -p "$folder"
for name in release backup; do
  if [[ -s $folder/$name.key && -s $folder/$name.pub ]]; then
    echo "Using the existing $folder/$name.key"
    continue
  fi
  echo "Choose a password for the $name key:"
  minisign -G -p "$folder/$name.pub" -s "$folder/$name.key"
done
sed -n 2p "$folder/release.pub" >> "$keys"
sed -n 2p "$folder/backup.pub" >> "$keys"
cat <<TEXT

Added both public keys to launcher/release-keys.txt. Commit that file.
1. Store $folder/release.key and its password as the secrets
   MINISIGN_KEY and MINISIGN_PASSWORD of the GitHub environment "release".
2. Move $folder/backup.key to a disk that is not connected to a computer.
   Without it, losing the release key would end all updates.
TEXT
