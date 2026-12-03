#!/usr/bin/env bash
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
project="$(cd "$here/.." && pwd)"
if [[ $# -ne 1 ]]; then
  echo "Usage: $0 <new-install-directory>" >&2
  exit 2
fi
install_dir="$1"
if [[ -e "$install_dir" ]]; then
  echo "Destination already exists: $install_dir" >&2
  exit 1
fi
MSBUILDDISABLENODEREUSE=1 dotnet build "$project/HPD-AI.csproj" -c Release -m:1 \
  -p:CopyLocalLockFileAssemblies=true
mkdir -p "$install_dir/lib"
cp -R "$project/bin/Release/net10.0/." "$install_dir/lib/"
cp "$here/HPD-AI.Framework.targets" "$install_dir/"
printf '%s\n' 'Experimental HPD AI framework distribution (net10.0).' > "$install_dir/README.txt"
printf 'Created experimental installation: %s\n' "$install_dir"
