#!/usr/bin/env bash
# Signs the macOS programs of our packages: hpd-computer-helper and hpd-session-launcher (Native AOT builds), and hpd-vz.
#
# macOS keys a permission grant (Accessibility, Screen Recording) to a program's designated requirement. Ad-hoc
# signing (the default) makes that requirement the binary's hash, so every rebuild loses the grants; a signing
# identity makes it "this identifier, signed by this certificate", which every later build signed the same way
# still meets. Hence fixed identifiers, and a real identity for anything handed to users.
#
#   sign-desktop-binaries.sh --identity <identity> [--keychain <path>] [--notarize] <binary>...
#
# Identities: "Developer ID Application: <name> (<team>)" for distribution (hardened runtime, secure timestamp,
# then --notarize); "Apple Development: <you>" (free, from Xcode) for your own Macs; any code-signing identity in
# a keychain; "-" for ad-hoc (grants do not survive a rebuild; a warning says so).
# Notarization (Developer ID only) reads an App Store Connect API key from the environment: APPLE_NOTARY_KEY
# (path to the .p8), APPLE_NOTARY_KEY_ID, APPLE_NOTARY_ISSUER. Bare binaries cannot be stapled: Gatekeeper
# checks the ticket online.
set -euo pipefail

vz_entitlements="$(cd "$(dirname "$0")/../.." && pwd)/HPD-Environment.Framework/src/HPD-Environment.Virtualization/HPD-Environment.Virtualization.Apple/hpd-vz/packaging/hpd-vz.entitlements"
identity="" keychain="" notarize=false binaries=()
while [ $# -gt 0 ]; do
  case "$1" in
    --identity) identity="$2"; shift 2 ;;
    --keychain) keychain="$2"; shift 2 ;;
    --notarize) notarize=true; shift ;;
    -h|--help) sed -n '2,17p' "$0"; exit 0 ;;
    -*) echo "unknown option $1" >&2; exit 2 ;;
    *) binaries+=("$1"); shift ;;
  esac
done
[ -n "$identity" ] || { echo "--identity is required (\"-\" for ad-hoc)" >&2; exit 2; }
[ ${#binaries[@]} -gt 0 ] || { echo "no binaries to sign" >&2; exit 2; }

identifier_for() {
  case "$(basename "$1")" in
    hpd-computer-helper) echo dev.hpd.computer-helper ;;
    hpd-session-launcher) echo dev.hpd.session-launcher ;;
    *) echo "dev.hpd.$(basename "$1")" ;;
  esac
}

developer_id=false
case "$identity" in "Developer ID Application:"*) developer_id=true ;; esac

for binary in "${binaries[@]}"; do
  [ -f "$binary" ] || { echo "not a file: $binary" >&2; exit 1; }
  args=(--force --sign "$identity" --identifier "$(identifier_for "$binary")" --options runtime)
  # macOS lets only a program with this entitlement run a virtual machine.
  [ "$(basename "$binary")" != hpd-vz ] || args+=(--entitlements "$vz_entitlements")
  [ -z "$keychain" ] || args+=(--keychain "$keychain")
  if $developer_id; then args+=(--timestamp); else args+=(--timestamp=none); fi
  codesign "${args[@]}" "$binary"
  codesign --verify --strict --verbose=2 "$binary"
  echo "signed $binary"
  codesign -d --verbose=2 "$binary" 2>&1 | grep -E '^(Identifier|Authority|TeamIdentifier|CodeDirectory|Signature)' | sed 's/^/  /'
  echo "  designated requirement: $(codesign -d -r- "$binary" 2>&1 | sed -n 's/^designated => //p')"
  if [ "$identity" = "-" ]; then
    echo "  warning: ad-hoc: the requirement is this build's hash, so a rebuild loses its permission grants"
  fi
done

if $notarize; then
  $developer_id || { echo "notarization needs a Developer ID Application identity" >&2; exit 2; }
  : "${APPLE_NOTARY_KEY:?}" "${APPLE_NOTARY_KEY_ID:?}" "${APPLE_NOTARY_ISSUER:?}"
  zip="$(mktemp -d)/hpd-desktop-binaries.zip"
  # With their paths: the same program is there for two kinds of processor.
  /usr/bin/zip "$zip" "${binaries[@]}"
  xcrun notarytool submit "$zip" --key "$APPLE_NOTARY_KEY" --key-id "$APPLE_NOTARY_KEY_ID" --issuer "$APPLE_NOTARY_ISSUER" --wait
  for binary in "${binaries[@]}"; do spctl --assess --type execute --verbose=2 "$binary" || true; done
fi
