#!/usr/bin/env bash
# Prints what the threads and the unfinished async calls of crashed .NET processes were doing, from their dumps.
set -uo pipefail

DUMPS="${1:?the folder that holds the dumps}"
MOST=3

shopt -s nullglob
dumps=("$DUMPS"/*.dmp)
if [[ "${#dumps[@]}" -eq 0 ]]; then
  echo "No test process left a crash dump."
  exit 0
fi

echo "${#dumps[@]} crash dump(s); the first $MOST are read."
dotnet tool install dotnet-dump --version 11.0.756701 --tool-path "$DUMPS/tool" || exit 0

for dump in "${dumps[@]:0:$MOST}"; do
  echo "::group::$(basename "$dump")"
  "$DUMPS/tool/dotnet-dump" analyze "$dump" \
    -c "clrstack -all" \
    -c "dumpasync --completed --fields --type Observation" \
    -c "dumpasync --coalesce" \
    -c "exit" 2>&1 | head -n 6000
  echo "::endgroup::"
done
exit 0
