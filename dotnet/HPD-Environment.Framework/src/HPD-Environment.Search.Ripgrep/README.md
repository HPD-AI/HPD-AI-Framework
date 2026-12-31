# HPD Environment Search Ripgrep

This package has verified ripgrep binaries, and offers them as a program of an
environment. `LocalEnvironment`, `DockerEnvironment` and
`AppleVirtualizationEnvironment` have it from the start, as `rg`: agents can use
it in their commands, and the search of the workspace file store starts it by
name in the sandbox of whoever searches.

```csharp
environment.Programs["rg"] = "/usr/local/bin/rg";  // another one
environment.Programs.Remove("rg");                 // none
```

Without it the search reads the files itself. It finds the same, more slowly.

## Bundled Targets

- macOS arm64 and x64
- Linux x64, statically linked musl build
- Linux arm64 musl, including the pinned loader and runtime libraries
- Windows x64 and arm64

Bundles are generated during packaging from pinned upstream releases. The
manifest records the upstream version and SHA-256 digest for every bundle.
Private package builds must run:

```bash
dotnet run --file pack/prepare-ripgrep-binaries.cs -- \
  --output-root obj/RipgrepPack
```

The bundle for the sandbox's system is checked against its digest and unpacked
once per version into the application data folder of the user who runs the
application (`HPD/programs`). Sandboxes can only read it.
