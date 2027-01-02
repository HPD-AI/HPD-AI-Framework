#!/usr/bin/env bash
# Whether the packages in a folder carry the programs they cannot do without (.github/workflows/native-programs.yml builds them).
#   check-native-programs.sh <folder> <package id>...
set -euo pipefail
FOLDER="${1:?Usage: check-native-programs.sh <folder> <package id>...}"
shift
for ID in "$@"; do
  case "$ID" in
    HPD-Agent.ToolHarness.Computer)
      FILES=(runtimes/{linux-x64,linux-arm64,osx-x64,osx-arm64}/native/hpd-computer-helper runtimes/{win-x64,win-arm64}/native/hpd-computer-helper.exe) ;;
    HPD-Environment.HostProcess)
      FILES=(runtimes/{osx-x64,osx-arm64}/native/hpd-session-launcher runtimes/{win-x64,win-arm64}/native/hpd-session-launcher.exe) ;;
    HPD-Environment.Virtualization.Apple)
      FILES=(runtimes/{osx-x64,osx-arm64}/native/hpd-vz hpd-guest-agent/src/hpd_guest_agent.py hpd-guest-agent/packaging/install-hpd-guest-payload.sh) ;;
    *) echo "::error::$ID has no programs that are known here."; exit 2 ;;
  esac
  PACKAGE="$(ls "$FOLDER/$ID".[0-9]*.nupkg | head -n 1)"
  HAS="$(unzip -Z1 "$PACKAGE")"
  for FILE in "${FILES[@]}"; do
    grep -qxF "$FILE" <<< "$HAS" || { echo "::error::$(basename "$PACKAGE") has no $FILE."; exit 1; }
  done
  echo "$(basename "$PACKAGE"): all ${#FILES[@]} files are there"
done
