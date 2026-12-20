#!/bin/sh
# Writes kamailio.cfg with the compose values substituted, then runs Kamailio in the foreground.
#   HPD_PBX_EXTERNAL_IP  the address the host reaches the published ports on (default 127.0.0.1)
#   KAM_PORT             the host-facing SIP port (default 5066)
#   KAM_ALGORITHM        the digest algorithm of challenges: MD5 (default), SHA-256, or SHA-512-256
#   KAM_IP               the container address on the compose network (default 172.29.250.12)
set -eu
: "${HPD_PBX_EXTERNAL_IP:=127.0.0.1}"
: "${KAM_PORT:=5066}"
: "${KAM_ALGORITHM:=MD5}"
: "${KAM_IP:=172.29.250.12}"
mkdir -p /tmp/hpd-kamailio
sed -e "s/EXTERNAL_IP/${HPD_PBX_EXTERNAL_IP}/g" -e "s/KAM_PORT/${KAM_PORT}/g" -e "s/KAM_ALGORITHM/${KAM_ALGORITHM}/g" -e "s/KAM_IP/${KAM_IP}/g" \
    /etc/hpd-kamailio/kamailio.cfg > /tmp/hpd-kamailio/kamailio.cfg
kamailio -c -f /tmp/hpd-kamailio/kamailio.cfg
exec kamailio -DD -E -f /tmp/hpd-kamailio/kamailio.cfg
