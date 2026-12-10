# HPD-Agent.Bots.Telegram

Connect HPD agents and workflows to Telegram through webhooks or long polling. Each chat, or forum topic, is one runtime channel, so its messages continue one HPD conversation, also after a restart.

```bash
dotnet add package HPD-Agent.Bots.Telegram --version 1.0.0
```

Webhook mode:

```csharp
using HPD.Agent.Bots.Telegram;
using HPD.Agent.Channels;

builder.Services.AddTelegramBot(options =>
{
    options.BotToken = builder.Configuration["Telegram:BotToken"]!;
    options.SecretToken = builder.Configuration["Telegram:SecretToken"];
    options.UserName = builder.Configuration["Telegram:UserName"];
    options.Binding = new ChannelBinding.Agent("support-agent");
    options.Mode = TelegramBotMode.Webhook;
}, registerInfrastructure: true);

var app = builder.Build();
app.MapTelegramWebhook("/telegram/webhook");
```

For polling, call `AddTelegramBotWithPolling(...)` and do not map the webhook endpoint. Without `Binding`, the runtime's default agent answers.

Replies stream into a placeholder edited at most every 500 ms. A message sent while a turn runs joins it and gets a reaction. Files are given to the agent, and cards are posted with inline keyboards. Requests are posted as text, since they can't be answered from Telegram yet. Redelivered updates are answered once.

See the [Telegram guide](https://hpd-ai.github.io/HPD-Agent/guides/bots/telegram) for webhook registration, polling, group behavior, and callback limits.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/bots/telegram.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
