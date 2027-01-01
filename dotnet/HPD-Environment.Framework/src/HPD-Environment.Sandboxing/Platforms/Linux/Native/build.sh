#!/bin/sh
# Builds hpd-sandbox-init for this machine's architecture, and for the other one when its compiler is installed.
# Usage: build.sh OUTPUT_DIRECTORY, which gets runtimes/linux-x64/native/hpd-sandbox-init, and the same for linux-arm64.
set -eu
source="$(dirname "$0")/hpd-sandbox-init.c"
output="$1"
mkdir -p "$output"

build() {
    command -v "$2" > /dev/null || return 0
    directory="$output/runtimes/$1/native"
    mkdir -p "$directory"
    # Static, so that it runs in a sandbox and a container that have another C library, or none. Two builds may run at once.
    "$2" -O2 -Wall -Wextra -Werror -static -pthread -s -o "$directory/.building-$$" "$source"
    mv -f "$directory/.building-$$" "$directory/hpd-sandbox-init"
}

case "$(uname -m)" in
    x86_64) build linux-x64 "${CC:-gcc}"; build linux-arm64 aarch64-linux-gnu-gcc ;;
    aarch64) build linux-arm64 "${CC:-gcc}"; build linux-x64 x86_64-linux-gnu-gcc ;;
    *) echo "hpd-sandbox-init has no rules for $(uname -m)." >&2; exit 1 ;;
esac
