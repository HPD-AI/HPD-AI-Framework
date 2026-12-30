#!/usr/bin/env bash
# Installs the agent packages of this commit in new applications and builds them.
#
# Usage: check-package-install.sh <folder with the packages of HPD-Agent.slnx>
#
# The packages also depend on projects outside that solution. Those are found through the project references, so there is
# no list to keep, and packed into the same folder. HPD-* packages may come only from that folder: a published one of the
# same version would hide a package that is missing here, or that no longer matches.
set -euo pipefail

ARTIFACTS="$(mkdir -p "${1:?Usage: check-package-install.sh <package folder>}" && cd "$1" && pwd)"
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SRC="$ROOT/HPD-Agent.Framework/src"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

# Package id and project.
FRAMEWORK=(HPD-Agent.Framework "$SRC/HPD-Agent/HPD-Agent.csproj")
VOICE=(HPD-Agent.Voice "$SRC/HPD-Agent.Voice/HPD-Agent.Voice.csproj")
OPENAI=(HPD-Agent.Providers.Audio.OpenAI "$SRC/HPD-Agent.Providers.Audio/HPD-Agent.Providers.Audio.OpenAI/HPD-Agent.Providers.Audio.OpenAI.csproj")

echo "=== Packing what the solution does not ==="
{
  echo '<Solution>'
  for project in "${FRAMEWORK[1]}" "${VOICE[1]}" "${OPENAI[1]}"; do
    dotnet restore "$project" --nologo -v q >&2
    graph="$(dirname "$project")/obj/$(basename "$project").nuget.dgspec.json"
    # Every project it reaches, with the file its package would have.
    jq -r '.projects | to_entries[] | "\(.key)\t\(.value.restore.projectName).\(.value.version).nupkg"' "$graph"
  done | sort -u | while IFS=$'\t' read -r path package; do
    if [[ ! -f "$ARTIFACTS/$package" ]]; then
      echo "  $package" >&2
      echo "  <Project Path=\"$path\" />"
    fi
  done
  echo '</Solution>'
} > "$WORK/dependencies.slnx"
if grep -q '<Project' "$WORK/dependencies.slnx"; then
  dotnet pack "$WORK/dependencies.slnx" -c Release --output "$ARTIFACTS" --nologo -v q
fi

cat > "$WORK/nuget.config" <<EOF
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$ARTIFACTS" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="HPD-*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF
export NUGET_PACKAGES="$WORK/packages"

for framework in net10.0 net11.0; do
  echo
  echo "=== Installing on $framework ==="
  mkdir "$WORK/$framework"
  cd "$WORK/$framework"
  cat > testapp.csproj <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>$framework</TargetFramework>
  </PropertyGroup>
</Project>
EOF
  echo 'System.Console.WriteLine();' > Program.cs
  dotnet add package "${FRAMEWORK[0]}" --prerelease
  dotnet build --nologo -v q
  dotnet add package "${VOICE[0]}" --prerelease
  dotnet add package "${OPENAI[0]}" --prerelease
  dotnet build --nologo -v q
  echo "Installed and built on $framework"
done
