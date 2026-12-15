# HPD-Agent Venice.ai Provider

OpenAI-compatible chat provider for Venice.ai.

## Configuration

```csharp
var definition = new AgentConfig()
    .WithVenice(model: "venice-uncensored");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Secrets:

- `venice:ApiKey` (VENICE_API_KEY)
- `venice:Endpoint` (VENICE_ENDPOINT, VENICE_BASE_URL)

Default endpoint: `https://api.venice.ai/api/v1/`

## Model catalog

Venice's `/models?type=text` list supplies the context window, completion cap, prices (already USD per million), tool, reasoning (with effort options and default), structured-output and vision/audio/video input flags, and offline or deprecated status. The list is cached for 10 minutes and needs no model name to be configured.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/venice.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
