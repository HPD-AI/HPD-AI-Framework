# HPD-Agent.Providers.OpenRouter

OpenRouter provider for HPD-Agent.

## Install

```bash
dotnet add package HPD-Agent.Providers.OpenRouter
```

## Use When

Use this package when you need the OpenRouter model provider in HPD Agent applications.

## Model catalog

The provider also answers for OpenRouter's own model catalog (`/models`), so `GetModelAsync` reports a routed
model's context length, output cap, prices and supported parameters straight from OpenRouter, including models too
new for other catalogs. The list is read once and kept for ten minutes. A variant such as `:nitro` is described by
its base model.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/overview.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
