# HPD-Agent.Bots.WhatsApp

Connect HPD agents and workflows to the WhatsApp Business Cloud API. Each user's chat with your number is one runtime channel, so its messages continue one HPD conversation, also after a restart.

```bash
dotnet add package HPD-Agent.Bots.WhatsApp --version 1.0.0
```

```csharp
using HPD.Agent.Bots.WhatsApp;
using HPD.Agent.Channels;

builder.Services.AddWhatsappBot(options =>
{
    options.AccessToken = builder.Configuration["WhatsApp:AccessToken"]!;
    options.AppSecret = builder.Configuration["WhatsApp:AppSecret"]!;
    options.PhoneNumberId = builder.Configuration["WhatsApp:PhoneNumberId"]!;
    options.VerifyToken = builder.Configuration["WhatsApp:VerifyToken"]!;
    options.Binding = new ChannelBinding.Agent("support-agent");
}, registerInfrastructure: true);

var app = builder.Build();
app.MapWhatsappWebhook("/whatsapp/webhook");
```

Set the Meta webhook callback URL to the mapped route. The route handles GET verification challenges and signed POST events. Invalid verification returns `403`; invalid signatures return `401`. Without `Binding`, the runtime's default agent answers.

WhatsApp supports text, media, documents, locations, reactions, typing indicators, and reply-button cards. Each reply is sent once, complete, because WhatsApp cannot edit a message. A message sent while a turn runs joins it and gets a reaction. Media is given to the agent. Requests are sent as text, since they can't be answered from WhatsApp yet. Retried webhooks are answered once.

See the [WhatsApp guide](https://hpd-ai.github.io/HPD-Agent/guides/bots/whatsapp) for Meta setup, signature verification, message limits, and the customer-service window.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/bots/whatsapp.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
