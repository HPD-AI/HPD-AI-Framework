#!/bin/sh
# Generates the TLS material of the interop compose into ./certs (git-ignored): a test CA the tests trust, and server
# certificates for Asterisk, FreeSWITCH, and Kamailio. Local test material only; regenerate any time with --force.
#
#   ./make-certs.sh           # creates the files when missing
#   ./make-certs.sh --force   # replaces them
#
# Server certificates name every address the tests dial: 127.0.0.1, localhost, the PBX names of the CoreDNS zone
# (pbx.hpd.test, asterisk.pbx.hpd.test, freeswitch.pbx.hpd.test, kamailio.pbx.hpd.test), and the compose network
# addresses.
set -eu

here="$(cd "$(dirname "$0")" && pwd)"
out="$here/certs"
force="${1:-}"

if [ -f "$out/ca.crt" ] && [ "$force" != "--force" ]; then
    echo "certs exist in $out (use --force to regenerate)"
    exit 0
fi

rm -rf "$out"
mkdir -p "$out/freeswitch"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

openssl req -x509 -newkey rsa:2048 -nodes -sha256 -days 3650 \
    -subj "/O=HPD Interop/CN=HPD Interop Test CA" \
    -keyout "$out/ca.key" -out "$out/ca.crt" >/dev/null 2>&1

server_cert() {
    name="$1"
    ip="$2"
    cat > "$work/$name.cnf" <<EOF
[req]
distinguished_name = dn
prompt = no
[dn]
O = HPD Interop
CN = $name.pbx.hpd.test
[ext]
basicConstraints = critical, CA:FALSE
keyUsage = critical, digitalSignature, keyEncipherment
extendedKeyUsage = serverAuth, clientAuth
subjectAltName = DNS:$name.pbx.hpd.test, DNS:pbx.hpd.test, DNS:localhost, IP:127.0.0.1, IP:$ip
EOF
    openssl req -new -newkey rsa:2048 -nodes -sha256 -config "$work/$name.cnf" \
        -keyout "$out/$name.key" -out "$work/$name.csr" >/dev/null 2>&1
    openssl x509 -req -sha256 -days 3650 -in "$work/$name.csr" -CA "$out/ca.crt" -CAkey "$out/ca.key" \
        -CAcreateserial -extfile "$work/$name.cnf" -extensions ext -out "$out/$name.crt" >/dev/null 2>&1
}

server_cert asterisk 172.29.250.10
server_cert freeswitch 172.29.250.11
server_cert kamailio 172.29.250.12

# FreeSWITCH reads agent.pem (certificate and key) and cafile.pem from its tls-cert-dir.
cat "$out/freeswitch.crt" "$out/freeswitch.key" > "$out/freeswitch/agent.pem"
cp "$out/ca.crt" "$out/freeswitch/cafile.pem"
cp "$out/freeswitch/agent.pem" "$out/freeswitch/tls.pem"

# The PBX processes run as their own users inside the containers; test keys only.
chmod 644 "$out"/*.key "$out"/freeswitch/*.pem
rm -f "$out/ca.srl"
echo "wrote $out"
