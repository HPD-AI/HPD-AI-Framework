#!/usr/bin/env bash
# CI only: a throwaway code-signing identity in a keychain of its own, standing in for a Developer ID (which needs
# an Apple Developer account). It signs the way a real identity does: the designated requirement names the
# identifier and the certificate, so a later build signed with it still meets a grant keyed to the first.
#
#   create-test-identity.sh <keychain path> <common name>     (prints the identity's SHA-1, to sign with)
set -euo pipefail
keychain="${1:?keychain path}" name="${2:?common name}"
password="hpd-$(/usr/bin/openssl rand -hex 8)"
work="$(mktemp -d)"
/usr/bin/openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=$name" \
  -addext "basicConstraints=critical,CA:false" -addext "keyUsage=critical,digitalSignature" \
  -addext "extendedKeyUsage=critical,codeSigning" -keyout "$work/key.pem" -out "$work/cert.pem" 2>/dev/null
/usr/bin/openssl pkcs12 -export -inkey "$work/key.pem" -in "$work/cert.pem" -out "$work/id.p12" -passout "pass:$password" 2>/dev/null
security create-keychain -p "$password" "$keychain"
security set-keychain-settings "$keychain"
security unlock-keychain -p "$password" "$keychain"
security import "$work/id.p12" -k "$keychain" -P "$password" -T /usr/bin/codesign >/dev/null
security set-key-partition-list -S apple-tool:,apple: -s -k "$password" "$keychain" >/dev/null
security list-keychains -d user -s "$keychain" $(security list-keychains -d user | tr -d '"')
# Trusted for code signing, as a real identity's chain is.
sudo security add-trusted-cert -d -r trustRoot -p codeSign -k /Library/Keychains/System.keychain "$work/cert.pem"
rm -rf "$work"
security find-identity -v -p codesigning "$keychain" | awk -v n="$name" 'index($0, n) {print $2; exit}'
