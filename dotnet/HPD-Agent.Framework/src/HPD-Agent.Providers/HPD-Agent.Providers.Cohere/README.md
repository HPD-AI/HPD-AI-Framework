# HPD-Agent Cohere Provider

Cohere provider package for HPD-Agent.

## Usage

```csharp
var definition = new AgentConfig()
    .WithCohere("command-r-plus", apiKey: "your-api-key");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

If `apiKey` is not supplied, HPD resolves `cohere:ApiKey` from configuration or `COHERE_API_KEY` from the environment.

## Notes

The underlying Cohere SDK implements `Microsoft.Extensions.AI.IChatClient` and `IEmbeddingGenerator<string, Embedding<float>>` directly. Its streaming adapter returns a single final update rather than token-by-token SSE streaming.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/cohere.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
