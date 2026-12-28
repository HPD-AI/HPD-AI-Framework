#!/usr/bin/env bash
# Pin the computer harness vocabulary into Schema/ and write SOURCES.lock.
# The specs are authored in HPD-AI/HPD-Agent-InternalDocs under
# "HPD-AI-Framework/Computer Harness/vocabulary".
#   eng/HPD-Agent.ComputerUse.CodeGen/sync-schema.sh <path to that vocabulary folder>
set -euo pipefail
SRC="${1:?path to the vocabulary folder in HPD-Agent-InternalDocs}"
DEST="$(cd "$(dirname "$0")" && pwd)/Schema"
mkdir -p "$DEST"
# The specs' provenance stays with their authors: publish.py leaves it out, and fails if anything else would change.
for f in accessibility physical window; do "${PYTHON:-python3}" "$SRC/tools/publish.py" "$SRC/$f-vocabulary.yaml" "$DEST/$f-vocabulary.yaml"; done
cp "$SRC/os-constants/atspi_role_numbers.txt" "$SRC/os-constants/atspi_state_numbers.txt" "$SRC/os-constants/atspi_relation_numbers.txt" "$SRC/os-constants/uia_heading_levels.txt" "$SRC/os-constants/uia_legacy_state_bits.txt" "$SRC/os-constants/uia_property_enums.txt" "$DEST/"
for f in win32_virtual_keys x11_keysyms linux_evdev_codes macos_virtual_keys; do cp "$SRC/os-constants/physical/$f.txt" "$DEST/"; done
# The Wayland protocols the harness speaks: opcodes and enums are generated from them (WaylandProtocol.g.cs).
cp "$SRC"/os-constants/wayland-xml/*.xml "$DEST/"
COMMIT=$(git -C "$SRC" rev-parse HEAD 2>/dev/null || echo unknown)
{
  echo "# source HPD-AI/HPD-Agent-InternalDocs@$COMMIT"
  echo "# Regenerate with sync-schema.sh; the generator refuses files whose hash differs."
  (cd "$DEST" && for f in $(ls | grep -vE "^(SOURCES.lock|UPSTREAM.md)$" | sort); do echo "$(sha256sum "$f" | cut -d' ' -f1)  $f"; done)
} > "$DEST/SOURCES.lock"
echo "pinned $(grep -vc '^#' "$DEST/SOURCES.lock") files from $COMMIT"
