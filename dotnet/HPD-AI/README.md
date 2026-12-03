# HPD-AI umbrella experiment

This project is an experimental snapshot of the C# projects under `dotnet`. It excludes test and smoke-test projects, example, sample, benchmark, and performance projects, HPD-VCS, HPD-Payments (temporarily), and `HPD-AI.Platform.Tests`. Build tools remain included; new projects must be added explicitly.

Run `dotnet build HPD-AI.csproj` to evaluate the graph. A successful build alone does not establish that this is a usable NuGet package: project references become package dependencies when packed, and referenced projects need compatible, published packages or another packaging strategy.

A separate [experimental installed-framework prototype](distribution/README.md) uses prebuilt assemblies without requiring consumers to add the individual HPD NuGet packages.

## Framework component inventory

`manifest/components.json` records the existing direct project graph. The initial `candidate_role` values are heuristics, **not** verified distribution classifications: every entry starts `unreviewed`. Tests, examples, performance projects, HPD-VCS and Payments remain excluded as direct references. This does not prove the absence of transitive references or mean a project is ready to ship.

After editing the inventory, regenerate and verify the build input:

```sh
python3 manifest/sync_manifest.py --write
python3 manifest/sync_manifest.py
```

The check validates schema, project paths, duplicates, candidate roles and generated-file drift. `HPD-AI.Components.props` is generated; do not edit it manually. The inventory currently preserves the experimental graph and does not yet separate runtime assets, generators, tools or independently published packages.
