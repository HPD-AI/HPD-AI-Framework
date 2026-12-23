#!/usr/bin/env bash
# Run a command inside a headless accessible Linux desktop session:
# Xvfb + a private D-Bus session bus + the AT-SPI bus launcher and registry.
#   scripts/linux-a11y-session.sh <command> [args...]
set -euo pipefail

export DISPLAY="${DISPLAY_NUM:-:99}"
Xvfb "$DISPLAY" -screen 0 1280x1024x24 -noreset -nolisten tcp >/tmp/xvfb.log 2>&1 &
XVFB_PID=$!
trap 'kill $XVFB_PID 2>/dev/null || true' EXIT
for _ in $(seq 1 50); do [ -e "/tmp/.X11-unix/X${DISPLAY#:}" ] && break; sleep 0.1; done

export NO_AT_BRIDGE=0
export GTK_MODULES=gail:atk-bridge
exec dbus-run-session -- bash -c '
  /usr/libexec/at-spi-bus-launcher --launch-immediately >/tmp/at-spi-bus.log 2>&1 &
  sleep 1
  /usr/libexec/at-spi2-registryd >/tmp/at-spi-registryd.log 2>&1 &
  sleep 1
  gsettings set org.gnome.desktop.interface toolkit-accessibility true 2>/dev/null || true
  "$@"
' bash "$@"
