#!/usr/bin/env bash
# Puts MLX's C interface (mlx-c) and what it needs into a folder. MLX itself is taken as Apple publishes it on PyPI;
# mlx-c, which is not published built, is built against it here. Everything is pinned by its SHA-256.
#   build-native.sh <folder>
# On macOS (arm64) the folder gets all that the NuGet package carries: libmlxc, libmlx, its Metal library and the
# licences. On Linux (x64) it gets what the tests need to run MLX on the CPU.
set -euo pipefail

mkdir -p "$1/licenses"
out=$(cd "$1" && pwd)
work="$out/work"
rm -rf "$work"
mkdir -p "$work"

case "$(uname -s)-$(uname -m)" in
  Darwin-arm64)
    wheel=https://files.pythonhosted.org/packages/77/24/7e5b7ed5d28abacab4577c7a8dd1fca6e9058504f5f95ae4333c09420e2e/mlx_metal-0.32.4-py3-none-macosx_14_0_arm64.whl
    wheel_sha=8019b2db622599267d66cc168b2f0dbf5af929790a6c3b3913e00eabc42a7947 ;;
  Linux-x86_64)
    wheel=https://files.pythonhosted.org/packages/a4/0f/1f3e0d30ccae2f7e9cd270633f8fd79d470248c07be3d501cebf9271783f/mlx_cpu-0.32.4-py3-none-manylinux_2_35_x86_64.whl
    wheel_sha=0e0a24fa2ce8b6b94d2e6a90604e8813aa8e29fcb918bb2aa01cfb6d133d8cee ;;
  *) echo "MLX is built here for macOS on arm64 and Linux on x64 only." >&2; exit 1 ;;
esac

# The version of mlx-c whose headers the declarations are written from (eng/HPD.ML.Native.CodeGen/repin.sh), v0.8.0.
commit=a26f2d584a14ec619ae8db9a09be03becd47598a

get() { # url sha256 file
  curl --proto '=https' -fsSL --retry 3 -o "$3" "$1"
  echo "$2  $3" | if command -v sha256sum >/dev/null; then sha256sum -c -; else shasum -a 256 -c -; fi
}

get "$wheel" "$wheel_sha" "$work/mlx.whl"
get "https://github.com/ml-explore/mlx-c/archive/$commit.tar.gz" \
  b2cd55408fb15e5cf44c622355ff3445b58fb835f691db07d620047dff24548c "$work/mlxc.tar.gz"
# The wheel stays where it is on Linux: libmlxc finds libmlx there.
rm -rf "$out/mlx-wheel"
mkdir -p "$out/mlx-wheel" "$work/mlxc"
unzip -q "$work/mlx.whl" -d "$out/mlx-wheel"
tar -xzf "$work/mlxc.tar.gz" -C "$work/mlxc" --strip-components=1
mlx="$out/mlx-wheel/mlx"

if [ "$(uname -s)" = Darwin ]; then
  # The wheel names the frameworks by where they were on the machine that built it.
  sed -i '' "s|/Applications/[^;\"]*/SDKs/MacOSX[^/;\"]*\.sdk|$(xcrun --show-sdk-path)|g" "$mlx/share/cmake/MLX/MLXTargets.cmake"
  platform=(-DCMAKE_OSX_ARCHITECTURES=arm64 -DCMAKE_OSX_DEPLOYMENT_TARGET=14.0 -DCMAKE_INSTALL_RPATH=@loader_path)
  built=libmlxc.dylib
else
  platform=("-DCMAKE_INSTALL_RPATH=$mlx/lib")
  built=libmlxc.so
fi

cmake -S "$work/mlxc" -B "$work/build" -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON -DMLX_C_USE_SYSTEM_MLX=ON \
  -DMLX_C_BUILD_EXAMPLES=OFF "-DMLX_DIR=$mlx/share/cmake/MLX" -DCMAKE_BUILD_WITH_INSTALL_RPATH=ON "${platform[@]}"
cmake --build "$work/build" --parallel 4
cp "$work/build/$built" "$out/"

cp "$work/mlxc/LICENSE" "$out/licenses/mlx-c.txt"
cp "$out"/mlx-wheel/*.dist-info/licenses/LICENSE "$out/licenses/mlx.txt"
# What is built into libmlx beside MLX. PocketFFT's and metal-cpp's terms are in the first of these.
get https://raw.githubusercontent.com/ml-explore/mlx/v0.32.4/ACKNOWLEDGMENTS.md \
  f0c28f5bccbbf37e1a6cb9d0fc1b34a46901788770bd5b5d654dd78854da60c4 "$out/licenses/mlx-third-party.txt"
get https://raw.githubusercontent.com/fmtlib/fmt/12.1.0/LICENSE \
  07580f2a3b35709ce703d523f447b242f6dfec7582a8c0df102c7fa2849375f8 "$out/licenses/fmt.txt"
get https://raw.githubusercontent.com/nlohmann/json/v3.11.3/LICENSE.MIT \
  86b998c792894ccb911a1cb7994f7a9652894e7a094c0b5e45be2f553f45cf14 "$out/licenses/json.txt"
get https://raw.githubusercontent.com/antirez/gguf-tools/8fa6eb65236618e28fd7710a0fba565f7faa1848/LICENSE \
  7cce16d2bf2e2ce6a7d70b5ecd5fb43c6409a97aa0750ff75c11823e6e8c9d05 "$out/licenses/gguflib.txt"

if [ "$(uname -s)" = Darwin ]; then
  cp "$mlx/lib/libmlx.dylib" "$mlx/lib/mlx.metallib" "$out/"
  # The package is made from this folder, and needs none of this.
  rm -rf "$out/mlx-wheel"
fi
rm -rf "$work"
