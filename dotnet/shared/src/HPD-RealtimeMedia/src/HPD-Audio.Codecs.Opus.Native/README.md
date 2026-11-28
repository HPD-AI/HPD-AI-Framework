# HPD-Audio.Codecs.Opus.Native

libopus 1.5.2 for `HPD-Audio.Codecs.Opus`, built from the pinned upstream source. With this
package referenced, `LibOpusCodecProviderFactory.TryCreate(null, ...)` loads the bundled
library; no system libopus or library path is needed.

## Bundled runtimes

- macOS arm64 and x64
- Linux x64 and arm64 (glibc)
- Windows x64

## Building the libraries

```bash
dotnet run --file pack/prepare-libopus.cs -- --output-root obj/OpusPack
```

The script downloads `opus-1.5.2.tar.gz`, checks its published SHA-256, and compiles it with
the host's C compiler using upstream's `Makefile.unix` sources and defines (floating point,
`USE_ALLOCA`). It loads each library it can run to check it reports `libopus 1.5.2`, then
writes `runtimes/<rid>/native` and `libopus-manifest.json` with every digest.

Run it on each platform into the same output root; the manifest merges. macOS builds both
macOS RIDs. On Windows run it from a Visual Studio developer prompt (`cl`). Pass `--cc` for
another compiler and `--rid` to choose RIDs. Packing fails until every RID is staged.
