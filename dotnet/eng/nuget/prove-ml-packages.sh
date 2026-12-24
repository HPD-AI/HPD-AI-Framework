#!/usr/bin/env bash
# Proves that the HPD-ML packages are enough for a user who has nothing else.
#
# It packs the projects of .github/workflows/publish-ml-nuget.yml with the same options, and then uses the packages from new
# projects outside the repository: a library with a network, a program that trains and saves, two programs that load the model and never
# name the network (one uses the library as a project, the other as a package), the same with photos and texts, and as programs the READMEs
# of HPD-ML-NeuralNetworks, HPD-ML-Images and HPD-ML-Text.
#
#   dotnet/eng/nuget/prove-ml-packages.sh
#
# It leaves the repository as it was. About 1 GB stays in the work folder.
#
# WORK           an empty folder to work in (default: a new temporary one)
# FRAMEWORKS     default: "net10.0 net11.0"
# CONSUMER_SDK   a dotnet to use the packages with, when it is not the one that packs, such as an older SDK
# AOT            true: also publish the programs as native code and run them. Needs clang or gcc (default: false)
# PACK           false: use the packages that an earlier run left in WORK (default: true)
# README         false: leave the READMEs out (default: true)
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
  rm -rf Shop Train Load LoadPackage Gallery TrainGallery LoadGallery Readme* "$NUGET_PACKAGES/hpd-proof-shop"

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

    // Photos of one pixel, as they would be in a file. The price is how red they are, and 1 more for the word "large".
    public static IDataHandle Posts()
    {
        var random = new Random(1);
        byte[] reds = new byte[64];
        random.NextBytes(reds);
        bool[] large = [.. reds.Select(_ => random.Next(2) == 1)];
        return InMemoryDataHandle.FromColumns(
            ("File", reds.Select(red => (byte[])[
                (byte)'B', (byte)'M', 58, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0,
                40, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 24, 0, .. new byte[4], 4, .. new byte[19], 50, 50, red, 0]).ToArray()),
            ("Text", large.Select(l => l ? "A large one" : "A small one!").ToArray()),
            ("Price", reds.Zip(large, (red, l) => red / 255f + (l ? 1 : 0)).ToArray()));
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

  # A second library, with photos and texts. The program that loads its model mentions none of these packages.
  project Gallery Library "$framework" "$(package HPD-ML-Images)$(package HPD-ML-Text)$(package HPD-ML-NeuralNetworks)"
  cat > Gallery/PostNet.cs <<'EOF'
using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace Gallery;

public partial class PostNet(int words) : Module
{
    readonly Embedding meaning = new(words, 4);
    readonly RandomFlip flip = new();
    readonly Conv2D look = new(4);
    readonly Dense output = new(1);

    public Tensor Forward(Tensor photo, Tensor words) => Concat(1, photo | flip | look | Relu | Flatten, Mean(Meaning(words), 1) | Flatten) | output;
}
EOF
  project TrainGallery Exe "$framework" "<ProjectReference Include=\"../Gallery/Gallery.csproj\" />$(package HPD-ML-Serialization-Zip)"
  cat > TrainGallery/Program.cs <<'EOF'
using Gallery;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Images;
using HPD.ML.NeuralNetworks;
using HPD.ML.Serialization.Zip;
using HPD.ML.Text;

var data = Table.Posts();
var model = (ITransform.LoadImage("File", width: 4, height: 4)
    | ILearner.Words("Text", max: 10)
    | ILearner.NeuralNetwork("Price", () => new PostNet(10), features: ["Photo", "Words"], options: new() { Epochs = 60, LearningRate = 0.01f }))
    .Fit(data);
model.Save(args[0]);
Table.Show(model, data);
EOF
  project LoadGallery Exe "$framework" "<ProjectReference Include=\"../Gallery/Gallery.csproj\" />$(package HPD-ML-Serialization-Zip)"
  cat > LoadGallery/Program.cs <<'EOF'
using HPD.ML.Abstractions;
using HPD.ML.Serialization.Zip;

Table.Show(IModel.Load(args[0]), Table.Posts());
EOF
  for program in TrainGallery LoadGallery; do
    sed -i 's#</ItemGroup>#<Compile Include="../Table.cs" /></ItemGroup>#' "$program/$program.csproj"
    "$CONSUMER_SDK" build "$program" -c Release -v:q -nologo
  done
  check "$framework, photos and texts" "$(run TrainGallery)" "$(run LoadGallery)"

  # Without the package, the message says which one is missing.
  if $(run Load) model.hpdml > missing.txt 2>&1 || ! grep -q "dotnet add package HPD-ML-Images" missing.txt; then
    echo "FAILED: $framework: no clear message about a missing package"; cat missing.txt; exit 1
  fi

  if [[ "${AOT:-false}" == "true" ]]; then
    for program in Train Load LoadPackage TrainGallery LoadGallery; do
      "$CONSUMER_SDK" publish "$program" -c Release -o "native/$framework/$program" -v:q -nologo -p:PublishAot=true -p:TreatWarningsAsErrors=false --use-current-runtime
    done
    check "$framework as native code" "native/$framework/Train/Train" "native/$framework/Load/Load" "native/$framework/LoadPackage/LoadPackage"
    check "$framework as native code, photos and texts" "native/$framework/TrainGallery/TrainGallery" "native/$framework/LoadGallery/LoadGallery"
  fi

  # The columns of a file are known when the program is built, and known again after the file changed.
  rm -rf Columns
  project Columns Exe "$framework" "$(package HPD-ML-DataSources)"
  echo 'Size,Price' > Columns/houses.csv
  cat > Columns/Program.cs <<'EOF'
using HPD.ML.DataSources;

Console.WriteLine(House.Price);

[CsvColumns("houses.csv")]
static partial class House;
EOF
  "$CONSUMER_SDK" build Columns -c Release -v:q -nologo
  [[ "$($(run Columns))" == "Price" ]] || { echo "FAILED: $framework: [CsvColumns]"; exit 1; }
  echo 'Size,Cost' > Columns/houses.csv
  if "$CONSUMER_SDK" build Columns -c Release -v:q -nologo > columns.txt 2>&1 || ! grep -q "'House' does not contain a definition for 'Price'" columns.txt; then
    echo "FAILED: $framework: a column that is gone still compiles"; cat columns.txt; exit 1
  fi
  echo "OK: $framework: columns are checked when a program is built"

  # readme <short name of the package> <other packages>: its examples are one program: first all usings, then the statements, then the classes.
  readme() {
    local name="$1" references=""
    for id in "$@"; do references+="$(package "HPD-ML-$id")"; done
    project "Readme$name" Exe "$framework" "$references"
    awk -v RS='\n```' '
      sub(/^csharp\n/, "") {
        code = $0 "\n"
        while (match(code, /(^|\n)using [^\n]*;/)) { usings = usings substr(code, RSTART, RLENGTH) "\n"; code = substr(code, 1, RSTART - 1) substr(code, RSTART + RLENGTH) }
        if (code ~ /(^|\n)public /) classes = classes code; else statements = statements code
      }
      END { print usings statements classes }' "$DOTNET_ROOT_DIR/HPD-ML.Framework/src/HPD.ML.$name/README.md" > "Readme$name/Program.cs"
    (cd "Readme$name" && "$CONSUMER_SDK" run -c Release)
    echo "OK: $framework: the README of HPD-ML-$name runs"
  }

  if [[ "${README:-true}" == "true" ]]; then
    mkdir -p ReadmeNeuralNetworks ReadmeText ReadmeImages/photos/{cats,dogs}
    awk 'BEGIN { srand(1); split("Paris Rome Oslo", city, " "); print "Age,City,Left"
      for (i = 0; i < 200; i++) { age = 20 + int(rand() * 50); c = city[1 + int(rand() * 3)]; print age "," c "," (age > 45 && c != "Oslo" ? "true" : "false") } }' > ReadmeNeuralNetworks/customers.csv
    awk 'BEGIN { print "Review,Liked"; for (i = 0; i < 100; i++) print (i % 2 ? "A lovely film,true" : "Not my film,false") }' > ReadmeText/reviews.csv
    printf '[PAD]\n[UNK]\n[CLS]\n[SEP]\n[MASK]\nfilm\n' > ReadmeText/vocab.txt
    # Photos of one pixel, red or blue. What is in a file decides how it is read, and not its name.
    pixel() { printf "BM\x3a\0\0\0\0\0\0\0\x36\0\0\0\x28\0\0\0\x01\0\0\0\x01\0\0\0\x01\0\x18\0\0\0\0\0\x04\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0$1\0"; }
    for i in 1 2 3 4 5 6 7 8 9; do
      pixel "\\x0$i\\x10\\xe$i" > "ReadmeImages/photos/cats/$i.jpg"
      pixel "\\xe$i\\x10\\x0$i" > "ReadmeImages/photos/dogs/$i.jpg"
    done
    cp ReadmeImages/photos/cats/5.jpg ReadmeImages/new.jpg
    readme NeuralNetworks DataSources Transforms Serialization-Zip
    readme Images NeuralNetworks Transforms Serialization-Zip | tee readme.txt
    grep -qx cats readme.txt
    readme Text NeuralNetworks DataSources Serialization-Zip | tee readme.txt
    grep -qx "Liked it" readme.txt
  fi
done
echo "All good. Packages and projects are in $WORK. They take about 1 GB, so delete the folder when you do not need it."
