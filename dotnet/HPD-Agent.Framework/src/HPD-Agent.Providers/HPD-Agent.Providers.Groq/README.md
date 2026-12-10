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

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/groq.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
