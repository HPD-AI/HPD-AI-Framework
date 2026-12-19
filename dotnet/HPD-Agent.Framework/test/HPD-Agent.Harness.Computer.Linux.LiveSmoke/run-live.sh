#!/usr/bin/env bash
# Runs the live smoke test in a headless accessible session.
#   test/HPD-Agent.Harness.Computer.Linux.LiveSmoke/run-live.sh <smoke binary> [smoke args...]
# Needs: xvfb, dbus-x11, at-spi2-core, python3-gi, gir1.2-gtk-3.0.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
exec "$HERE/linux-a11y-session.sh" "$@" --fixture "$HERE/fixtures/gtk_fixture.py"
