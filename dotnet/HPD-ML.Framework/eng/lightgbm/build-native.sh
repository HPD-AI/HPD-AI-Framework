#!/usr/bin/env bash
# Builds LightGBM's native library for the platforms its NuGet package has none for: osx-arm64 and linux-arm64.
#
#   build-native.sh <output directory>
#
# Writes <output>/runtimes/<rid>/native/lib_lightgbm.{so,dylib} and <output>/notices/<rid>.txt. HPD-ML-LightGBM takes
# both from artifacts/lightgbm, and copies the library next to the tests.
#
# The OpenMP runtime, LLVM's libomp, is built here from source and linked into the library, so that nothing has to be
# installed where it runs.
#   macOS  Needs Xcode's command line tools, CMake, Python and Perl.
#   Linux  Built in a manylinux2014 container (glibc 2.17). Needs Docker. With HPD_LIGHTGBM_NO_CONTAINER=1 it builds
#          with the compiler at hand (CC, CXX) and needs that compiler's glibc to be old enough. GCC's own libgomp is
#          not linked in because manylinux has it only as position dependent code; libomp has GCC's entry points too.
set -euo pipefail

# LightGBM 4.7.0, the version the LightGBM NuGet package of the other platforms has. The commit pins its submodules too.
LIGHTGBM_COMMIT=8f7036f03627054d5a54a6f965b13f4b9ff2cb63
# LLVM 20.1.8, for libomp. Not older than the compiler that builds with it, or functions it calls are missing.
LLVM_COMMIT=87f0227cb60147a26a1eeb4fb06e3b505e9c7261
MACOS_TARGET=12.0
GLIBC_MAX=2.17
IMAGE_aarch64=quay.io/pypa/manylinux2014_aarch64@sha256:e4d7d26b1d37a6b0d7a81375578c40f30caeed714f4c4e4ef0d2bce2468dc8db

fail() { echo "build-native.sh: $*" >&2; exit 1; }
jobs() { getconf _NPROCESSORS_ONLN; }

