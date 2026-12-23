#!/usr/bin/env bash
# Proves that the HPD-ML packages are enough for a user who has nothing else.
#
# It packs the projects of .github/workflows/publish-ml-nuget.yml with the same options, and then uses the packages from new
# projects outside the repository: a library with a network, a program that trains and saves, two programs that load the model and never
# name the network (one uses the library as a project, the other as a package), and the README of HPD-ML-NeuralNetworks as a program.
#
#   dotnet/eng/nuget/prove-ml-packages.sh
#
# It leaves the repository as it was. About 300 MB stay in the work folder.
#
# WORK           an empty folder to work in (default: a new temporary one)
# FRAMEWORKS     default: "net10.0 net11.0"
# CONSUMER_SDK   a dotnet to use the packages with, when it is not the one that packs, such as an older SDK
# AOT            true: also publish the programs as native code and run them. Needs clang or gcc (default: false)
# PACK           false: use the packages that an earlier run left in WORK (default: true)
# README         false: leave the README out (default: true)
set -euo pipefail

DOTNET_ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
REPO_ROOT="$(cd "$DOTNET_ROOT_DIR/.." && pwd)"
WORK="${WORK:-$(mktemp -d)}"
mkdir -p "$WORK"
WORK="$(cd "$WORK" && pwd)"
FRAMEWORKS="${FRAMEWORKS:-net10.0 net11.0}"
CONSUMER_SDK="${CONSUMER_SDK:-dotnet}"
VERSION="0.0.1-proof"
FEED="$WORK/feed"
SDK_VERSION="$("$CONSUMER_SDK" --list-sdks | tail -1 | cut -d' ' -f1)"
export MSBUILDDISABLENODEREUSE=1

mkdir -p "$FEED" "$WORK/use"

if [[ "${PACK:-true}" == "true" ]]; then
  echo "== Pack"
  # Packing rewrites this file. Afterwards it is as before, also when something fails, and with any change that you had made to it.
  LOCK="$REPO_ROOT/dotnet/shared/src/HPD-Events/packages.lock.json"
  cp -p "$LOCK" "$WORK/packages.lock.json.before"
  trap 'cp -p "$WORK/packages.lock.json.before" "$LOCK"' EXIT
  mapfile -t PROJECTS < <(grep -oE '"dotnet/HPD-ML\.Framework/src/[^"]+\.csproj"' "$REPO_ROOT/.github/workflows/publish-ml-nuget.yml" | tr -d '"')
  (cd "$REPO_ROOT" && dotnet/eng/nuget/validate-package-identities.sh "${PROJECTS[@]}")
  # HPD-Events is published by another workflow, but HPD-ML-Core depends on it.
  for project in dotnet/shared/src/HPD-Events/HPD-Events.csproj "${PROJECTS[@]}"; do
    echo "$project"
    dotnet pack "$REPO_ROOT/$project" -c Release -m:1 -o "$FEED" -v:q -nologo \
      -p:IsPackable=true -p:NuGetAudit=false -p:VersionPrefix="${VERSION%%-*}" -p:VersionSuffix="${VERSION#*-}"
  done
fi

cd "$WORK/use"
# Nothing may come from the repository, or from packages of an earlier run.
export NUGET_PACKAGES="$WORK/packages"
rm -rf "$NUGET_PACKAGES"/hpd-*
# Without these, MSBuild would take such files from a folder above.
for file in Directory.Build.props Directory.Build.targets Directory.Packages.props; do echo "<Project />" > "$file"; done
echo "{ \"sdk\": { \"version\": \"$SDK_VERSION\" } }" > global.json
cat > NuGet.config <<EOF
<configuration>
  <packageSources>
    <clear />
    <add key="proof" value="$FEED" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="proof"><package pattern="HPD-*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF

# project <name> <Exe|Library> <framework> <references as XML>
project() {
  mkdir -p "$1"
  cat > "$1/$1.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>$2</OutputType>
    <TargetFramework>$3</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <!-- Older .NET 10 SDKs, such as 10.0.116, give it by mistake for the params of extension members. -->
    <WarningsNotAsErrors>CS8620</WarningsNotAsErrors>
  </PropertyGroup>
  <ItemGroup>
    $4
  </ItemGroup>
</Project>
EOF
}
package() { echo "<PackageReference Include=\"$1\" Version=\"$VERSION\" />"; }

for framework in $FRAMEWORKS; do
  echo "== Use on $framework, SDK $SDK_VERSION"
  rm -rf Shop Train Load LoadPackage Readme "$NUGET_PACKAGES/hpd-proof-shop"

  # The library installs one package, and nothing else.
  project Shop Library "$framework" "$(package HPD-ML-NeuralNetworks)"
  cat > Shop/PriceNet.cs <<'EOF'
using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace Shop;

public partial class Matters : Module
{
    readonly Weight amount = new(Start.Ones);
    public override Tensor Forward(Tensor x) => x * amount.Of(x.Shape[^1]);
}

public partial class PriceNet(int size, bool deep) : Module
{
    readonly Matters matters = new();
    readonly Dense[] middle = deep ? [new(size), new(size)] : [new(size)];
    readonly Dense output = new(1);

    public override Tensor Forward(Tensor x)
    {
        x = Matters(x);
        foreach (var layer in middle) x = x | layer | Relu;
        return Output(x);
    }
}
EOF

  project Train Exe "$framework" "<ProjectReference Include=\"../Shop/Shop.csproj\" />$(package HPD-ML-Serialization-Zip)"
  cat > Train/Program.cs <<'EOF'
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks;
using HPD.ML.Serialization.Zip;
using Shop;

