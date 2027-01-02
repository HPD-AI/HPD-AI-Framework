#!/usr/bin/env bash
# Builds hpd-vz on a Mac, for both kinds of processor, and puts it where the Apple virtualization package takes it from.
#   build-hpd-vz.sh [identity]     what it is signed with; "-", the default, is no one in particular
# It is always signed, because macOS lets only a program with the virtualization entitlement run a virtual machine.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
IDENTITY="${1:--}"
PROJECT="$ROOT/src/HPD-Environment.Virtualization/HPD-Environment.Virtualization.Apple"
for PAIR in arm64:osx-arm64 x86_64:osx-x64; do
  ARCH="${PAIR%%:*}" FOLDER="$PROJECT/programs/${PAIR#*:}/native"
  swift build --package-path "$PROJECT/hpd-vz" -c release --arch "$ARCH"
  mkdir -p "$FOLDER"
  cp "$(swift build --package-path "$PROJECT/hpd-vz" -c release --arch "$ARCH" --show-bin-path)/hpd-vz" "$FOLDER/hpd-vz"
  bash "$PROJECT/hpd-vz/packaging/sign-hpd-vz.sh" --helper "$FOLDER/hpd-vz" --identity "$IDENTITY"
done
