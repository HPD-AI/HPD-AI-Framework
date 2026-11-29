#!/bin/bash
# Installs the interop configuration over the image's sample configuration, then starts Asterisk in the foreground
# through the image's own entrypoint (which fixes ownership and drops privileges with -U asterisk).
set -euo pipefail

: "${HPD_PBX_EXTERNAL_IP:=127.0.0.1}"
export HPD_PBX_EXTERNAL_IP

for file in /etc/hpd-asterisk/*.conf; do
    name="$(basename "$file")"
    # Only pjsip.conf carries a placeholder; envsubst is limited to it so dialplan ${VARS} stay intact.
    envsubst '${HPD_PBX_EXTERNAL_IP}' < "$file" > "/etc/asterisk/$name"
done

exec /usr/local/bin/entrypoint.sh /usr/sbin/asterisk -f -vvv -n -U asterisk -p
