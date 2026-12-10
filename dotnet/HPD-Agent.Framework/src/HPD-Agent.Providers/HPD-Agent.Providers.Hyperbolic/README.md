# HPD-Agent Hyperbolic Provider

OpenAI-compatible chat provider for Hyperbolic.

## Configuration

```csharp
var definition = new AgentConfig()
    .WithHyperbolic(model: "Qwen/Qwen2.5-72B-Instruct");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Secrets:

- `hyperbolic:ApiKey` (HYPERBOLIC_API_KEY)
- `hyperbolic:Endpoint` (HYPERBOLIC_ENDPOINT, HYPERBOLIC_BASE_URL)

Default endpoint: `https://api.hyperbolic.xyz/v1/`

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/hyperbolic.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
