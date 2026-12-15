# HPD-Agent.Providers.Xai

xAI OpenAI-compatible chat provider for HPD-Agent.

## Install

```bash
dotnet add package HPD-Agent.Providers.Xai
```

## Use When

Use this package when you need Grok chat models through xAI's chat-completions API.

## Model catalog

The provider also exposes a model catalog (`IModelCatalogClient`, no model name needed) read from xAI's `language-models` list: context length, prices (xAI's cents per 100 million tokens, converted to USD per million), input and output modalities, and reasoning efforts. Aliases resolve to their model. The long-context price tier is not mapped. The list is cached for 10 minutes.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/xai.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