var data = Table.Read();
var model = ILearner.NeuralNetwork("Price", () => new PriceNet(8, deep: true), options: new() { Epochs = 40 }).Fit(data);
model.Save(args[0]);
Table.Show(model, data);
EOF

  # These programs never name PriceNet, and do not mention HPD-ML-NeuralNetworks either. They still need its generator, which
  # writes the code that makes the networks of a library known. It reaches them through the library.
  "$CONSUMER_SDK" pack Shop -c Release -o "$FEED" -v:q -nologo -p:PackageId=HPD-Proof-Shop -p:Version="$VERSION"
  project LoadPackage Exe "$framework" "$(package HPD-Proof-Shop)$(package HPD-ML-Serialization-Zip)"
  project Load Exe "$framework" "<ProjectReference Include=\"../Shop/Shop.csproj\" />$(package HPD-ML-Serialization-Zip)"
  tee Load/Program.cs > LoadPackage/Program.cs <<'EOF'
using HPD.ML.Abstractions;
using HPD.ML.Serialization.Zip;

Table.Show(IModel.Load(args[0]), Table.Read());
EOF

  cat > Table.cs <<'EOF'
using HPD.ML.Abstractions;
using HPD.ML.Core;

static class Table
{
    public static IDataHandle Read()
    {
        var random = new Random(1);
        float[][] rows = [.. Enumerable.Range(0, 64).Select(_ => new[] { random.NextSingle(), random.NextSingle() })];
        return InMemoryDataHandle.FromColumns(("Features", rows), ("Price", rows.Select(r => r[0] * 2 - r[1]).ToArray()));
    }

    public static void Show(IModel model, IDataHandle data)
    {
        using var row = model.Transform.Apply(data).GetCursor(["Price", "Score"]);
        double miss = 0;
        for (int i = 0; row.MoveNext(); i++)
        {
            float score = row.Current.GetValue<float>("Score");
            miss += Math.Abs(score - row.Current.GetValue<float>("Price")) / 64;
            if (i < 3) Console.WriteLine($"{score:R}");
        }
        Console.WriteLine(miss < 0.2 ? "It learned" : $"It did not learn: {miss} away on average");
    }
}
EOF
  for program in Train Load LoadPackage; do sed -i 's#</ItemGroup>#<Compile Include="../Table.cs" /></ItemGroup>#' "$program/$program.csproj"; done

  # check <what> <command to train> <commands to load>...
  check() {
    local what="$1" train="$2"
    shift 2
    $train model.hpdml > trained.txt
    grep -qx "It learned" trained.txt || { echo "FAILED: $what"; cat trained.txt; exit 1; }
    for load in "$@"; do
      $load model.hpdml > loaded.txt
      cmp trained.txt loaded.txt || { echo "FAILED: $what: $load"; cat trained.txt loaded.txt; exit 1; }
    done
    echo "OK: $what: trained, saved, and loaded with the same predictions"
  }

  run() { echo "$CONSUMER_SDK $1/bin/Release/$framework/$1.dll"; }
  for program in Train Load LoadPackage; do "$CONSUMER_SDK" build "$program" -c Release -v:q -nologo; done
  check "$framework" "$(run Train)" "$(run Load)" "$(run LoadPackage)"

  if [[ "${AOT:-false}" == "true" ]]; then
    for program in Train Load LoadPackage; do
      "$CONSUMER_SDK" publish "$program" -c Release -o "native/$framework/$program" -v:q -nologo -p:PublishAot=true -p:TreatWarningsAsErrors=false --use-current-runtime
    done
    check "$framework as native code" "native/$framework/Train/Train" "native/$framework/Load/Load" "native/$framework/LoadPackage/LoadPackage"
  fi

  if [[ "${README:-true}" == "true" ]]; then
    project Readme Exe "$framework" "$(package HPD-ML-NeuralNetworks)$(package HPD-ML-DataSources)$(package HPD-ML-Transforms)$(package HPD-ML-Serialization-Zip)"
    # Its examples are one program: first all usings, then the statements, then the classes.
    awk -v RS='\n```' '
      sub(/^csharp\n/, "") {
        code = $0 "\n"
        while (match(code, /(^|\n)using [^\n]*;/)) { usings = usings substr(code, RSTART, RLENGTH) "\n"; code = substr(code, 1, RSTART - 1) substr(code, RSTART + RLENGTH) }
        if (code ~ /(^|\n)public /) classes = classes code; else statements = statements code
      }
      END { print usings statements classes }' "$DOTNET_ROOT_DIR/HPD-ML.Framework/src/HPD.ML.NeuralNetworks/README.md" > Readme/Program.cs
    awk 'BEGIN { srand(1); split("Paris Rome Oslo", city, " "); print "Age,City,Left"
      for (i = 0; i < 200; i++) { age = 20 + int(rand() * 50); c = city[1 + int(rand() * 3)]; print age "," c "," (age > 45 && c != "Oslo" ? "true" : "false") } }' > Readme/customers.csv
    (cd Readme && "$CONSUMER_SDK" run -c Release)
    echo "OK: $framework: the README runs"
  fi
done
echo "All good. Packages and projects are in $WORK. They take about 300 MB, so delete the folder when you do not need it."
