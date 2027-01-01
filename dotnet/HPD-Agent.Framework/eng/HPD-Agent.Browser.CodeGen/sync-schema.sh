#!/usr/bin/env bash
# Pin the browser harness vocabulary and the protocol definitions it maps to into Schema/ and write SOURCES.lock.
# They are authored in HPD-AI/HPD-Agent-InternalDocs under "HPD-AI-Framework/Browser Harness/vocabulary".
#   eng/HPD-Agent.Browser.CodeGen/sync-schema.sh <path to that vocabulary folder>
set -euo pipefail
SRC="${1:?path to the vocabulary folder in HPD-Agent-InternalDocs}"
DEST="$(cd "$(dirname "$0")" && pwd)/Schema"
[ -z "$(git -C "$SRC" status --porcelain -- .)" ] || { echo "the vocabulary folder has changes that are not committed" >&2; exit 1; }
"${PYTHON:-python3}" "$SRC/validate_browser.py"
mkdir -p "$DEST/cdp" "$DEST/bidi"
"${PYTHON:-python3}" "$SRC/publish.py" "$DEST/browser-vocabulary.yaml"
cp "$SRC"/protocols/cdp/* "$DEST/cdp/"
cp "$SRC"/protocols/bidi/* "$DEST/bidi/"
cp "$SRC/protocols/aria-roles.txt" "$SRC/protocols/bidi-commands.txt" "$SRC/protocols/bidi-events.txt" "$DEST/"
{
  echo "# source HPD-AI/HPD-Agent-InternalDocs@$(git -C "$SRC" rev-parse HEAD)"
  echo "# Regenerate with sync-schema.sh; the generator refuses files whose hash differs."
  grep '^source ' "$SRC/protocols/SOURCES.lock" | sed 's/^source /# upstream /'
  (cd "$DEST" && find . -type f ! -name SOURCES.lock | sed 's|^\./||' | LC_ALL=C sort | while read -r f; do echo "$(sha256sum "$f" | cut -d' ' -f1)  $f"; done)
} > "$DEST/SOURCES.lock"
echo "pinned $(grep -vc '^#' "$DEST/SOURCES.lock") files"
