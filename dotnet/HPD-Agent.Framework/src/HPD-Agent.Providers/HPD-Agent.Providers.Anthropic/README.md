# HPD-Agent.Providers.Anthropic

Anthropic (Claude) provider for HPD-Agent.

## Install

```bash
dotnet add package HPD-Agent.Providers.Anthropic
```

## Use When

Use this package when you need the Anthropic model provider in HPD Agent applications.

## Model catalog

The provider also answers for Anthropic's own model catalog (`/v1/models`), so `GetModelAsync` reports a Claude
model's input and output token limits, thinking and effort levels, image and PDF input, structured-output support,
release date and lifecycle status straight from Anthropic. The list is paged by cursor, read once and kept for ten
minutes. Anthropic does not list tool use or prices, so those are not reported.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/anthropic.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
