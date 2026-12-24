#!/usr/bin/env bash
# Sign release.json with the key in MINISIGN_KEY, and check the result with the launcher's keys.
# Only the protected part of the release workflow has the key.
set -euo pipefail
folder=$1
root=$(cd "$(dirname "$0")/.." && pwd)
key=$(mktemp)
trap 'rm -f "$key" "$key.json"' EXIT
printf '%s\n' "${MINISIGN_KEY:?}" > "$key"
# Do not sign a list that does not belong to these files.
cp "$folder/release.json" "$key.json"
python3 "$root/scripts/package.py" list "$folder"
cmp "$folder/release.json" "$key.json"
minisign() { (cd "$root" && mise x minisign@2.0.1 -- minisign "$@"); }
list=$(realpath "$folder/release.json")
minisign -S -s "$key" -m "$list" -x "$list.minisig2" -t "Glutenic release" <<< "${MINISIGN_PASSWORD:?}"
while read -r public; do
  if minisign -V -q -P "$public" -m "$list" -x "$list.minisig2"; then
    exit 0
  fi
done < <(grep -v '^#' "$root/launcher/release-keys.txt")
echo "Launchers would refuse this signature: its key is not in launcher/release-keys.txt." >&2
exit 1
