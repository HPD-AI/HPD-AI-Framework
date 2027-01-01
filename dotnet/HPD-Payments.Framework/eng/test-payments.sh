#!/usr/bin/env bash
# Builds HPD.Payments and runs its test programs. Each is a console program that fails with an exit code, so `dotnet test`
# does not find them.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIGURATION=Release # BrowserApiComposition.Tests starts the Release hosts.
TIMEOUT_SECONDS="${TIMEOUT_SECONDS:-300}"

skip_reason() {
  case "$1" in
    HPD.Payments.Adapters.Postgres.Tests) echo "a library, with no program to run" ;;
    HPD.Payments.Tools.Conformance.Tests) echo "requires the product at the path in eng/commands/commands.json" ;;
  esac
}

# From the repository's root, whose global.json has the SDK that builds HPD-Base too.
cd "$ROOT/../.."
dotnet build "$ROOT/HPD-Payments.slnx" --configuration "$CONFIGURATION" --nologo --verbosity quiet -clp:ErrorsOnly

cd "$ROOT"
OUTPUT="$(mktemp)"
trap 'rm -f "$OUTPUT"' EXIT

# Every program runs, also after one failed; the failures are listed at the end.
ran=0
failures=()
while IFS= read -r project; do
  name="$(basename "$project" .csproj)"
  reason="$(skip_reason "$name")"
  if [[ -n "$reason" ]]; then
    echo "SKIP $name: $reason"
    continue
  fi

  ran=$((ran + 1))
  status=0
  output="$(dirname "$project")/bin/$CONFIGURATION/net10.0"
  program="$output/$name.dll"
  # A self-contained program is built in a folder named for the platform.
  [[ -f "$program" ]] || program="$(find "$output" -mindepth 2 -maxdepth 2 -name "$name.dll" -not -path '*/ref/*' | head -1)"
  timeout "$TIMEOUT_SECONDS" dotnet "${program:-$name.dll}" \
    >"$OUTPUT" 2>&1 </dev/null || status=$?
  if [[ "$status" -eq 0 ]]; then
    echo "PASS $name"
  else
    echo "FAIL $name (exit $status)"
    cat "$OUTPUT"
    failures+=("$name")
  fi
done < <(find test -name '*.csproj' -not -path '*/obj/*' -not -path '*/bin/*' | sort)

if [[ "$ran" -eq 0 ]]; then
  echo "No test programs were found in $ROOT/test" >&2
  exit 1
fi

echo "$ran programs ran, ${#failures[@]} failed"
if [[ "${#failures[@]}" -gt 0 ]]; then
  printf '  %s\n' "${failures[@]}"
  exit 1
fi
