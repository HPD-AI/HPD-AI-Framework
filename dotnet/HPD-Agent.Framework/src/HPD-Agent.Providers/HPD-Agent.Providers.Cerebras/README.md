# HPD-Agent Cerebras Provider

OpenAI-compatible chat provider for Cerebras.

## Configuration

```csharp
var definition = new AgentConfig()
    .WithCerebras(model: "gpt-oss-120b");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Secrets:

- `cerebras:ApiKey` (CEREBRAS_API_KEY)
- `cerebras:Endpoint` (CEREBRAS_ENDPOINT, CEREBRAS_BASE_URL)

Default endpoint: `https://api.cerebras.ai/v1/`
