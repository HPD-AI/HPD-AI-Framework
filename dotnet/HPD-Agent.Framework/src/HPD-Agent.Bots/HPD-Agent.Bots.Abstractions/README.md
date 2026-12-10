# HPD-Agent.Bots.Abstractions

The shared part of every HPD bot adapter: contracts, attributes, source generation, and `BotChannels`, which connects each platform conversation to the hosted runtime through a runtime channel.

Use this package with `HPD-Agent.Bots.AspNetCore` when building a custom adapter. The generated registry references the ASP.NET Core bridge even when another transport drives the adapter. For the built-in platforms, install the corresponding Slack, Discord, Telegram, WhatsApp, or Teams package.

```bash
dotnet add package HPD-Agent.Bots.Abstractions --version 1.0.0
dotnet add package HPD-Agent.Bots.AspNetCore --version 1.0.0
```

## What It Does For An Adapter

`BotChannels` opens one channel per conversation key, sends each platform message with its `ClientInputId` (so redeliveries are answered once), reads each conversation's output, keeps reply targets and per-turn state, throttles streamed edits, checkpoints to the runtime's channel store, and answers requests. The adapter implements `IBotChannelRenderer` to show the output on its platform: placeholders, streamed text, cards, requests, acknowledgements of joined messages and refusals.

## Custom Adapter

```csharp
using System.Text.Json.Serialization;
using HPD.Agent.Bots;
using HPD.Agent.Bots.Streaming;
using HPD.Agent.Channels;
using Microsoft.Extensions.Options;

[HpdBot("contoso")]
[HpdStreaming(StreamingStrategy.PostAndEdit)]
public sealed partial class ContosoBot : IBotChannelRenderer, IAsyncDisposable
{
    public ContosoBot(IOptions<ContosoBotConfig> options, HPDAgentHost host,
        IOptionsMonitor<BotStreamingOptions>? streaming = null) =>
        Channels = new BotChannels(host, "contoso", this, options.Value, streaming?.Get("contoso"));

    public BotChannels Channels { get; }

    [HpdBotEventHandler("message.created")]
    private Task<BotAdapterResponse> HandleMessageAsync(BotRequestContext context, ContosoMessage message)
    {
        var key = new ChannelKey("contoso", message.ConversationId);
        Channels.Enqueue(key, cancellationToken => Channels.SendAsync(key, new ChannelInput
        {
            Text = message.Text,
            ClientInputId = $"contoso:{message.Id}",
        }, replyTarget: null, cancellationToken).AsTask());
        return Task.FromResult(BotAdapterResponse.Ok());
    }

    [HpdPermissionHandler]
    private ValueTask<string?> RenderRequestCoreAsync(BotRequest request, CancellationToken cancellationToken)
    {
        // Show request.Prompt; answer a picked choice with Channels.RespondAsync.
        return ValueTask.FromResult<string?>(null);
    }

    // StartTurnAsync, UpdateTextAsync, CompleteTextAsync, FinishTurnAsync, PostCardAsync,
    // CloseRequestAsync, AcknowledgeAsync and RenderRejectedAsync show the output on the platform.

    public ValueTask DisposeAsync() => Channels.DisposeAsync();
}

public sealed record ContosoMessage(string Id, string ConversationId, string Text);

[JsonSerializable(typeof(ContosoMessage))]
internal partial class ContosoBotJsonContext : JsonSerializerContext;

public sealed class ContosoBotConfig : BotChannelConfig;
```

The source generator emits `AddContosoBot(...)`, `MapContosoWebhook(...)`, neutral `IBotAdapter` dispatch, registry registration, the named `BotStreamingOptions` from `[HpdStreaming]`, and `RenderRequestAsync` from the `[HpdPermissionHandler]` method. Users choose who answers with the config's `Binding` (or `Route`), and how busy conversations behave with `WhenBusy`; without them the runtime's default agent answers and new messages join a running turn.

See the [custom adapter guide](https://hpd-ai.github.io/HPD-Agent/guides/bots/custom-adapters-and-source-generation), the [bots overview](https://hpd-ai.github.io/HPD-Agent/guides/bots/overview) and [runtime channels](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/channels/overview.md).

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/bots/custom-adapters-and-source-generation.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
