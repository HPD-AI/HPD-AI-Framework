# HPD-Agent.Providers.Mistral

Mistral provider for HPD-Agent using the generated Mistral SDK and Microsoft.Extensions.AI.

## Install

```bash
dotnet add package HPD-Agent.Providers.Mistral
```

## Use When

Use this package when you need the Mistral model provider in HPD Agent applications.

Runtime model-call behavior is configured through `ChatClientSettings`. Mistral-only per-request fields are configured with `MistralChatRequestOptions`.

## Model catalog

The provider also answers for Mistral's own model catalog (`/v1/models`), so `GetModelAsync` reports a model's
context length, tool, reasoning, vision and audio support, release date and deprecation straight from Mistral. A
model's aliases (such as `-latest` names) resolve to the same model; fine-tuned models are not listed. The list is
read once and kept for ten minutes. Mistral does not list output caps or prices, so those are not reported.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/mistral.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
