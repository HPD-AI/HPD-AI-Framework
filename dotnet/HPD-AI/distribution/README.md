# Experimental installed framework

This local prototype builds the HPD-AI source graph and copies its .NET 10 output and resolved runtime assets into a directory. A consumer imports one targets file from that directory; it does not need HPD project or NuGet package references. Existing individual NuGet packages are unchanged.

Create an installation in a new directory (the destination must not already exist):

```sh
./create-local-framework.sh /absolute/path/to/hpd-ai-framework
```

The build requires the repository's .NET SDK and package restore. To try the installation:

```sh
dotnet run --project smoke/FrameworkSmoke.csproj -c Release -p:HpdFrameworkRoot=/absolute/path/to/hpd-ai-framework
```

The smoke app creates an agent configuration and parses a small OpenAPI document. It does not call an AI provider or exercise the complete framework.

This is **not** an installer, a supported SDK, or a .NET shared framework. It references and copies assemblies to consumer output; it does not share assemblies at runtime. It supports net10.0 only and reflects the current HPD-AI project selection, including excluded Payments. Source generators, build-transitive features, deployment and native assets on other operating systems, licensing, version isolation, upgrades, security updates, and all other capabilities are not yet validated. The output is large and should not be treated as a release.

## Shared-runtime host investigation

The file-based C# script `investigations/shared-runtime-check.cs` automates the separate host-level investigation. It requires an existing experimental installation from `create-local-framework.sh`, a local .NET installation with the .NET and ASP.NET Core 10 runtimes, and a new output directory:

```sh
dotnet run --file investigations/shared-runtime-check.cs -- \
  --dotnet-root /absolute/path/to/dotnet \
  --framework-root /absolute/path/to/hpd-ai-framework \
  --smoke-project /absolute/path/to/HPD-AI/distribution/smoke/FrameworkSmoke.csproj \
  --output /absolute/path/to/new-experiment-directory
```

The script builds the smoke app with external NuGet sources disabled; creates isolated .NET roots using a copied host and symbolic links; creates a hand-authored HPD runtime layout using the prototype's existing dependency manifest; runs two app directories against the same framework; and verifies that an isolated root without HPD reports the missing framework. It rejects existing output directories. Optionally pass `--version 1.2.3` for another experimental framework version.

Without an artifact, the output depends on the original .NET and HPD directories because it uses symbolic links, and the smoke build can be large. The script currently supports Unix-like hosts only and has been tested on macOS arm64. It is a reproducibility tool, not an installer, runtime pack, targeting pack, or supported .NET shared framework. It does not test real providers, all HPD features, native dependencies, publishing, AOT, Windows, or version compatibility.

## Experimental copied runtime artifact

The file-based assembler copies the files recorded in the prototype dependency graph into a versioned runtime layout and records their sizes and SHA-256 hashes. It checks that recorded runtime, native, and resource assets are present and that dependency references resolve; this is a mechanical check, not evidence that every feature or native asset works. Both output paths must be new. From this directory:

```sh
dotnet run --file investigations/create-runtime-artifact.cs -- create \
  --assets /absolute/path/to/hpd-ai-framework/lib \
  --output /absolute/path/to/new-runtime-artifact --version 0.1.0
dotnet run --file investigations/create-runtime-artifact.cs -- verify \
  --artifact /absolute/path/to/new-runtime-artifact
```

Pass `--version 0.1.0 --runtime-artifact /absolute/path/to/new-runtime-artifact` to the shared-runtime check above to verify the artifact and copy its HPD runtime files into the scratch .NET root. The smoke app still compiles against the original prototype, and the scratch host uses the supplied .NET and ASP.NET Core runtimes. The hashes detect accidental changes but are not signed or authenticated. The artifact is marked experimental and `releaseReady: false`; its version is an experiment label, not a certified product release.

The macOS arm64 experiment produced an approximately 892 MiB artifact containing assets for multiple platforms. It is not an installer, SDK, targeting pack, or release: platform-specific asset selection and execution, licenses, provenance, signing, servicing, source generators, and full feature coverage remain unverified. An interrupted create can leave a partial output directory; choose a new path for a retry.
