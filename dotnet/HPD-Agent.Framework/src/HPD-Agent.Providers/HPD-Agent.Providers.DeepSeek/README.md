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

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/deepseek.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
