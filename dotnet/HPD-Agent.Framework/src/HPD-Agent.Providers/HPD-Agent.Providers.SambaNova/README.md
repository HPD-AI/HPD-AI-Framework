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
