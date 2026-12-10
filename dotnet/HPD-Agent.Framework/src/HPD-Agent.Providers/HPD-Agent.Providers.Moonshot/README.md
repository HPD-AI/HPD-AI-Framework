# HPD-Agent.Providers.Moonshot

Moonshot/Kimi chat provider for HPD-Agent using the shared OpenAI-compatible chat-completions client.

```csharp
using HPD.Agent;
using HPD.Agent.Providers.Moonshot;

var definition = new AgentConfig()
    .WithMoonshot(model: "kimi-k2.5");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Set `MOONSHOT_API_KEY` or `KIMI_API_KEY` for credential resolution. The default endpoint is `https://api.moonshot.ai/v1/`.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/moonshot.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
