# HPD-Agent DashScope Provider

DashScope provider for HPD-Agent using the Cnblogs DashScope Microsoft.Extensions.AI adapter.

Provider key: `dashscope`

Supported families:

- Chat
- Embeddings

Environment variable aliases for API keys:

- `DASHSCOPE_API_KEY`
- `QWEN_API_KEY`
- `DASHSCOPE_KEY`

Basic chat setup:

```csharp
using HPD.Agent;
using HPD.Agent.Providers.DashScope;

var definition = new AgentConfig()
    .WithDashScope(model: "qwen-plus");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Embedding setup:

```csharp
using HPD.Agent;
using HPD.Agent.Providers.DashScope;

var definition = new AgentConfig()
    .WithDashScopeEmbeddings(model: "text-embedding-v4");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Configuration options include `baseAddress`, `websocketBaseAddress`, `workspaceId`, `useVl`, chat sampling defaults, and embedding dimensions.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/dashscope.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
