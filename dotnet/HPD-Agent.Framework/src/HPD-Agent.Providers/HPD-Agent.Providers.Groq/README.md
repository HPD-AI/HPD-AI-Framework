# HPD-Agent Groq Provider

Groq chat provider for HPD-Agent using Groq's OpenAI-compatible chat completions API.

```csharp
var definition = new AgentConfig()
    .WithGroq(model: "llama-3.3-70b-versatile");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Set `GROQ_API_KEY` or pass `apiKey` explicitly.
