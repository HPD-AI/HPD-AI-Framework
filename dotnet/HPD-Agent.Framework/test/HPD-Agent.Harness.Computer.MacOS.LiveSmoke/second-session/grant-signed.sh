#!/usr/bin/env bash
# CI only: grants Accessibility and Screen Recording to a program the way System Settings does, keyed to its code
# signature (its designated requirement compiled into the grant's csreq) and not only its path. tccd then honours
# the grant for any build that meets the requirement and for no other: a rebuild signed with the same identity
# keeps it, an ad-hoc one loses it. Writing the database needs SIP off, as on the CI runners.
#   grant-signed.sh <absolute path of the signed program>
set -euo pipefail
bin="${1:?program}"
requirement=$(codesign -d -r- "$bin" 2>&1 | sed -n 's/^designated => //p')
[ -n "$requirement" ] || { echo "no designated requirement for $bin" >&2; exit 1; }
blob=$(mktemp)
echo "$requirement" | csreq -r- -b "$blob"
hex=$(xxd -p "$blob" | tr -d '\n')
now=$(date +%s)
for service in kTCCServiceAccessibility kTCCServiceScreenCapture; do
  sudo sqlite3 "/Library/Application Support/com.apple.TCC/TCC.db" "INSERT OR REPLACE INTO access
    (service, client, client_type, auth_value, auth_reason, auth_version, csreq, indirect_object_identifier, flags, last_modified)
    VALUES ('$service', '$bin', 1, 2, 4, 1, X'$hex', 'UNUSED', 0, $now);"
done
echo "granted Accessibility and Screen Recording to $bin, keyed to: $requirement"
sudo pkill -x tccd || true
