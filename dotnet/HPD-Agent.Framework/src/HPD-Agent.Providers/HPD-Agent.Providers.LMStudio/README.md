# HPD-Agent.Providers.LMStudio

LM Studio chat provider for HPD-Agent.

This provider uses LM Studio's OpenAI-compatible Chat Completions API through the shared `HPD-Agent.Providers.OpenAICompatible` implementation.

## Setup

Start the LM Studio local server, then configure an agent. An API key is not required for the default local endpoint:

```csharp
var agent = await Agent.Create()
    .WithLMStudio()
    .BuildAsync();
```

Override the model or endpoint when needed:

```csharp
var agent = await Agent.Create()
    .WithLMStudio(
        model: "local-model",
        endpoint: "http://localhost:1234/v1/")
    .BuildAsync();
```

## Model catalog

The provider also answers for the server's own model catalog, read from LM Studio's REST API (`/api/v0/models`, or
`/api/v1/models`) at the root of the configured endpoint. `GetModelAsync` reports the context a loaded model runs
with, else its maximum context length. The catalog uses the chat client's endpoint, key and headers.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/lmstudio.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
