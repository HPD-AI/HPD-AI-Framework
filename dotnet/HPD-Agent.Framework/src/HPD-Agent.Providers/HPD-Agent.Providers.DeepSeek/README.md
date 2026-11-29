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
