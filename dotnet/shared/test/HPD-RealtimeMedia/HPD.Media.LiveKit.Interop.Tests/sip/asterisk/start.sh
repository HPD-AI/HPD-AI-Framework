#!/bin/bash
# Installs the interop configuration over the image's samples, turns the PJSIP message log on once Asterisk runs (the tests
# read BYE and REFER from the container log), and runs Asterisk in the foreground through the image's own entrypoint.
set -euo pipefail
: "${LIVEKIT_SIP_IP:?LIVEKIT_SIP_IP is required}"
export LIVEKIT_SIP_IP
for file in /etc/hpd-asterisk/*.conf; do
    envsubst '${LIVEKIT_SIP_IP}' < "$file" > "/etc/asterisk/$(basename "$file")"
done
# The phone-to-room tone: 8 s of 1 kHz at amplitude 10000, 8 kHz 16-bit signed linear (Playback(hpd-tone)).
mkdir -p /var/lib/asterisk/sounds
perl -e 'binmode STDOUT; print pack("s<*", map { int(10000 * sin(2 * 3.14159265358979 * 1000 * $_ / 8000)) } 0 .. 63999)' \
    > /var/lib/asterisk/sounds/hpd-tone.sln
( for i in $(seq 1 120); do
      if asterisk -rx 'pjsip set logger on' 2>/dev/null | grep -q 'PJSIP Logging enabled'; then echo "hpd: pjsip logger on"; exit 0; fi
      sleep 0.5
  done ) &
exec /usr/local/bin/entrypoint.sh /usr/sbin/asterisk -f -vvv -n -U asterisk -p
