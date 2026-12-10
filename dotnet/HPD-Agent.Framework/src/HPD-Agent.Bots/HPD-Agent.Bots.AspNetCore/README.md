# HPD-Agent.Bots.AspNetCore

ASP.NET Core endpoint mapping and webhook signature helpers for HPD bot adapters.

```bash
dotnet add package HPD-Agent.Bots.AspNetCore --version 1.0.0
```

Map an adapter explicitly when you need a platform-specific route:

```csharp
using HPD.Agent.Bots.Slack;

app.MapSlackWebhook("/slack/events");
```

Or map every registered adapter with its package-provided default:

```csharp
using HPD.Agent.Bots.AspNetCore.EndpointMapping;

app.MapHPDBots();
```

Teams uses its Microsoft 365 Agents SDK endpoint integration:

```csharp
app.MapTeamsBot();
```

The generated ASP.NET bridge preserves adapter status codes, response headers, and bodies. See [bot platform setup](https://hpd-ai.github.io/HPD-Agent/guides/bots/platform-setup).

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/bots/platform-setup.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
