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
