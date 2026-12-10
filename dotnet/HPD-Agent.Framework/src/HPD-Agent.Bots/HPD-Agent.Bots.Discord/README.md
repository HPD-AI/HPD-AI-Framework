# HPD-Agent.Bots.Discord

Connect HPD agents and workflows to Discord interactions and optional Gateway message or reaction events. Each Discord thread, direct message, or channel used through slash commands is one runtime channel, so its messages continue one HPD conversation, also after a restart.

```bash
dotnet add package HPD-Agent.Bots.Discord --version 1.0.0
```

```csharp
using HPD.Agent.Bots.Discord;
using HPD.Agent.Channels;

builder.Services.AddDiscordBot(options =>
{
    options.PublicKey = builder.Configuration["Discord:PublicKey"]!;
    options.BotToken = builder.Configuration["Discord:BotToken"]!;
    options.ApplicationId = builder.Configuration["Discord:ApplicationId"]!;
    options.Binding = new ChannelBinding.Agent("support-agent");
}, registerInfrastructure: true);

var app = builder.Build();
app.MapDiscordWebhook("/discord/interactions");
```

Set the Discord Interactions Endpoint URL to the mapped route. Configure `GatewayToken` and an absolute `GatewayForwardUrl` to receive regular message and reaction events through the Gateway. Without `Binding`, the runtime's default agent answers.

Replies stream into a placeholder edited at most every 1000 ms; a slash command's reply edits its deferred response, and a top-level mention is answered in a thread started from it. A message sent while a turn runs joins it and gets a reaction. Requests are posted as text, since they can't be answered from Discord yet. Attachments are passed as links, and cards are posted as embeds. Redelivered events are answered once.

See the [Discord guide](https://hpd-ai.github.io/HPD-Agent/guides/bots/discord) for intents, permissions, Gateway behavior, and troubleshooting.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/bots/discord.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
