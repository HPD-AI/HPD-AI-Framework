# HPD-Agent TypeSafe Provider

Decision provider for TypeSafe's Jev. Jev answers yes/no, choice and score questions with probabilities instead of
writing text. It is an agent's decision client (`Clients.Decision`), not its chat model.

## Configuration

```csharp
var definition = new AgentConfig()
    .WithOpenAI("gpt-5-mini")
    .WithTypeSafe(model: "jev-latest");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();

await using var clients = await runtime.AcquireClientsAsync("assistant");
var decisions = await clients.GetDecisionClientAsync();
```

Secrets:

- `typesafe:ApiKey` (TYPESAFE_API_KEY)

Default endpoint: `https://api.typesafe.ai` (requests go to `/v1/systemone`).

Jev takes text and PNG or JPEG images (sent as `assets`, with TypeSafe's images header), at most 255 candidates per
choice question and 10 levels per score question, and requires instructions on every question. Set
`TypeSafeProviderConfig.LongContext` for Jev's 262k-token mode. `jev-latest` moves with each release; pin a version once you tune a threshold.

## Documentation and source

- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
