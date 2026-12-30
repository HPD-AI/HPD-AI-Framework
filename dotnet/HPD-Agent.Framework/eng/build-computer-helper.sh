#!/usr/bin/env bash
# Builds hpd-computer-helper (Native AOT) for one runtime and puts it where the computer harness's package takes it from.
#   build-computer-helper.sh <rid> [folder]     on that runtime's own OS: linux-x64, linux-arm64, win-x64, osx-arm64, ...
# A macOS helper is signed before it is packed (eng/macos/sign-desktop-binaries.sh).
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
RID="$1" FOLDER="${2:-$ROOT/src/HPD-Agent.Harness/HPD-Agent.Harness.Computer/helpers}"
OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT
dotnet publish "$ROOT/src/HPD-Agent.Harness/HPD-Agent.Harness.Computer.Helper" -c Release -r "$RID" -p:PublishAot=true -o "$OUT" --nologo -v:q
NAME=hpd-computer-helper
case "$RID" in win-*) NAME=hpd-computer-helper.exe ;; esac
mkdir -p "$FOLDER/$RID/native"
cp "$OUT/$NAME" "$FOLDER/$RID/native/$NAME"
echo "$FOLDER/$RID/native/$NAME ($(wc -c < "$FOLDER/$RID/native/$NAME") bytes)"
