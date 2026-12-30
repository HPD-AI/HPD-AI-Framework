#!/usr/bin/env bash
# The computer harness as an app gets it: packs it and what it needs, installs the packages in an app outside this
# repository, and has an agent there use a desktop (Linux; Xvfb, openbox, D-Bus, AT-SPI, GTK 3 for Python and bubblewrap installed).
# Nothing is published: the packages go to a folder under a version of their own.
#   run.sh [helper binary] [python]     builds the helper when none is given
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)" DOTNET="$(cd "$HERE/../../.." && pwd)"
HELPER="${1:-}" PYTHON="${2:-/usr/bin/python3}"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
RID="linux-$(case "$(uname -m)" in aarch64) echo arm64 ;; *) echo x64 ;; esac)"
SUFFIX=smoke

if [ -n "$HELPER" ]; then
  mkdir -p "$WORK/helpers/$RID/native"
  cp "$HELPER" "$WORK/helpers/$RID/native/hpd-computer-helper"
else
  bash "$ROOT/eng/build-computer-helper.sh" "$RID" "$WORK/helpers"
fi

# The file-search package wants its downloaded binaries before it is packed. Nothing here searches files: empty ones do.
mkdir -p "$WORK/ripgrep/bundles"
touch "$WORK"/ripgrep/bundles/{osx-arm64,osx-x64,linux-x64,linux-arm64-musl,win-x64,win-arm64}.tar

pack() { dotnet pack "$1" -c Release -o "$WORK/feed" -p:VersionSuffix="$SUFFIX" -p:HelperBinariesDirectory="$WORK/helpers" -p:RipgrepPackRoot="$WORK/ripgrep/" -p:IncludeSymbols=false --nologo -v:q -clp:ErrorsOnly; }
for project in \
  shared/src/HPD-Events/HPD-Events.csproj \
  shared/src/HPD-Serialization/HPD-Serialization.csproj \
  HPD-Graph.Framework/src/HPD-Graph.Abstractions/HPD-Graph.Abstractions.csproj \
  HPD-Graph.Framework/src/HPD-Graph.Core/HPD-Graph.Core.csproj \
  HPD-Environment.Framework/src/HPD-Environment.Contracts/HPD-Environment.Contracts.csproj \
  HPD-Environment.Framework/src/HPD-Environment.Runtime/HPD-Environment.Runtime.csproj \
  HPD-Environment.Framework/src/HPD-Environment.Search.Ripgrep/HPD-Environment.Search.Ripgrep.csproj \
  HPD-Environment.Framework/src/HPD-Environment.Sandboxing/HPD-Environment.Sandboxing.csproj \
  HPD-Environment.Framework/src/HPD-Environment.HostProcess/HPD-Environment.HostProcess.csproj \
  HPD-Agent.Framework/src/HPD-Agent/HPD-Agent.csproj \
  HPD-Agent.Framework/src/HPD-Agent.Harness/HPD-Agent.Harness.Computer/HPD-Agent.Harness.Computer.csproj
do pack "$DOTNET/$project"; done

mkdir "$WORK/app"
cp "$HERE/Program.cs" "$WORK/app/"
cp "$HERE/App.csproj.txt" "$WORK/app/App.csproj"
VERSION="$(basename "$WORK"/feed/HPD-Agent.ToolHarness.Computer.*.nupkg .nupkg)" VERSION="${VERSION#HPD-Agent.ToolHarness.Computer.}"
# The packages under test are unpacked beside the app, not in the machine's package folder; the others are read from there.
CACHE="$(dotnet nuget locals global-packages --list | sed 's/^[^:]*: //')"
RESTORE=(-p:HpdVersion="$VERSION" -p:RestorePackagesPath="$WORK/packages" -p:RestoreFallbackFolders="$CACHE" --source "$WORK/feed" --source https://api.nuget.org/v3/index.json)
cd "$WORK/app"
failed=0
check() {
  local where="$1" helper="$2" app="$3"
  echo "== $where"
  test -f "$WORK/$where/$helper" || { echo "FAIL no helper at $helper"; failed=1; }
  test -f "$WORK/$where/Desktop/hpd-desktop" || { echo "FAIL no Desktop/hpd-desktop"; failed=1; }
  env -u DISPLAY -u WAYLAND_DISPLAY -u HPD_COMPUTER_HELPER "$WORK/$where/$app" "$PYTHON" "$ROOT/test/HPD-Agent.Harness.Computer.Linux.LiveSmoke/fixtures/gtk_fixture.py" || failed=1
}
# As built, for any machine; and as published for this one, where NuGet puts the helper beside the app.
dotnet build -o "$WORK/built" "${RESTORE[@]}" --nologo -v:q -clp:ErrorsOnly
check built "runtimes/$RID/native/hpd-computer-helper" App
dotnet publish -r "$RID" --self-contained -o "$WORK/published" "${RESTORE[@]}" --nologo -v:q -clp:ErrorsOnly
check published hpd-computer-helper App
exit $failed
