# HPD-Agent.Providers.HuggingFace

HuggingFace Inference API provider for HPD-Agent.

## Install

```bash
dotnet add package HPD-Agent.Providers.HuggingFace
```

## Use When

Use this package when you need the HuggingFace model provider in HPD Agent applications.

## Model catalog

The provider also exposes a model catalog (`IModelCatalogClient`, no model name needed) read from the Inference Providers router's `v1/models` list. A router model has several providers, so each descriptor is conservative: only `live` providers count; the context window and output cap are the smallest across them; tools and structured output are reported only when every live provider supports them; pricing (USD per million tokens) is the most expensive live provider's; reasoning efforts come from the model's `reasoning` object. A routing suffix such as `:fastest` resolves to the base model. The list is cached for 10 minutes.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/huggingface.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
