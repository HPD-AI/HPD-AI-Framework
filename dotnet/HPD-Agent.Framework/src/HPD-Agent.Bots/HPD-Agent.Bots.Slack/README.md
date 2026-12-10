# HPD-Agent.Bots.Slack

Connect HPD agents and workflows to Slack through the Events API or Socket Mode. Each Slack thread is one runtime channel, so its messages continue one HPD conversation, also after a restart.

```bash
dotnet add package HPD-Agent.Bots.Slack --version 1.0.0
```

```csharp
using HPD.Agent.Bots.Slack;
using HPD.Agent.Channels;

builder.Services.AddSlackBot(options =>
{
    options.SigningSecret = builder.Configuration["Slack:SigningSecret"]!;
    options.BotToken = builder.Configuration["Slack:BotToken"]!;
    options.Binding = new ChannelBinding.Agent("support-agent");
}, registerDefaultSecretResolver: true);

var app = builder.Build();
app.MapSlackWebhook("/slack/events");
```

Set the Events API, Interactivity, and slash-command request URLs to the mapped endpoint. For Socket Mode, set `AppToken` and omit the public webhook dependency. Without `Binding`, the runtime's default agent answers.

Replies stream into a placeholder with a Stop button, edited at most every 500 ms, or with Slack's native streaming in assistant threads (`UseNativeStreaming`). A message sent while a turn runs joins it and gets a reaction. Every request (tool permissions, questions, client-tool calls) is shown with buttons or an answer form. Shared files are given to the agent, and cards are posted as Block Kit messages. Messages and their `app_mention` duplicates are answered once.

See the [Slack guide](https://hpd-ai.github.io/HPD-Agent/guides/bots/slack) for scopes, events, configuration, OAuth storage, and troubleshooting.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/bots/slack.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
