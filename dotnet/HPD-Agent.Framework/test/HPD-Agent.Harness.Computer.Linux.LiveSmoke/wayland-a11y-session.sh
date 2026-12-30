#!/usr/bin/env bash
# Run a command inside a headless accessible Wayland session: sway on its headless backend (wlroots:
# virtual keyboard, virtual pointer, screencopy), a private D-Bus session bus, the AT-SPI bus and registry.
#   wayland-a11y-session.sh <command> [args...]
set -euo pipefail

# A directory of its own: beside another session's sockets, the display and the IPC socket found below could be of two compositors.
export XDG_RUNTIME_DIR="$(mktemp -d -p "${XDG_RUNTIME_DIR:-${TMPDIR:-/tmp}}" hpd-wayland.XXXXXX)"
chmod 700 "$XDG_RUNTIME_DIR"
CONF="$XDG_RUNTIME_DIR/hpd-sway.conf"
printf 'output HEADLESS-1 resolution 1280x800\nxwayland disable\n' > "$CONF"

export NO_AT_BRIDGE=0
export GTK_MODULES=gail:atk-bridge
export GDK_BACKEND=wayland
unset DISPLAY
exec dbus-run-session -- bash -c '
  WLR_BACKENDS=headless WLR_LIBINPUT_NO_DEVICES=1 WLR_RENDERER=pixman sway -c "'"$CONF"'" >"$XDG_RUNTIME_DIR/sway.log" 2>&1 &
  trap "kill $! 2>/dev/null || true" EXIT
  for _ in $(seq 1 50); do ls "$XDG_RUNTIME_DIR" | grep -qE "^wayland-[0-9]+$" && break; sleep 0.1; done
  export WAYLAND_DISPLAY=$(ls "$XDG_RUNTIME_DIR" | grep -E "^wayland-[0-9]+$" | head -1)
  export SWAYSOCK=$(ls "$XDG_RUNTIME_DIR"/sway-ipc.*.sock | head -1)
  /usr/libexec/at-spi-bus-launcher --launch-immediately >"$XDG_RUNTIME_DIR/at-spi-bus.log" 2>&1 &
  sleep 1
  /usr/libexec/at-spi2-registryd >"$XDG_RUNTIME_DIR/at-spi-registryd.log" 2>&1 &
  sleep 1
  gsettings set org.gnome.desktop.interface toolkit-accessibility true 2>/dev/null || true
  "$@"
' bash "$@"
