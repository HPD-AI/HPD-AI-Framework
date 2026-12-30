#!/usr/bin/env bash
# The only way the pinned headers change. Set the versions below, run this, and commit what changed.
# It downloads from the projects' own sources, rewrites Headers and SOURCES.lock, compares our MKL declarations with
# Intel's headers (which are read and thrown away) and runs the code generation tool.
# Needs curl, tar, python3, sha256sum and the .NET SDK.
set -euo pipefail

# The XLA commit that the latest jaxlib release is built with (MODULE.bazel of jax-ml/jax at its tag), so that released
# plugins are not older than the header.
XLA_COMMIT=b154f08806fae95cdfba6c91c33957ce190d6003 # jax 0.12.2
MLXC_COMMIT=a26f2d584a14ec619ae8db9a09be03becd47598a # mlx-c v0.8.0
MKL_VERSION=2026.3.0 # mkl-include on PyPI, published by Intel

tool=$(cd "$(dirname "$0")" && pwd)
headers=$tool/Headers
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir "$work/pjrt" "$work/mlx" "$work/mkl" "$work/intel"
get() { curl --fail --silent --show-error --location --output "$2" "$1"; }

xla=https://raw.githubusercontent.com/openxla/xla/$XLA_COMMIT
get "$xla/xla/pjrt/c/pjrt_c_api.h" "$work/pjrt/pjrt_c_api.h"
get "$xla/LICENSE" "$work/pjrt/LICENSE"

get "https://github.com/ml-explore/mlx-c/archive/$MLXC_COMMIT.tar.gz" "$work/mlx.tar.gz"
tar -xzf "$work/mlx.tar.gz" -C "$work/mlx" --strip-components=1
# The MLX release that this mlx-c is built against: what an engine compares the loaded library with.
mlx_version=$(sed -n 's/^ *GIT_TAG v\([0-9.]*\)).*/\1/p' "$work/mlx/CMakeLists.txt" | head -n 1)

rm -rf "$headers/pjrt" "$headers/mlx"
mkdir -p "$headers/pjrt/xla/pjrt/c" "$headers/mlx/mlx/c"
cp "$work/pjrt/pjrt_c_api.h" "$headers/pjrt/xla/pjrt/c/"
cp "$work/pjrt/LICENSE" "$headers/pjrt/"
cp "$work"/mlx/mlx/c/*.h "$headers/mlx/mlx/c/"
cp "$work/mlx/LICENSE" "$headers/mlx/"

define() { sed -n "s/^#define $1 \([0-9]*\).*/\1/p" "$headers/pjrt/xla/pjrt/c/pjrt_c_api.h"; }
pjrt_version=$(define PJRT_API_MAJOR).$(define PJRT_API_MINOR)

{
  echo "# SHA-256 file source commit. Written by repin.sh, the only way these headers change."
  echo "version pjrt $pjrt_version"
  echo "version mlx $mlx_version"
  echo "version mkl ${MKL_VERSION%.*}"
  (cd "$headers" && find . -type f ! -name SOURCES.lock ! -name .gitattributes | sed 's|^\./||' | LC_ALL=C sort) |
  while read -r file; do
    case $file in
      pjrt/*) commit=$XLA_COMMIT; source=https://github.com/openxla/xla/blob/$commit/${file#pjrt/} ;;
      mlx/*) commit=$MLXC_COMMIT; source=https://github.com/ml-explore/mlx-c/blob/$commit/${file#mlx/} ;;
      mkl/hpd_mkl.h) commit=-; source=written-by-HPD-ML ;;
      *) echo "Do not know where $file is from." >&2; exit 1 ;;
    esac
    echo "$(sha256sum "$headers/$file" | cut -d' ' -f1) $file $source $commit"
  done
} > "$work/SOURCES.lock"
cp "$work/SOURCES.lock" "$headers/SOURCES.lock"

# Intel's headers: its licence does not clearly allow keeping them here.
get "https://pypi.org/pypi/mkl-include/$MKL_VERSION/json" "$work/mkl.json"
python3 -I - "$work/mkl.json" "$work/intel" <<'PY'
import hashlib, io, json, os, sys, urllib.request, zipfile
wheel = next(f for f in json.load(open(sys.argv[1]))["urls"] if "manylinux" in f["filename"])
data = urllib.request.urlopen(wheel["url"]).read()
if hashlib.sha256(data).hexdigest() != wheel["digests"]["sha256"]:
    sys.exit("The mkl-include download does not have the SHA-256 PyPI gives.")
archive = zipfile.ZipFile(io.BytesIO(data))
for name in archive.namelist():
    folder, _, file = name.rpartition("/")
    if folder.endswith(".data/data/include") and file.endswith(".h"):
        with open(os.path.join(sys.argv[2], file), "wb") as out:
            out.write(archive.read(name))
PY

cd "$tool/../.."
dotnet run --project "$tool" -- --check-mkl "$work/intel"
dotnet run --project "$tool"
