# HPD-Agent Nscale Provider

OpenAI-compatible chat provider for Nscale.

## Configuration

```csharp
var definition = new AgentConfig()
    .WithNscale(model: "Qwen/Qwen3-Coder-480B-A35B-Instruct-FP8");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Secrets:

- `nscale:ApiKey` (NSCALE_API_KEY)
- `nscale:Endpoint` (NSCALE_ENDPOINT, NSCALE_BASE_URL)

Default endpoint: `https://inference.api.nscale.com/v1/`

## Model catalog

The provider also answers for Nscale's own model catalog (`/models`), so `GetModelAsync` reports a model's context
length and its input, output and cached-input prices (USD per million tokens, as Nscale lists them).

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/nscale.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
