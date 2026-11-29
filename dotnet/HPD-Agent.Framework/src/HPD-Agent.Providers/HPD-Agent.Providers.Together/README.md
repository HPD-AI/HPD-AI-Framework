# HPD-Agent Together AI Provider

Together AI provider package for HPD-Agent. Supports chat completions and embeddings through the Together SDK's Microsoft.Extensions.AI adapters.

## Configuration

```csharp
var definition = new AgentConfig()
    .WithTogether(
        model: "meta-llama/Llama-3.3-70B-Instruct-Turbo",
        configure: options =>
        {
            options.Temperature = 0.7;
            options.MaxOutputTokens = 1024;
        });

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Set `TOGETHER_API_KEY` or pass `apiKey` explicitly.
