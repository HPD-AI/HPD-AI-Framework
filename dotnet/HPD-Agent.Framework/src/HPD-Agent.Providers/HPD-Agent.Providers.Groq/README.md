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

## Model catalog

The provider also exposes a model catalog (`IModelCatalogClient`, no model name needed) read from Groq's `models` list: the context window, the output cap when listed, and an `inactive` lifecycle status for models Groq marks `active: false`. Groq lists no capabilities or prices, and the list includes non-chat models such as speech. The list is cached for 10 minutes.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/groq.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
