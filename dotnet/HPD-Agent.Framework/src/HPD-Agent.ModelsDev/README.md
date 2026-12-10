# HPD-Agent.ModelsDev

Reusable models.dev catalog access for HPD Agent applications.

## Install

```bash
dotnet add package HPD-Agent.ModelsDev
```

## Included

- Fetching and disk caching through `ModelsDevStore`
- Source-generated models.dev DTO serialization
- Provider identifier mappings
- Model ID parsing and alias resolution
- Optional HPD provider registration and authentication status
- Provider models in a runtime's composition through `WithModelsDev`

## Provider models in the runtime

`WithModelsDev` lists each provider's models.dev models in `runtime.Composition.Providers`. The runtime reads the catalog once, when it is built; reading the composition afterwards reads nothing.

```csharp
var store = new ModelsDevStore(new HttpClient());
await using var runtime = await new AgentRuntimeBuilder()
    .WithModelsDev(store)
    .AddAgent("assistant", config)
    .BuildAsync();

foreach (var provider in runtime.Composition.Providers)
    Console.WriteLine($"{provider.Key}: {provider.Models.Count} models");
```

HPD provider keys map to models.dev provider ids through `ModelsDevProviderMappings` (`Default` unless you pass your own). A provider without a mapping, or absent from the catalog, lists no models. When the catalog cannot be read, the runtime still builds and its providers list no models.

This package has no TUI dependency. Applications decide how models are displayed and selected. A TUI application can adapt `ModelsDevStore` to `IAgentTuiModelCatalog`; a web application can build its own page over the same store.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/overview.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
