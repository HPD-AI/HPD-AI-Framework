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

## Model catalog

Cerebras's public model list (`/public/v1/models`, derived from the endpoint's host) supplies context and completion limits, prices (converted from USD per token to USD per million), tool, reasoning, structured-output and vision flags, and deprecated or preview status. The list is cached for 10 minutes and needs no model name to be configured.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/cerebras.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
