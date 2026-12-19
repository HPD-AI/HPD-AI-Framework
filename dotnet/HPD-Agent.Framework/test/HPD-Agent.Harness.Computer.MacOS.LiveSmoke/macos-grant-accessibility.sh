#!/usr/bin/env bash
# Attempt to grant the Accessibility (TCC) permission to a binary on a CI Mac.
# This only works where the TCC database is writable (SIP/TCC protections
# relaxed, as on some hosted runner images). Whatever happens is printed, so
# the probe's ax_process_trusted result can be read against it.
#   macos-grant-accessibility.sh <absolute path to binary>   (copied from ewoofcoding/hpd-agent-tester computer-harness/scripts)
set -uo pipefail
BIN="${1:?absolute path to the binary}"
NOW=$(date +%s)
echo "macOS $(sw_vers -productVersion); SIP: $(csrutil status 2>&1 | head -1)"

grant() {
  local db="$1" client="$2" sudo_cmd="$3"
  [ -f "$db" ] || { echo "no $db"; return 1; }
  echo "--- $db: access columns: $($sudo_cmd sqlite3 "$db" 'PRAGMA table_info(access);' 2>&1 | cut -d'|' -f2 | tr '\n' ' ')"
  # Accessibility for AX and input; ScreenCapture for the capture backend (screencapture, CGWindowList images).
  for service in kTCCServiceAccessibility kTCCServiceScreenCapture; do
    $sudo_cmd sqlite3 "$db" "INSERT OR REPLACE INTO access
      (service, client, client_type, auth_value, auth_reason, auth_version, indirect_object_identifier, flags, last_modified)
      VALUES ('$service', '$client', 1, 2, 4, 1, 'UNUSED', 0, $NOW);" 2>&1 \
      && echo "granted $service to $client in $db" \
      || echo "could not write $db"
  done
}

# The responsible process may be the binary itself or a parent in the runner's
# process chain, so grant the probe and the shells that launch it.
for client in "$BIN" "$(command -v bash)" /bin/bash /bin/zsh /bin/sh /usr/sbin/screencapture; do
  grant "/Library/Application Support/com.apple.TCC/TCC.db" "$client" sudo
  grant "$HOME/Library/Application Support/com.apple.TCC/TCC.db" "$client" ""
done
exit 0
