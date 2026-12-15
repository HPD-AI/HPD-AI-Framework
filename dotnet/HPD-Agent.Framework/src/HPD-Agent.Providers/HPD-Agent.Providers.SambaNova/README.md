# HPD-Agent SambaNova Provider

OpenAI-compatible chat provider for SambaNova.

## Configuration

```csharp
var definition = new AgentConfig()
    .WithSambaNova(model: "Meta-Llama-3.3-70B-Instruct");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Secrets:

- `sambanova:ApiKey` (SAMBANOVA_API_KEY)
- `sambanova:Endpoint` (SAMBANOVA_ENDPOINT, SAMBANOVA_BASE_URL)

Default endpoint: `https://api.sambanova.ai/v1/`

## Model catalog

SambaNova's `/models` list supplies the context length, completion cap (kept as reported, even when it equals the context length) and prices (converted from USD per token to USD per million), including cache read and write prices. The list is cached for 10 minutes and needs no model name to be configured.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/sambanova.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
