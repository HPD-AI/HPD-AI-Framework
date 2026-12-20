#!/usr/bin/env bash
# Builds the desktop image with a Native AOT hpd-computer-helper inside.
#   build-image.sh <helper binary> <tag> [desktop|smoke]
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
HELPER="$1" TAG="$2" TARGET="${3:-desktop}"
CONTEXT="$(mktemp -d)"
trap 'rm -rf "$CONTEXT"' EXIT
cp "$HERE/Dockerfile" "$HERE/hpd-desktop" "$CONTEXT/"
cp "$HELPER" "$CONTEXT/hpd-computer-helper"
cp "$HERE/../../../../test/HPD-Agent.Harness.Computer.Linux.LiveSmoke/fixtures/gtk_fixture.py" "$CONTEXT/"
docker build --target "$TARGET" --tag "$TAG" "$CONTEXT"
