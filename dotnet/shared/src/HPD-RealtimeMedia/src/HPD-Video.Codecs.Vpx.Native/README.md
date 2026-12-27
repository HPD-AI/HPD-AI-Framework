# HPD-Video.Codecs.Vpx.Native

libvpx 1.17.0 (VP8 encoder and decoder) for `HPD-Video.Codecs.Vpx`, built from the pinned
upstream source. With this package referenced, the VP8 provider loads the bundled library; no
system libvpx or library path is needed.

## Install

```bash
dotnet add package HPD-Video.Codecs.Vpx.Native
```

## Bundled runtimes

- macOS arm64 and x64
- Linux x64 and arm64 (glibc)
- Windows x64

## Building the libraries

```bash
dotnet run --file pack/prepare-libvpx.cs -- --output-root obj/VpxPack
```

The script downloads the `v1.17.0` release tarball, checks its pinned SHA-256, and builds it out
of tree with upstream's `configure` and `make`. `--source <dir>` builds a local libvpx v1.17.0
tree instead. It loads each library it can run to check its version and the encoder and decoder
ABIs, then writes `runtimes/<rid>/native`, `libvpx-manifest.json` and libvpx's notice files.

Run it on each platform into the same output root; the manifest merges. macOS builds both macOS
RIDs. Pass `--rid` to choose RIDs. Packing fails until every RID is staged.

| Host | Needs |
|---|---|
| Linux | gcc, make, perl, diffutils; nasm on x64 |
| macOS | Xcode command line tools, nasm (not Apple's) |
| Windows | MSYS2 with make, perl and diffutils; nasm on the Windows `PATH`; an x64 Visual Studio developer environment |

`--enable-shared` is not available for Windows, so `vpx.dll` is linked from a static build and
libvpx's export list. The default, `--windows-toolchain msvc`, uses MSBuild and `link` with the
static C runtime. `--windows-toolchain mingw` uses MSYS2's UCRT64 gcc instead
(`mingw-w64-ucrt-x86_64-gcc` and `mingw-w64-ucrt-x86_64-nasm`). `--msys <dir>` or `MSYS2_ROOT`
names the MSYS2 installation (default `C:\msys64`).
