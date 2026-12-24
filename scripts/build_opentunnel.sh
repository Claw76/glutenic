#!/usr/bin/env bash
# Build .local/opentunnel/opentunnel.exe from the pinned upstream commit plus our Windows patches.
set -euo pipefail
commit=$(python3 scripts/compat.py opentunnel_commit)
source=$PWD/.local/opentunnel/source
patches=$PWD/third_party/opentunnel
mkdir -p "$source"
cd "$source"
[[ -d .git ]] || git init -q
git fetch -q --depth 1 https://github.com/anomalyco/opentunnel.git "$commit"
git checkout -qf FETCH_HEAD
git clean -qfd -e target
git apply "$patches"/*.patch
cargo xwin build --locked --release -p opentunnel-cli --target x86_64-pc-windows-msvc
cp target/x86_64-pc-windows-msvc/release/opentunnel.exe ../opentunnel.exe
cp "$patches/LICENSE" ../LICENSE
