# HPD-Agent.Stores.HpdBase

Durable HPD Base-backed implementations of HPD Agent storage contracts.

This package targets `net10.0`, matching the current HPD Base target.

## Install

```bash
dotnet add package HPD-Agent.Stores.HpdBase
dotnet add package HPD-Base.Sqlite
```

## Register stores

```csharp
using HPD.Agent.Serialization;
using HPD.Agent.Stores.HpdBase;

services.AddHPDBase(hpd => hpd
    .AddHpdAgentStores()
    .AddPolicyAuthority(...)
    .UseStore(SqliteStore.Configure(options =>
        options.DataSource = "data/hpd-agent.db")));

services.AddHpdBaseAgentStore();
services.AddHpdBaseSessionStore(eventCodec);
services.AddHpdBaseChannelStore();
```

`AddHpdAgentStores` adds the collections of all three stores:

- `AddHpdBaseAgentStore` registers `IAgentStore`, the stored agent definitions.
- `AddHpdBaseSessionStore` registers `ISessionStore`, the sessions, thread journals and input receipts.
- `AddHpdBaseChannelStore` registers `IChannelStore`, which session each channel key's conversation lives in, its
  aliases and its checkpoint. A session or thread belongs to at most one key, and a session holds one session-scope
  key or thread-scope keys, never both, across every process that shares the HPD Base store. A runtime built with these services uses it unless `AgentRuntimeBuilder.WithChannelStore` sets
  another.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/getting-started/persistence.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