# fetch <directory> <repository> <commit> [sparse directories...]
fetch() {
    local dir=$1 url=$2 commit=$3
    shift 3
    git init -q "$dir"
    git -C "$dir" remote add origin "$url"
    if (($#)); then git -C "$dir" sparse-checkout set "$@"; fi
    git -C "$dir" fetch -q --depth 1 --filter=blob:none origin "$commit"
    git -C "$dir" checkout -q FETCH_HEAD
    [[ $(git -C "$dir" rev-parse HEAD) == "$commit" ]] || fail "$url is not at $commit"
}

notice() { # notice <title> <file>
    printf '\n==== %s ====\n\n' "$1"
    cat "$2"
}

notices() { # notices <LightGBM source>
    echo "Licences of the code built into lib_lightgbm, from LightGBM's source at commit $LIGHTGBM_COMMIT."
    notice "LightGBM (MIT), https://github.com/microsoft/LightGBM" "$1/LICENSE"
    notice "fmt, https://github.com/fmtlib/fmt" "$1/external_libs/fmt/LICENSE"
    notice "fast_double_parser, https://github.com/lemire/fast_double_parser" "$1/external_libs/fast_double_parser/LICENSE"
    notice "Eigen (MPL 2.0), source at https://gitlab.com/libeigen/eigen" "$1/external_libs/eigen/COPYING.MPL2"
    notice "Apache Arrow nanoarrow (Apache 2.0), https://github.com/apache/arrow-nanoarrow" "$1/external_libs/nanoarrow/LICENSE.txt"
    notice "nanoarrow NOTICE" "$1/external_libs/nanoarrow/NOTICE.txt"
}

# build_libomp <LLVM source> <build directory> <install directory> [CMake options...]
build_libomp() {
    local src=$1 build=$2 prefix=$3
    shift 3
    cmake -S "$src/openmp" -B "$build" -DCMAKE_BUILD_TYPE=Release -DCMAKE_INSTALL_PREFIX="$prefix" \
        -DCMAKE_INSTALL_LIBDIR=lib -DCMAKE_POSITION_INDEPENDENT_CODE=ON -DOPENMP_STANDALONE_BUILD=ON \
        -DOPENMP_ENABLE_LIBOMPTARGET=OFF -DLIBOMP_ENABLE_SHARED=OFF -DLIBOMP_INSTALL_ALIASES=OFF \
        -DLIBOMP_OMPT_SUPPORT=OFF "$@"
    cmake --build "$build" -j "$(jobs)"
    cmake --install "$build"
}

# Linux, inside the container or with HPD_LIGHTGBM_NO_CONTAINER. The sources are already in place.
compile_linux() { # compile_linux <directory with the sources, LightGBM and llvm>
    local work=$1 src=$1/LightGBM build=$1/build lib
    build_libomp "$work/llvm" "$work/omp-build" "$work/omp"
    # libomp under the name of GCC's runtime, in a directory searched first: the -fopenmp of the link step finds it.
    mkdir -p "$work/gomp"
    cp "$work/omp/lib/libomp.a" "$work/gomp/libgomp.a"
    cmake -S "$src" -B "$build" -DCMAKE_BUILD_TYPE=Release -DUSE_OPENMP=ON \
        -DOpenMP_C_FLAGS=-fopenmp -DOpenMP_CXX_FLAGS=-fopenmp \
        -DOpenMP_C_LIB_NAMES=gomp -DOpenMP_CXX_LIB_NAMES=gomp \
        -DOpenMP_gomp_LIBRARY="$work/gomp/libgomp.a" \
        -DCMAKE_SHARED_LINKER_FLAGS="-L$work/gomp -Wl,--exclude-libs,ALL" -DCMAKE_CXX_STANDARD_LIBRARIES="-lpthread -ldl"
    cmake --build "$build" --target _lightgbm -j "$(jobs)"
    lib=$src/lib_lightgbm.so
    "${STRIP:-strip}" --strip-unneeded "$lib"

    local dynamic symbols newest
    dynamic=$("${READELF:-readelf}" -d "$lib")
    grep NEEDED <<<"$dynamic"
    ! grep -Eq 'NEEDED.*lib(g|i)?omp' <<<"$dynamic" || fail "$lib still needs an OpenMP library"
    symbols=$("${READELF:-readelf}" --dyn-syms -W "$lib")
    newest=$(grep -o 'GLIBC_[0-9.]*' <<<"$symbols" | sed 's/GLIBC_//' | sort -Vu | tail -1)
    echo "Newest glibc symbol version: $newest"
    [[ $(printf '%s\n' "$newest" "$GLIBC_MAX" | sort -V | tail -1) == "$GLIBC_MAX" ]] \
        || fail "$lib needs glibc $newest, more than $GLIBC_MAX"
}

if [[ ${1:-} == --compile-linux ]]; then
    compile_linux "$2"
    exit
fi

[[ $# == 1 ]] || fail "usage: build-native.sh <output directory>"
mkdir -p "$1"
out=$(cd "$1" && pwd)
script=$(cd "$(dirname "$0")" && pwd)/$(basename "$0")
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

src=$work/LightGBM
fetch "$src" https://github.com/microsoft/LightGBM "$LIGHTGBM_COMMIT"
git -C "$src" submodule update -q --init --depth 1 \
    external_libs/eigen external_libs/fmt external_libs/fast_double_parser external_libs/nanoarrow

llvm=$work/llvm
fetch "$llvm" https://github.com/llvm/llvm-project "$LLVM_COMMIT" openmp cmake

case $(uname -s) in
Darwin)
    rid=osx-arm64
    [[ $(uname -m) == arm64 ]] || fail "osx-x64 comes from the LightGBM NuGet package; this builds on Apple Silicon"
    export MACOSX_DEPLOYMENT_TARGET=$MACOS_TARGET

    build_libomp "$llvm" "$work/omp-build" "$work/omp" \
        -DCMAKE_OSX_ARCHITECTURES=arm64 -DCMAKE_OSX_DEPLOYMENT_TARGET=$MACOS_TARGET

    omp_flags="-Xclang -fopenmp -I$work/omp/include"
    # Only the C API is exported, so libomp's symbols cannot mix with those of another copy in the process.
    cmake -S "$src" -B "$work/build" -DCMAKE_BUILD_TYPE=Release -DUSE_OPENMP=ON -DUSE_HOMEBREW_FALLBACK=OFF \
        -DCMAKE_OSX_ARCHITECTURES=arm64 -DCMAKE_OSX_DEPLOYMENT_TARGET=$MACOS_TARGET \
        -DOpenMP_C_FLAGS="$omp_flags" -DOpenMP_CXX_FLAGS="$omp_flags" \
        -DOpenMP_C_LIB_NAMES=omp -DOpenMP_CXX_LIB_NAMES=omp -DOpenMP_omp_LIBRARY="$work/omp/lib/libomp.a" \
        -DCMAKE_SHARED_LINKER_FLAGS="-Wl,-exported_symbol,_LGBM_*"
    cmake --build "$work/build" --target _lightgbm -j "$(jobs)"
    lib=$src/lib_lightgbm.dylib
    install_name_tool -id @rpath/lib_lightgbm.dylib "$lib"
    strip -x "$lib"
    codesign --force --sign - "$lib"

    # Nothing but what macOS itself has.
    otool -L "$lib"
    if otool -L "$lib" | tail -n +3 | grep -Ev '^[[:space:]]+(/usr/lib/|/System/)'; then
        fail "$lib needs a library that is not part of macOS"
    fi
    ;;
Linux)
    machine=$(${CC:-gcc} -dumpmachine 2>/dev/null || uname -m)
    [[ ${HPD_LIGHTGBM_NO_CONTAINER:-} ]] || machine=$(uname -m)
    case $machine in
    aarch64*) rid=linux-arm64 ;;
    *) fail "linux-x64 comes from the LightGBM NuGet package; this builds for arm64, not $machine" ;;
    esac
    if [[ ${HPD_LIGHTGBM_NO_CONTAINER:-} ]]; then
        compile_linux "$work"
    else
        cp "$script" "$work/build-native.sh"
        docker run --rm --user "$(id -u):$(id -g)" -v "$work:$work" "$IMAGE_aarch64" \
            bash "$work/build-native.sh" --compile-linux "$work"
    fi
    lib=$src/lib_lightgbm.so
    ;;
*)
    fail "no build for $(uname -s)"
    ;;
esac

mkdir -p "$out/runtimes/$rid/native" "$out/notices"
cp "$lib" "$out/runtimes/$rid/native/"
{
    notices "$src"
    notice "LLVM OpenMP runtime, libomp (Apache 2.0 with LLVM exceptions), commit $LLVM_COMMIT" "$llvm/openmp/LICENSE.TXT"
} >"$out/notices/$rid.txt"
echo "Built $out/runtimes/$rid/native/$(basename "$lib")"
