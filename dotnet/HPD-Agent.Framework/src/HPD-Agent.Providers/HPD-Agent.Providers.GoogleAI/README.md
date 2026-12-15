# HPD-Agent.Providers.GoogleAI

Google AI (Gemini) provider for HPD-Agent.

## Install

```bash
dotnet add package HPD-Agent.Providers.GoogleAI
```

## Use When

Use this package when you need the GoogleAI model provider in HPD Agent applications.

## Model catalog

The provider also answers for the Gemini API's model catalog (`models.get`, `models.list`), so `GetModelAsync`
reports a model's input and output token limits and whether it thinks, under the configured API version. Gemini
states no combined window, so the context window still comes from other sources, if any.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/google-ai.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
