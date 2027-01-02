#!/usr/bin/env bash
# Builds hpd-session-launcher (Native AOT) for one runtime and puts it where the Host Process package takes it from.
#   build-session-launcher.sh <rid>     on that runtime's own OS: win-x64, win-arm64, osx-arm64, osx-x64
# A macOS launcher is signed before it is packed (eng/macos/sign-desktop-binaries.sh).
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
RID="$1"
FOLDER="$ROOT/src/HPD-Environment.HostProcess/programs/$RID/native"
OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT
dotnet publish "$ROOT/src/HPD-Environment.SessionLauncher" -c Release -r "$RID" -p:PublishAot=true -o "$OUT" --nologo -v:q
NAME=hpd-session-launcher
case "$RID" in win-*) NAME=hpd-session-launcher.exe ;; esac
mkdir -p "$FOLDER"
cp "$OUT/$NAME" "$FOLDER/$NAME"
echo "$FOLDER/$NAME ($(wc -c < "$FOLDER/$NAME") bytes)"
