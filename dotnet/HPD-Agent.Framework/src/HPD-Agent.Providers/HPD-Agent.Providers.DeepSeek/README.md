# HPD-Agent DeepSeek Provider

OpenAI-compatible chat provider for DeepSeek.

## Configuration

```csharp
var definition = new AgentConfig()
    .WithDeepSeek(model: "deepseek-v4-flash");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Secrets:

- `deepseek:ApiKey` (DEEPSEEK_API_KEY)
- `deepseek:Endpoint` (DEEPSEEK_ENDPOINT, DEEPSEEK_BASE_URL)

Default endpoint: `https://api.deepseek.com/v1/`

## Model catalog

The provider also exposes DeepSeek's own model catalog (`IModelCatalogClient`; no model name needed). It reads `GET {endpoint}models` (default `https://api.deepseek.com/v1/models`) and reports each model's context window, maximum output tokens, input and output modalities, and supported and default reasoning-effort levels. It carries no prices. The list is cached for 10 minutes.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/deepseek.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
