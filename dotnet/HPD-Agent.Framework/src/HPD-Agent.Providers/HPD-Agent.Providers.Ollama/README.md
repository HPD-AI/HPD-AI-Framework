# HPD-Agent.Providers.Ollama

Ollama provider for HPD-Agent.

## Install

```bash
dotnet add package HPD-Agent.Providers.Ollama
```

## Use When

Use this package when you need the Ollama model provider in HPD Agent applications.

## Model catalog

The provider also answers for the server's own model catalog, so `GetModelAsync` reports the context window the
server really runs a model with: the context of the loaded model (`/api/ps`), else the `num_ctx` its Modelfile sets,
else the length it was trained with. Ollama drops the start of a longer prompt without an error, so this is the
limit that matters. The catalog uses the chat client's endpoint and headers; nothing needs configuring.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/ollama.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
