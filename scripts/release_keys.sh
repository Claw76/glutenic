#!/usr/bin/env bash
# Create the two keys that sign launcher updates and add their public halves to the launcher.
# The private halves stay in the folder given here, outside the repository.
#   release_keys.sh [folder]             the first two keys
#   release_keys.sh --replace [folder]   new keys after a leak or a loss. The backup key signs that release.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
replace=false
if [[ ${1:-} == --replace ]]; then
  replace=true
  shift
fi
default=$HOME/glutenic-release-keys
$replace && default=$default-$(date +%F)
folder=${1:-$default}
keys=$root/launcher/release-keys.txt
case "$(realpath -m "$folder")/" in
  "$root"/*) echo "Keep the private keys outside the repository." >&2; exit 1 ;;
esac
has_keys() { grep -qv '^#' "$keys"; }
if ! $replace && has_keys; then
  echo "launcher/release-keys.txt already has keys. Released launchers trust only those." >&2
  echo "After a leak or a loss, use: mise run release-keys --replace" >&2
  exit 1
elif $replace && ! has_keys; then
  echo "launcher/release-keys.txt has no keys to replace." >&2
  exit 1
elif $replace && [[ -e $folder/release.key || -e $folder/backup.key ]]; then
  # Reusing the old keys would keep the leaked one.
  echo "$folder already has keys. Choose an empty folder for the new ones." >&2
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
# Write the file only when both new keys exist.
{
  grep '^#' "$keys"
  sed -n 2p "$folder/release.pub"
  sed -n 2p "$folder/backup.pub"
} > "$folder/release-keys.txt"
cat "$folder/release-keys.txt" > "$keys"
if $replace; then
  cat <<TEXT

Replaced both public keys in launcher/release-keys.txt. Commit that file.
Released launchers still trust only the old keys, so for the next release:
1. Sign release.json with the OLD backup key. CI cannot do that, because the workflow
   checks signatures against the new keys. Build with "mise run package", then run
   minisign -S -s <old backup.key> -m dist/release.json -x dist/release.json.minisig2
   and publish the files yourself.
2. Store $folder/release.key and its password as the secrets
   MINISIGN_KEY and MINISIGN_PASSWORD of the GitHub environment "release".
3. Move $folder/backup.key to a disk that is not connected to a computer.
TEXT
  exit
fi
cat <<TEXT

Added both public keys to launcher/release-keys.txt. Commit that file.
1. Store $folder/release.key and its password as the secrets
   MINISIGN_KEY and MINISIGN_PASSWORD of the GitHub environment "release".
2. Move $folder/backup.key to a disk that is not connected to a computer.
   Without it, losing the release key would end all updates.
TEXT
