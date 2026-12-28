#!/usr/bin/env bash
# Build .local/opentunnel/opentunnel.exe from the pinned upstream commit plus our Windows patches.
#   build_opentunnel.sh          on Linux with cargo-xwin, on Windows with its own compiler
#   build_opentunnel.sh source   only prepare the source, which package.py reads licenses from
set -euo pipefail
# Python on Windows ends lines with \r\n.
commit=$(python3 scripts/compat.py opentunnel_commit | tr -d '\r')
source=$PWD/.local/opentunnel/source
patches=$PWD/third_party/opentunnel
mkdir -p "$source"
cd "$source"
[[ -d .git ]] || git init -q
# Windows would change line endings, and then the patches do not fit.
git config core.autocrlf false
git fetch -q --depth 1 https://github.com/anomalyco/opentunnel.git "$commit"
git checkout -qf FETCH_HEAD
git clean -qfd -e target
git apply "$patches"/*.patch
cp "$patches/LICENSE" ../LICENSE
[[ ${1:-} != source ]] || exit 0
build=(cargo xwin build)
[[ ${OS:-} != Windows_NT ]] || build=(cargo build)
"${build[@]}" --locked --release -p opentunnel-cli --target x86_64-pc-windows-msvc
cp target/x86_64-pc-windows-msvc/release/opentunnel.exe ../opentunnel.exe
