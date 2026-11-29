#!/bin/bash
# Installs the interop configuration over the image's sample configuration, then starts Asterisk in the foreground
# through the image's own entrypoint (which fixes ownership and drops privileges with -U asterisk).
set -euo pipefail

: "${HPD_PBX_EXTERNAL_IP:=127.0.0.1}"
export HPD_PBX_EXTERNAL_IP

for file in /etc/hpd-asterisk/*.conf; do
    name="$(basename "$file")"
    # Only ${HPD_PBX_EXTERNAL_IP} is substituted, so other dialplan ${VARS} stay intact.
    envsubst '${HPD_PBX_EXTERNAL_IP}' < "$file" > "/etc/asterisk/$name"
done

# TLS material from make-certs.sh (mounted read-only); the asterisk user must be able to read the key.
mkdir -p /etc/asterisk/keys
if [ -f /etc/hpd-certs/asterisk.crt ]; then
    cp /etc/hpd-certs/asterisk.crt /etc/hpd-certs/asterisk.key /etc/hpd-certs/ca.crt /etc/asterisk/keys/
    chown -R asterisk:asterisk /etc/asterisk/keys 2>/dev/null || true
    chmod 600 /etc/asterisk/keys/asterisk.key
else
    echo "hpd: no TLS material in /etc/hpd-certs; run pbx/make-certs.sh (transport-tls will not start)" >&2
fi

# Music on hold (musiconhold.conf): one second of a 700 Hz tone, 8 kHz 16-bit signed linear, which loops seamlessly.
mkdir -p /var/lib/asterisk/moh
perl -e 'binmode STDOUT; print pack("s<*", map { int(8000 * sin(2 * 3.14159265358979 * 700 * $_ / 8000)) } 0 .. 7999)' \
    > /var/lib/asterisk/moh/hpd-moh.sln

# Recordings of the Chrome bridge scenario (extension bridge-test), published to the host as pbx/recordings.
mkdir -p /var/spool/hpd-recordings
chown asterisk:asterisk /var/spool/hpd-recordings 2>/dev/null || true

exec /usr/local/bin/entrypoint.sh /usr/sbin/asterisk -f -vvv -n -U asterisk -p
