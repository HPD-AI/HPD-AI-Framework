#!/usr/bin/env bash
# Builds what HPD-Environment.Sandboxing.Programs puts into a container or virtual machine to run sandboxes there, for both architectures, on any Linux machine
# with clang, lld and the .NET SDK: hpd-sandbox-helper (Native AOT), hpd-sandbox-run, hpd-sandbox-init and bubblewrap. All are static, so
# they run in every Linux image.
#   build-sandbox-helper.sh [x64|arm64]...     both when none is named
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
output="$root/src/HPD-Environment.Sandboxing.Programs/helpers"
cache="${HPD_BUILD_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/hpd/sandbox-helper}"

alpine=https://dl-cdn.alpinelinux.org/alpine/v3.20/main
bubblewrap=0.13.1
bubblewrap_source=https://snapshot.debian.org/file/4b4305db08b9a154e05960b75e24275c89cf2fcd
bubblewrap_sha256=0e85c8702248b8dd64144f594147553650cdd0e4c951690345faace79c217c4d

# The C library, compiler support, kernel headers and libcap the programs are built from.
packages() {
    case "$1" in
        x86_64) cat <<'END'
e9cca1709f3a740976f22cc27b825261de062d97e7de2d08c41243017c389338 musl-dev-1.2.5-r4
f3c6095905cbe31d77ac7e3ba3397058b952751d0dd6b0511e8baa464ef0fa99 gcc-13.2.1_git20240309-r1
eac03f9d5ac52a86734f73bb444272aebf323e6dc03e9b69f87545f9da122f8a linux-headers-6.6-r0
c7ddb7652b1c6036b93c87b1efe4e9d6c041e9dd1f83dafd9c7613ba01b8804d libcap-dev-2.78-r0
b7aa1f2a17184da4022775c36ff6650e4b082aeb6ee2475eb0d97f77ec96b945 libcap-static-2.78-r0
END
        ;;
        aarch64) cat <<'END'
54c60103a486d0d54263289fd0bf89b490514e04b74d5228c346c78089d587e4 musl-dev-1.2.5-r4
07ca04d225d3b8a36fb6f215650d2c2d4714d6b5e14bda568abd17176e6a3ad2 gcc-13.2.1_git20240309-r1
bc25332bdecc5327393b7cdb626d81250e17bcb387005ec6d52d3fa09b6cac1b linux-headers-6.6-r0
a286b6b2a4b613866823f6cfa0deff8cd11e08be3e3f76efe103634f90914449 libcap-dev-2.78-r0
9f5499c3d9cbe6b92ee9906e4e1fa4283e5b5e635fe7f8f5217b4d37a0c3906e libcap-static-2.78-r0
END
        ;;
    esac
}

download() { # URL SHA256 FILE
    if [ ! -f "$3" ]; then
        curl -fsSL --retry 3 -o "$3.part" "$1"
        echo "$2  $3.part" | sha256sum --check --quiet
        mv "$3.part" "$3"
    fi
}

sysroot() { # ARCHITECTURE
    local directory="$cache/$1"
    if [ ! -f "$directory/complete" ]; then
        rm -rf "$directory" && mkdir -p "$directory/packages" "$directory/root"
        packages "$1" | while read -r sha256 package; do
            download "$alpine/$1/$package.apk" "$sha256" "$directory/packages/$package"
            # Only the compiler's libraries are of use here.
            case "$package" in gcc-*) only=(--wildcards 'usr/lib/gcc/*/*/crt*' 'usr/lib/gcc/*/*/libgcc*') ;; *) only=() ;; esac
            tar xzf "$directory/packages/$package" -C "$directory/root" --warning=no-unknown-keyword "${only[@]}"
        done
        rm -r "$directory/packages"
        # The name by which clang looks for them.
        ln -s "$1-alpine-linux-musl" "$directory/root/usr/lib/gcc/$1-linux-musl"
        touch "$directory/complete"
    fi
    echo "$directory/root"
}

build() { # x64|arm64
    local architecture; case "$1" in x64) architecture=x86_64 ;; arm64) architecture=aarch64 ;; *) echo "Unknown architecture '$1'." >&2; exit 2 ;; esac
    local system; system="$(sysroot "$architecture")"
    local work; work="$(mktemp -d)"
    local compile=(clang "--target=$architecture-linux-musl" "--sysroot=$system" -fuse-ld=lld -static -O2 -s)

    download "$bubblewrap_source" "$bubblewrap_sha256" "$cache/bubblewrap-$bubblewrap.tar.xz"
    tar xJf "$cache/bubblewrap-$bubblewrap.tar.xz" -C "$work"
    local source="$work/bubblewrap-$bubblewrap"
    echo "#define PACKAGE_STRING \"bubblewrap $bubblewrap\"" > "$source/config.h"
    mkdir "$work/out"
    "${compile[@]}" -w -D_GNU_SOURCE "-I$source" -o "$work/out/bwrap" \
        "$source"/{bubblewrap,bind-mount,chroot_realpath,network,safe_openat,utils}.c -lcap
    cp "$source/COPYING" "$work/out/bwrap.LICENSE"

    "${compile[@]}" -Wall -Wextra -Werror -pthread -o "$work/out/hpd-sandbox-init" "$root/src/HPD-Environment.Sandboxing/Platforms/Linux/Native/hpd-sandbox-init.c"
    "${compile[@]}" -Wall -Wextra -Werror -o "$work/out/hpd-sandbox-run" "$root/src/HPD-Environment.Sandboxing.Helper/Native/hpd-sandbox-run.c"

    dotnet publish "$root/src/HPD-Environment.Sandboxing.Helper" -c Release -r "linux-musl-$1" --nologo -v:q -o "$work/helper" \
        -p:PublishAot=true -p:StaticExecutable=true -p:LinkerFlavor=lld "-p:SysRoot=$system"
    cp "$work/helper/hpd-sandbox-helper" "$work/out/"

    rm -rf "${output:?}/linux-$1" && mkdir -p "$output"
    chmod 755 "$work/out"
    mv "$work/out" "$output/linux-$1"
    rm -rf "$work"
    ls -l "$output/linux-$1"
}

for architecture in "${@:-x64 arm64}"; do
    for one in $architecture; do build "$one"; done
done
