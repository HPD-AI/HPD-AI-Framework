#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SOLUTION="$ROOT/HPD-Agent.slnx"
TARGET_FRAMEWORK="${1:-net10.0}"
shift || true
CONFIGURATION="${CONFIGURATION:-Release}"
# A test that runs longer than this ends its project as failed.
HANG_TIMEOUT="${HANG_TIMEOUT:-20m}"

case "$TARGET_FRAMEWORK" in
  net10.0|net11.0) ;;
  *)
    echo "Unsupported target framework: $TARGET_FRAMEWORK" >&2
    exit 2
    ;;
esac

TEST_PROJECTS=()
while IFS= read -r project; do
  TEST_PROJECTS+=("$project")
done < <(
  dotnet sln "$SOLUTION" list |
    tr -d '\r' |
    sed -n '/\.Tests\.csproj$/p'
)

if [[ "${#TEST_PROJECTS[@]}" -eq 0 ]]; then
  echo "No test projects were found in $SOLUTION" >&2
  exit 1
fi

OUTPUT="$(mktemp)"
trap 'rm -f "$OUTPUT"' EXIT

# Every project runs, also after one failed; the failures are listed at the end.
ran=0
failures=()
for relative_project in "${TEST_PROJECTS[@]}"; do
  normalized_project="${relative_project//\\//}"
  if [[ "$normalized_project" == *"/HPD-Environment.Virtualization.Apple.Tests/"* && "$(uname -s)" != "Darwin" ]]; then
    echo "Skipping macOS-only test project $relative_project"
    continue
  fi

  project="$ROOT/$relative_project"
  if [[ ! -f "$project" ]]; then
    project="$ROOT/../${relative_project#../}"
  fi

  target_frameworks="$(
    perl -0777 -ne '
      if (m#<TargetFrameworks>([^<]+)</TargetFrameworks>#) { print $1 }
      elsif (m#<TargetFramework>([^<]+)</TargetFramework>#) { print $1 }
    ' "$project"
  )"
  target_frameworks="${target_frameworks:-net11.0;net10.0}"

  if [[ ";$target_frameworks;" != *";$TARGET_FRAMEWORK;"* ]]; then
    continue
  fi

  echo "Testing $relative_project ($TARGET_FRAMEWORK)"
  status=0
  dotnet test "$project" \
    --configuration "$CONFIGURATION" \
    --framework "$TARGET_FRAMEWORK" \
    --no-build \
    --nologo \
    --verbosity minimal \
    --blame-hang-timeout "$HANG_TIMEOUT" \
    --blame-hang-dump-type none \
    "$@" \
    -- RunConfiguration.TreatNoTestsAsError=true 2>&1 | tee "$OUTPUT" || status=$?
  ran=$((ran + 1))

  # A crash can leave no result, so a project passes only if it also says so.
  if [[ "$status" -ne 0 ]] || ! grep -qE '^(Passed|Skipped)! +- ' "$OUTPUT"; then
    failed_tests="$(tr -d '\r' <"$OUTPUT" | sed -nE 's/^  Failed (.+)$/    \1/p')"
    failures+=("  $relative_project"$'\n'"${failed_tests:-    No failed test was reported (exit code $status): it crashed, hung or ran no tests.}")
  fi
done

if [[ "$ran" -eq 0 ]]; then
  echo "No tests support $TARGET_FRAMEWORK" >&2
  exit 1
fi

if [[ "${#failures[@]}" -gt 0 ]]; then
  {
    echo
    echo "${#failures[@]} of $ran test projects failed for $TARGET_FRAMEWORK:"
    printf '%s\n' "${failures[@]}"
  } >&2
  exit 1
fi

echo "Completed $ran test projects for $TARGET_FRAMEWORK."
