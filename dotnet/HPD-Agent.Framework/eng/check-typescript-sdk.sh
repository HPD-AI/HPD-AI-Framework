#!/usr/bin/env bash
set -euo pipefail

repository=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
cd "$repository"
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

framework=dotnet/HPD-Agent.Framework
client=typescript/hpd-agent-client

dotnet restore "$framework/src/HPD-Agent.EventPrecompiler"
HPD_FULL_FEATURE_OPENAPI_OUTPUT="$scratch/contract.json" \
  dotnet test "$framework/test/HPD-Agent.AspNetCore.OpenApi.Tests" \
    --framework net11.0 \
    --filter FullyQualifiedName~WriteFullFeatureContractWhenRequested

dotnet run --project "$framework/src/HPD-Agent.SDK.Generator" -- \
  --target typescript --input "$scratch/contract.json" --output "$scratch/client"

# Compare every file the generator writes, and no other: the checked-in package also holds files the generator
# does not write, such as package-lock.json. src/generated is wholly generated, so a stale file there fails too.
status=0
while IFS= read -r file; do
  diff -u "$client/$file" "$scratch/client/$file" || status=1
done < <(cd "$scratch/client" && find . -type f | sort)
diff -r "$client/src/generated" "$scratch/client/src/generated" || status=1
exit "$status"
