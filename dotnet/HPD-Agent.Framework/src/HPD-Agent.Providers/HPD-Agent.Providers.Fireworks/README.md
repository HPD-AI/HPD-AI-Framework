# HPD-Agent Fireworks AI Provider

Chat provider for Fireworks AI using the shared OpenAI-compatible chat-completions base.

```csharp
using HPD.Agent;
using HPD.Agent.Providers.Fireworks;

var definition = new AgentConfig()
    .WithFireworks(model: "accounts/fireworks/models/llama-v3p1-8b-instruct");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Set `FIREWORKS_API_KEY` or pass `apiKey` explicitly. The default endpoint is `https://api.fireworks.ai/inference/v1/`.

## Model catalog

The provider also exposes Fireworks' own model catalog (`IModelCatalogClient`; no model name needed). It reads `GET /v1/accounts/fireworks/models` at the host root (not under `/inference/v1`), following `nextPageToken` pages of up to 200, and reports each model's display name, context length, tool support, image input and deprecation. The list carries no prices, so none are reported. The list is cached for 10 minutes.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/fireworks.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
