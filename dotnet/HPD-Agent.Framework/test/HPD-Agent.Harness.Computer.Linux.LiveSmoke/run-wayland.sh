#!/usr/bin/env bash
# Runs the Wayland smoke in a headless sway session.
#   test/HPD-Agent.Harness.Computer.Linux.LiveSmoke/run-wayland.sh <smoke binary> [smoke args...]
# Needs: sway, dbus-x11, at-spi2-core, python3-gi, gir1.2-gtk-3.0.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
exec "$HERE/wayland-a11y-session.sh" "$@" --wayland --fixture "$HERE/fixtures/gtk_fixture.py"
