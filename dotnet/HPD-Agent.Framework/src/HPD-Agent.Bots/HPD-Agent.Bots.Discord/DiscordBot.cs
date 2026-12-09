using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Bots.Cards;
using HPD.Agent.Bots.Discord.Gateway;
using HPD.Agent.Bots.Discord.Payloads;
using HPD.Agent.Bots.Streaming;
using HPD.Agent.Channels;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

[assembly: InternalsVisibleTo("HPD-Agent.Bots.Tests")]

namespace HPD.Agent.Bots.Discord;

public record DiscordButtonClickEvent(
    string CustomId,
    string ThreadId,
    string? MessageId,
    DiscordUserInfo User,
    DiscordInteraction Payload);

public record DiscordModalSubmitEvent(
    string CustomId,
    IReadOnlyDictionary<string, string> Values,
    DiscordUserInfo User,
    DiscordInteraction Payload);

public record DiscordReactionEvent(
    string ThreadId,
    string MessageId,
    string Emoji,
    bool Added,
    DiscordUserInfo User);

public record DiscordAutocompleteEvent(
    DiscordInteraction Payload,
    DiscordUserInfo? User);

public record DiscordUserInfo(
    string UserId,
    string UserName,
    string FullName,
    bool IsBot);

/// <summary>
/// Connects HPD agents to Discord through runtime channels: each thread, direct message, or channel used through slash
/// commands is one conversation, keyed <c>discord</c> / <c>{guild}:{channel}:{thread}</c> (<c>@me</c> for direct
/// messages, an empty thread outside threads).
/// </summary>
/// <remarks>
/// <para>A slash command is deferred at once and sent with <c>ClientInputId</c> <c>discord:i:{interaction id}</c>; its
/// turn answers by editing the interaction's response. A message that mentions the bot (forwarded from the Gateway) is
/// sent with <c>ClientInputId</c> <c>discord:{message id}</c>. A mention at the top level of a server channel starts
/// its own conversation, keyed by the thread the bot starts from the message to reply in; Discord gives that thread the
/// message's ID, so later messages in the thread continue the conversation. A message's attachments up to
/// <see cref="DiscordBotConfig.MaxAttachmentBytes"/> are downloaded into the input; larger ones are named in its
/// text.</para>
/// <para>A turn posts a placeholder with a Stop button and edits it as its text streams, at most every 1000 ms; the
/// <c>/stop</c> command also stops the running turn. A message that joins or queues behind the running turn gets a
/// reaction; a slash command gets a short reply instead. A request is posted with a button per choice, and an
/// Answer button that opens a form for its questions (at most five); cards are posted as embeds after the text.</para>
/// </remarks>
[HpdBot("discord")]
[HpdStreaming(StreamingStrategy.PostAndEdit, EditIntervalMs = 1000)]
[HpdSocketTransport(typeof(DiscordGatewayService), ConfigProperty = nameof(DiscordBotConfig.GatewayToken))]
public partial class DiscordBot : IBotChannelRenderer, IAsyncDisposable
{
    private const string Platform = "Discord";
    private const string PlaceholderText = "...";
    private const int MessageLimit = 2000;
    // The handle of a turn's placeholder when it is the interaction's deferred response.
    private const string InteractionResponseHandle = "@original";
    // Follow-up messages of an interaction cannot be edited through the bot's API calls; their handles say so.
    private const string FollowupHandlePrefix = "f:";

    private static readonly TimeSpan ThreadParentCacheTtl = TimeSpan.FromMinutes(5);

    private readonly DiscordBotConfig _config;
    private readonly DiscordApiClient? _api;
    private readonly ILogger _logger;
    private readonly DiscordFormatConverter _formatter = new();
    private readonly ConcurrentDictionary<string, DiscordThreadParentCacheEntry> _threadParentCache = new();
    // The text of each request message shown, by its handle, to keep when the request closes.
    private readonly ConcurrentDictionary<string, string> _requestTexts = new(StringComparer.Ordinal);
    private readonly BotChannels _channels;

    /// <summary>Creates the Discord bot.</summary>
    /// <param name="options">The bot's configuration.</param>
    /// <param name="host">The hosted runtime whose channels the bot uses.</param>
    /// <param name="api">The Discord REST client; required to answer, and registered by <c>AddDiscordBot(..., registerInfrastructure: true)</c>.</param>
    /// <param name="streamingOptions">The <c>discord</c> streaming options; the generated registration sets them from <see cref="HpdStreamingAttribute"/>.</param>
    /// <param name="logger">Logs Discord and channel failures.</param>
    public DiscordBot(
        IOptions<DiscordBotConfig> options,
        HPDAgentHost host,
        DiscordApiClient? api = null,
        IOptionsMonitor<BotStreamingOptions>? streamingOptions = null,
        ILogger<DiscordBot>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _config = options.Value;
        _api = api;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _channels = new BotChannels(
            host,
            DiscordConversation.Kind,
            this,
            _config,
            streamingOptions?.Get(DiscordConversation.Kind) ?? new BotStreamingOptions { EditInterval = TimeSpan.FromMilliseconds(1000) },
            _logger);
    }

    /// <summary>
    /// The bot's conversations, for your own code: open one, send to it, or stop its turn. Keys are
    /// <c>discord</c> / <c>{guild}:{channel}:{thread}</c>.
    /// </summary>
    public BotChannels Channels => _channels;

    public event Action<DiscordButtonClickEvent>? OnButtonClick;
    public event Action<DiscordModalSubmitEvent>? OnModalSubmit;
    public event Action<DiscordReactionEvent>? OnReaction;
    public event Action<DiscordAutocompleteEvent>? OnAutocomplete;

    /// <summary>Stops reading the bot's conversations. Running turns go on and are shown when they are read again.</summary>
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return _channels.DisposeAsync();
    }

    private DiscordApiClient Api => _api ?? throw new InvalidOperationException(
        "DiscordApiClient is required to answer on Discord. Register it with AddDiscordBot(..., registerInfrastructure: true).");

    [HpdBotPreDispatch]
    private async Task<BotAdapterResponse?> VerifyDiscordRequestAsync(BotRequestContext ctx, byte[] bodyBytes)
    {
        await Task.CompletedTask;

        var gatewayToken = ctx.Header("X-Discord-Gateway-Token") ?? "";
        if (!string.IsNullOrEmpty(gatewayToken))
            return CryptographicEquals(gatewayToken, _config.BotToken) ? null : BotAdapterResponse.Status(401);

        var signature = ctx.Header("X-Signature-Ed25519") ?? "";
        var timestamp = ctx.Header("X-Signature-Timestamp") ?? "";

        return DiscordSignatureVerifier.Verify(bodyBytes, signature, timestamp, _config.PublicKey)
            ? null
            : BotAdapterResponse.Status(401);
    }

    [HpdBotEnvelopeExtractor]
    private (string? eventType, byte[] dispatchBytes) ExtractDiscordEvent(
        BotRequestContext ctx, byte[] bodyBytes)
    {
        var gatewayEventType = ctx.Header("X-Discord-Gateway-Event") ?? "";
        if (!string.IsNullOrEmpty(gatewayEventType))
            return (gatewayEventType, bodyBytes);

        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            if (doc.RootElement.TryGetProperty("type", out var typeEl) &&
                typeEl.ValueKind == JsonValueKind.Number)
            {
                var typeName = typeEl.GetInt32() switch
                {
                    1 => "ping",
                    2 => "application_command",
                    3 => "message_component",
                    4 => "application_command_autocomplete",
                    5 => "modal_submit",
                    _ => null,
                };
                return (typeName, bodyBytes);
            }
        }
        catch (JsonException)
        {
        }

        return (null, bodyBytes);
    }

    [HpdBotEventHandler("ping")]
    private Task<BotAdapterResponse> HandlePingAsync(BotRequestContext ctx, DiscordInteraction payload)
    {
        _ = ctx;
        _ = payload;
        return Task.FromResult(JsonResponse(new DiscordInteractionResponse(Type: 1)));
    }

    // The interaction is deferred at once (Discord wants an answer within 3 seconds); the turn edits that response.
    [HpdBotEventHandler("application_command")]
    private Task<BotAdapterResponse> HandleSlashCommandAsync(BotRequestContext ctx, DiscordInteraction payload)
    {
        _ = ctx;
        if (GetUser(payload) is { } user)
        {
            var conversation = ConversationOf(payload.GuildId, payload.Channel, payload.ChannelId);
            if (IsStopCommand(payload.Data))
            {
                var by = Participant(user);
                _channels.Enqueue(conversation.Key, ct => StopCommandAsync(conversation, payload, by, ct));
                return Task.FromResult(JsonResponse(new DiscordInteractionResponse(Type: 5, new DiscordMessagePayload(Flags: Ephemeral))));
            }

            var input = BuildInteractionInput(payload, user);
            _channels.Enqueue(conversation.Key, ct =>
                _channels.SendAsync(conversation.Key, input, DiscordReplyTarget.Interaction(payload.Token), ct).AsTask());
        }

        return Task.FromResult(JsonResponse(new DiscordInteractionResponse(Type: 5)));
    }

    [HpdBotEventHandler("message_component")]
    private async Task<BotAdapterResponse> HandleButtonClickAsync(BotRequestContext ctx, DiscordInteraction payload)
    {
        var user = GetUser(payload);
        if (user is null) return BotAdapterResponse.Ok();

        var customId = payload.Data is { } data && data.TryGetProperty("custom_id", out var cid)
            ? cid.GetString()
            : null;
        if (customId is null) return BotAdapterResponse.Ok();

        // The bot's own buttons: stop, a request's choices, and the Answer button that opens the request's form.
        if (BotControls.TryParse(customId, out var control))
        {
            var conversation = ConversationOf(payload.GuildId, payload.Channel, payload.ChannelId);
            var by = Participant(user);
            if (control.Kind == BotControlKind.Answer)
                return await OpenAnswerFormAsync(conversation, control.Token, ctx.CancellationToken);
            _channels.Enqueue(conversation.Key, ct => ClickAsync(conversation, control, payload, by, ct));
            return JsonResponse(new DiscordInteractionResponse(Type: 6));
        }

        OnButtonClick?.Invoke(new DiscordButtonClickEvent(
            CustomId: customId,
            ThreadId: ResolveThreadId(payload.GuildId, payload.Channel, payload.ChannelId),
            MessageId: payload.Message?.Id,
            User: MapUser(user),
            Payload: payload));

        return JsonResponse(new DiscordInteractionResponse(Type: 6));
    }

    [HpdBotEventHandler("modal_submit")]
    private Task<BotAdapterResponse> HandleModalSubmitAsync(BotRequestContext ctx, DiscordInteraction payload)
    {
        _ = ctx;
        var user = GetUser(payload);
        if (user is null) return Task.FromResult(BotAdapterResponse.Ok());

        var customId = payload.Data is { } data && data.TryGetProperty("custom_id", out var cid)
            ? cid.GetString() ?? ""
            : "";

        // The answer form of a request: one text input per question, named by its index.
        if (BotControls.TryParse(customId, out var control) && control.Kind == BotControlKind.Answer)
        {
            var conversation = ConversationOf(payload.GuildId, payload.Channel, payload.ChannelId);
            var values = ExtractModalValues(payload.Data);
            var by = Participant(user);
            _channels.Enqueue(conversation.Key, ct => AnswerFormAsync(conversation, control.Token, values, payload, by, ct));
            return Task.FromResult(JsonResponse(new DiscordInteractionResponse(Type: 6)));
        }

        OnModalSubmit?.Invoke(new DiscordModalSubmitEvent(
            CustomId: customId,
            Values: ExtractModalValues(payload.Data),
            User: MapUser(user),
            Payload: payload));

        return Task.FromResult(JsonResponse(new DiscordInteractionResponse(Type: 6)));
    }

    [HpdBotEventHandler("application_command_autocomplete")]
    private Task<BotAdapterResponse> HandleAutocompleteAsync(BotRequestContext ctx, DiscordInteraction payload)
    {
        _ = ctx;
        var user = GetUser(payload);
        OnAutocomplete?.Invoke(new DiscordAutocompleteEvent(payload, user is null ? null : MapUser(user)));
        return Task.FromResult(JsonResponse(new DiscordInteractionResponse(Type: 8)));
    }

    [HpdBotEventHandler("GATEWAY_MESSAGE_CREATE")]
    private async Task<BotAdapterResponse> HandleGatewayMessageAsync(BotRequestContext ctx, DiscordGatewayMessage data)
    {
        if (data.Author.Bot == true) return BotAdapterResponse.Ok();
        if (!IsMentioned(data)) return BotAdapterResponse.Ok();

        var (conversation, replyTarget) = await ResolveGatewayConversationAsync(data, ctx.CancellationToken);
        _channels.Enqueue(conversation.Key, async ct =>
            await _channels.SendAsync(conversation.Key, await BuildGatewayInputAsync(data, ct), replyTarget, ct));

        return BotAdapterResponse.Ok();
    }

    [HpdBotEventHandler("GATEWAY_MESSAGE_REACTION_ADD")]
    [HpdBotEventHandler("GATEWAY_MESSAGE_REACTION_REMOVE")]
    private async Task<BotAdapterResponse> HandleGatewayReactionAsync(BotRequestContext ctx, DiscordGatewayReaction data)
    {
        var user = data.User ?? data.Member?.User;
        if (user is null || user.Bot == true) return BotAdapterResponse.Ok();

        var added = (ctx.Header("X-Discord-Gateway-Event") ?? "")
            == "GATEWAY_MESSAGE_REACTION_ADD";
        var guildId = data.GuildId ?? DiscordConversation.DirectMessages;
        var threadId = await ResolveGatewayReactionThreadIdAsync(guildId, data, ctx.CancellationToken);

        OnReaction?.Invoke(new DiscordReactionEvent(
            ThreadId: threadId,
            MessageId: data.MessageId,
            Emoji: NormalizeDiscordEmoji(data.Emoji.Name ?? data.Emoji.Id ?? "unknown"),
            Added: added,
            User: MapUser(user)));

        return BotAdapterResponse.Ok();
    }

    // ── IBotChannelRenderer: how a conversation's output looks in Discord ──────

    /// <inheritdoc />
    public async ValueTask StartTurnAsync(BotTurn turn, CancellationToken cancellationToken)
    {
        if (!turn.IsLive)
            return;
        var conversation = DiscordConversation.Parse(turn.Key);
        var target = DiscordReplyTarget.Parse(turn.ReplyTarget);

        // A slash command's deferred response already shows that the bot is thinking; the turn edits it.
        if (target.InteractionToken is { } token)
        {
            turn.Placeholder = InteractionResponseHandle;
            await Api.EditInteractionResponseAsync(
                _config.ApplicationId, token, new DiscordMessagePayload(Content: PlaceholderText, Components: StopRow(turn)), cancellationToken);
            return;
        }

        // A top-level mention is answered in a thread started from it; the thread has the message's ID.
        if (target.ThreadFromMessageId is { } messageId)
        {
            var author = turn.Inputs.FirstOrDefault()?.AuthorName;
            await Api.CreateThreadAsync(
                conversation.ChannelId,
                messageId,
                Truncate(author is null ? "Reply" : $"Reply to {author}", 100),
                cancellationToken);
        }

        turn.Placeholder = await Api.PostMessageAsync(
            conversation.PostChannelId, new DiscordMessagePayload(Content: PlaceholderText, Components: StopRow(turn)), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask UpdateTextAsync(BotTurn turn, BotText text, CancellationToken cancellationToken) =>
        new(ShowTextAsync(turn, text, completed: false, cancellationToken));

    /// <inheritdoc />
    public ValueTask CompleteTextAsync(BotTurn turn, BotText text, CancellationToken cancellationToken) =>
        new(ShowTextAsync(turn, text, completed: true, cancellationToken));

    /// <inheritdoc />
    public async ValueTask FinishTurnAsync(BotTurn turn, BotTurnEnd end, CancellationToken cancellationToken)
    {
        var note = BotChannelText.EndNote(end);
        if (turn.Placeholder is { } placeholder && !turn.PlaceholderUsed)
        {
            await EditAsync(turn, placeholder, note ?? BotChannelText.NoReply, cancellationToken);
            return;
        }

        // The placeholder shows the turn's first message: it keeps that text and loses its Stop button.
        if (turn.Placeholder is { } used && turn.IsLive &&
            turn.Messages.FirstOrDefault(message => message.Handle == used) is { } first &&
            SplitMessage(_formatter.ToDiscordMarkdown(first.Text)) is [var shown, ..])
            await EditAsync(turn, used, shown, cancellationToken);
        if (note is not null)
            await PostAsync(turn.Key, turn, new DiscordMessagePayload(Content: note), cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask PostCardAsync(
        ChannelKey key, BotTurn? turn, CardElement card, CancellationToken cancellationToken)
    {
        var (embed, actionRows) = new DiscordCardRenderer().Render(card);
        await PostAsync(key, turn, new DiscordMessagePayload(
            Content: TruncateContent(CardFallbackText.From(card)),
            Embeds: [embed],
            Components: actionRows.Length > 0 ? [.. actionRows] : null), cancellationToken);
    }

    /// <summary>Posts a request with a button per choice, and an Answer button that opens a form for its questions.</summary>
    [HpdPermissionHandler]
    private async ValueTask<string?> RenderRequestCoreAsync(BotRequest request, CancellationToken cancellationToken)
    {
        var text = TruncateContent(BotChannelText.Request(request, Platform, answerByText: false));
        var handle = await PostAsync(
            request.Key, request.Turn, new DiscordMessagePayload(Content: text, Components: RequestRows(request)), cancellationToken);
        _requestTexts[handle] = text;
        return handle;
    }

    /// <inheritdoc />
    public async ValueTask CloseRequestAsync(BotRequestClosed closed, CancellationToken cancellationToken)
    {
        _requestTexts.TryRemove(closed.Handle, out var text);
        if (closed.Handle.StartsWith(FollowupHandlePrefix, StringComparison.Ordinal))
            return;
        var conversation = DiscordConversation.Parse(closed.Key);
        var status = BotChannelText.Closed(closed);
        await Api.EditMessageAsync(
            conversation.PostChannelId,
            closed.Handle,
            new DiscordMessagePayload(Content: TruncateContent(text is null ? status : $"{text}\n{status}"), Components: []),
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask AcknowledgeAsync(
        BotInbound inbound, AgentAdmission admission, CancellationToken cancellationToken)
    {
        // Every interaction must be answered: a slash command gets a short reply instead of a reaction.
        if (DiscordReplyTarget.Parse(inbound.ReplyTarget).InteractionToken is { } token)
        {
            await Api.EditInteractionResponseAsync(
                _config.ApplicationId, token, new DiscordMessagePayload(Content: BotChannelText.Acknowledgement(admission)), cancellationToken);
            return;
        }

        if (DiscordInputId.TryParseMessage(inbound.Input.ClientInputId, out var messageId))
        {
            var conversation = DiscordConversation.Parse(inbound.Key);
            await Api.AddReactionAsync(conversation.PostChannelId, messageId, BotChannelText.AcknowledgeReaction, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async ValueTask RenderRejectedAsync(
        BotInbound inbound, AgentAdmission.Rejected rejected, CancellationToken cancellationToken)
    {
        var payload = new DiscordMessagePayload(Content: BotChannelText.Rejected);
        if (DiscordReplyTarget.Parse(inbound.ReplyTarget).InteractionToken is { } token)
        {
            await Api.EditInteractionResponseAsync(_config.ApplicationId, token, payload, cancellationToken);
            return;
        }

        var conversation = DiscordConversation.Parse(inbound.Key);
        await Api.PostMessageAsync(conversation.PostChannelId, payload, cancellationToken);
    }

    private async Task ShowTextAsync(BotTurn turn, BotText text, bool completed, CancellationToken ct)
    {
        var chunks = SplitMessage(_formatter.ToDiscordMarkdown(text.Text));
        if (chunks.Count == 0)
            return;

        text.Handle ??= turn.TakePlaceholder();
        if (text.Handle is null)
        {
            // An interaction's later messages are follow-ups, which are posted once, complete.
            if (!completed && DiscordReplyTarget.Parse(turn.ReplyTarget).InteractionToken is not null)
                return;
            text.Handle = await PostAsync(turn.Key, turn, new DiscordMessagePayload(Content: chunks[0]), ct);
        }
        else if (!text.Handle.StartsWith(FollowupHandlePrefix, StringComparison.Ordinal))
        {
            // The placeholder carries the Stop button until the turn ends.
            await EditAsync(turn, text.Handle, chunks[0], ct, text.Handle == turn.Placeholder && turn.IsLive ? StopRow(turn) : null);
        }
        else
        {
            // A follow-up was posted complete and cannot be edited, such as by a later redaction.
            return;
        }

        if (!completed)
            return;
        // Text longer than one message continues in new messages.
        foreach (var rest in chunks.Skip(1))
            await PostAsync(turn.Key, turn, new DiscordMessagePayload(Content: rest), ct);
    }

    // Edits a turn's message: the interaction's response, or a message in the conversation.
    private async Task EditAsync(
        BotTurn turn, string handle, string content, CancellationToken ct, List<DiscordActionRow>? components = null)
    {
        var payload = new DiscordMessagePayload(Content: TruncateContent(content), Components: components ?? []);
        if (handle == InteractionResponseHandle)
        {
            if (DiscordReplyTarget.Parse(turn.ReplyTarget).InteractionToken is { } token)
                await Api.EditInteractionResponseAsync(_config.ApplicationId, token, payload, ct);
            return;
        }

        var conversation = DiscordConversation.Parse(turn.Key);
        await Api.EditMessageAsync(conversation.PostChannelId, handle, payload, ct);
    }

    // Posts a new message where the turn replies: a follow-up of its interaction, or a message in the conversation.
    private async Task<string> PostAsync(ChannelKey key, BotTurn? turn, DiscordMessagePayload payload, CancellationToken ct)
    {
        if (DiscordReplyTarget.Parse(turn?.ReplyTarget).InteractionToken is { } token)
            return FollowupHandlePrefix + await Api.PostInteractionFollowupAsync(_config.ApplicationId, token, payload, ct);

        var conversation = DiscordConversation.Parse(key);
        return await Api.PostMessageAsync(conversation.PostChannelId, payload, ct);
    }

    // ── Inbound helpers ────────────────────────────────────────────────────────

    private bool IsMentioned(DiscordGatewayMessage data)
    {
        if (data.IsMention == true) return true;
        if (data.Mentions.Any(m => m.Id == _config.ApplicationId)) return true;
        return _config.MentionRoleIds.Count > 0 &&
            data.MentionRoles is not null &&
            data.MentionRoles.Any(r => _config.MentionRoleIds.Contains(r));
    }

    // The conversation of an interaction: its thread, or its channel (or direct message).
    private static DiscordConversation ConversationOf(string? guildId, DiscordChannel? channel, string? channelId)
    {
        var guild = guildId ?? DiscordConversation.DirectMessages;
        var chId = channelId ?? "";
        return channel?.Type is 11 or 12 && channel.ParentId is not null
            ? new DiscordConversation(guild, channel.ParentId, chId)
            : new DiscordConversation(guild, chId, "");
    }

    // The conversation of a mention: its thread, its direct message, or for a top-level mention in a server channel the
    // thread the bot starts from it, which has the message's ID.
    private async Task<(DiscordConversation Conversation, string? ReplyTarget)> ResolveGatewayConversationAsync(
        DiscordGatewayMessage data, CancellationToken ct)
    {
        if (data.ChannelType is 11 or 12)
        {
            var guild = data.GuildId ?? DiscordConversation.DirectMessages;
            var parentId = data.Thread?.ParentId ?? await FetchThreadParentIdAsync(data.ChannelId, ct);
            return string.IsNullOrEmpty(parentId)
                ? (new DiscordConversation(guild, data.ChannelId, ""), null)
                : (new DiscordConversation(guild, parentId, data.ChannelId), null);
        }

        if (data.GuildId is null)
            return (new DiscordConversation(DiscordConversation.DirectMessages, data.ChannelId, ""), null);

        return (new DiscordConversation(data.GuildId, data.ChannelId, data.Id), DiscordReplyTarget.ThreadFromMessage(data.Id));
    }

    private static string ResolveThreadId(string? guildId, DiscordChannel? channel, string? channelId)
    {
        var conversation = ConversationOf(guildId, channel, channelId);
        return DiscordThreadId.Format(conversation.GuildId, conversation.ChannelId, conversation.ThreadId);
    }

    private async Task<string> ResolveGatewayReactionThreadIdAsync(string guildId, DiscordGatewayReaction data, CancellationToken ct)
    {
        if (data.ChannelType is 11 or 12)
        {
            var parentId = await FetchThreadParentIdAsync(data.ChannelId, ct);
            if (!string.IsNullOrEmpty(parentId))
                return DiscordThreadId.Format(guildId, parentId, data.ChannelId);
        }

        return DiscordThreadId.Format(guildId, data.ChannelId, "");
    }

    private async Task<string?> FetchThreadParentIdAsync(string threadChannelId, CancellationToken ct)
    {
        if (_threadParentCache.TryGetValue(threadChannelId, out var cached) &&
            cached.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            return cached.ParentId;
        }

        if (_api is null)
            return null;

        var channel = await _api.FetchChannelAsync(threadChannelId, ct);
        if (string.IsNullOrEmpty(channel?.ParentId))
            return null;

        _threadParentCache[threadChannelId] = new DiscordThreadParentCacheEntry(
            channel.ParentId,
            DateTimeOffset.UtcNow.Add(ThreadParentCacheTtl));
        return channel.ParentId;
    }

    private static DiscordUser? GetUser(DiscordInteraction payload)
        => payload.Member?.User ?? payload.User;

    private static ChannelInput BuildInteractionInput(DiscordInteraction payload, DiscordUser user)
    {
        var (command, text) = ParseSlashCommand(payload.Data);
        return new ChannelInput
        {
            Sender = new ChannelParticipant(user.Id, user.GlobalName ?? user.Username),
            Text = $"{command} {text}".Trim(),
            ClientInputId = DiscordInputId.ForInteraction(payload.Id),
        };
    }

    // The message's text, and its attachments downloaded into the input; one too large or failing is named in the text.
    private async Task<ChannelInput> BuildGatewayInputAsync(DiscordGatewayMessage data, CancellationToken ct)
    {
        var text = _formatter.ToPlainText(data.Content).Trim();
        List<AIContent> contents = [];
        List<string> skipped = [];
        foreach (var attachment in data.Attachments)
        {
            if (await DownloadAsync(attachment, ct) is { } content)
                contents.Add(content);
            else
                skipped.Add(attachment.Filename);
        }
        if (skipped.Count > 0)
        {
            var note = $"[Attached but not read: {string.Join(", ", skipped)}]";
            text = text.Length == 0 ? note : $"{text}\n{note}";
        }

        return new ChannelInput
        {
            Sender = new ChannelParticipant(data.Author.Id, data.Author.GlobalName ?? data.Author.Username),
            Text = text.Length == 0 ? null : text,
            Contents = contents,
            ClientInputId = DiscordInputId.ForMessage(data.Id),
        };
    }

    private async Task<AIContent?> DownloadAsync(DiscordAttachment attachment, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(attachment.Url) || attachment.Size > _config.MaxAttachmentBytes || _api is null)
            return null;
        try
        {
            var bytes = await _api.DownloadAttachmentAsync(attachment.Url, _config.MaxAttachmentBytes, ct);
            return bytes is null
                ? null
                : new DataContent(bytes, attachment.ContentType ?? "application/octet-stream") { Name = attachment.Filename };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Downloading Discord attachment {AttachmentId} failed.", attachment.Id);
            return null;
        }
    }

    // ── The bot's own buttons and commands ────────────────────────────────────

    private const int Ephemeral = 64;

    private static bool IsStopCommand(JsonElement? data) =>
        data is { } command && command.TryGetProperty("name", out var name) && name.GetString() == "stop";

    private async Task StopCommandAsync(
        DiscordConversation conversation, DiscordInteraction payload, ChannelParticipant by, CancellationToken ct)
    {
        var note = await _channels.ClickAsync(conversation.Key, new BotControl(BotControlKind.Stop, "", 0, null), by, payload.Id, ct);
        await Api.EditInteractionResponseAsync(
            _config.ApplicationId, payload.Token, new DiscordMessagePayload(Content: note ?? "Stopped."), ct);
    }

    private async Task ClickAsync(
        DiscordConversation conversation, BotControl control, DiscordInteraction payload, ChannelParticipant by, CancellationToken ct)
    {
        var note = await _channels.ClickAsync(conversation.Key, control, by, payload.Id, ct);
        if (note is not null)
            await TellAsync(payload, note, ct);
    }

    // The request's form: a text input per question (Discord allows five), each named by the question's index.
    private async Task<BotAdapterResponse> OpenAnswerFormAsync(DiscordConversation conversation, string token, CancellationToken ct)
    {
        var pending = await _channels.GetPendingRequestByTokenAsync(conversation.Key, token, ct);
        if (pending?.Prompt is not { Answerable: true, Questions.Count: > 0 } prompt)
        {
            return JsonResponse(new DiscordInteractionResponse(
                Type: 4, new DiscordMessagePayload(Content: BotChannelText.NotAnswered(AgentRespondStatus.NotFound), Flags: Ephemeral)));
        }
        return BotAdapterResponse.Json(
            new DiscordModalResponse(9, BuildAnswerForm(pending.RequestId, prompt)),
            DiscordBotJsonContext.Default.DiscordModalResponse);
    }

    internal static DiscordModal BuildAnswerForm(string requestId, ChannelRequestPrompt prompt) => new(
        BotControls.Answer(requestId),
        Truncate(prompt.Title, 45),
        [.. prompt.Questions.Take(5).Select((question, index) => new DiscordModalRow(1,
        [
            new DiscordTextInput(
                4,
                index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                question.Options is { Length: > 0 } ? 1 : 2,
                Truncate(question.Text, 45),
                question.Options is { Length: > 0 } options
                    ? Truncate(string.Join(", ", options.Select((option, n) => $"{n + 1}. {option.Label}")), 100)
                    : null)
        ]))]);

    private async Task AnswerFormAsync(
        DiscordConversation conversation,
        string token,
        IReadOnlyDictionary<string, string> values,
        DiscordInteraction payload,
        ChannelParticipant by,
        CancellationToken ct)
    {
        var pending = await _channels.GetPendingRequestByTokenAsync(conversation.Key, token, ct);
        if (pending?.Prompt is not { } prompt)
        {
            await TellAsync(payload, BotChannelText.NotAnswered(AgentRespondStatus.NotFound), ct);
            return;
        }
        var answers = BotQuestionAnswers.FromValues(prompt, index =>
            values.GetValueOrDefault(index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var result = await _channels.AnswerAsync(conversation.Key, pending.RequestId, answers, by, ct);
        if (!result.Accepted)
            await TellAsync(payload, BotChannelText.NotAnswered(result.Status), ct);
    }

    // A note only the person who clicked sees.
    private async Task TellAsync(DiscordInteraction payload, string text, CancellationToken ct)
    {
        try
        {
            await Api.PostInteractionFollowupAsync(
                _config.ApplicationId, payload.Token, new DiscordMessagePayload(Content: text, Flags: Ephemeral), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Posting an ephemeral Discord message failed.");
        }
    }

    /// <summary>The Stop button of a live turn's placeholder.</summary>
    internal static List<DiscordActionRow> StopRow(BotTurn turn) =>
        [new DiscordActionRow([new DiscordButton(4, "Stop", BotControls.Stop(turn.ThreadExecutionId, 100))])];

    /// <summary>A request's buttons: Answer… for its questions, then one per choice; none when it can't be answered here.</summary>
    internal static List<DiscordActionRow>? RequestRows(BotRequest request)
    {
        if (request.Prompt is not { Answerable: true } prompt)
            return null;
        List<DiscordButton> buttons = [];
        if (prompt.Questions.Count > 0 && prompt.CreateAnswersResponse is not null)
            buttons.Add(new DiscordButton(1, "Answer…", BotControls.Answer(request.RequestId)));
        for (var index = 0; index < prompt.Choices.Count && buttons.Count < 25; index++)
        {
            var choice = prompt.Choices[index];
            buttons.Add(new DiscordButton(
                choice.Kind switch
                {
                    ChannelRequestChoiceKind.Approve => 3,
                    ChannelRequestChoiceKind.Deny => 4,
                    _ => 2,
                },
                Truncate(choice.Label, 80),
                BotControls.Choice(request.RequestId, index)));
        }
        return buttons.Count == 0 ? null : [.. buttons.Chunk(5).Select(row => new DiscordActionRow([.. row]))];
    }

    private static ChannelParticipant Participant(DiscordUser user) => new(user.Id, user.GlobalName ?? user.Username);

    private static (string Command, string Text) ParseSlashCommand(JsonElement? data)
    {
        if (data is null) return ("/unknown", "");
        var name = data.Value.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        var commandParts = new List<string> { $"/{name}" };
        var valueParts = new List<string>();

        if (data.Value.TryGetProperty("options", out var options))
            CollectOptions(options, commandParts, valueParts);

        return (string.Join(" ", commandParts), string.Join(" ", valueParts).Trim());
    }

    private static void CollectOptions(JsonElement options, List<string> commandParts, List<string> valueParts)
    {
        foreach (var opt in options.EnumerateArray())
        {
            if (opt.TryGetProperty("value", out var value))
                valueParts.Add(value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText());
            else if (opt.TryGetProperty("options", out var nested))
            {
                if (opt.TryGetProperty("name", out var name))
                    commandParts.Add(name.GetString() ?? "");
                CollectOptions(nested, commandParts, valueParts);
            }
        }
    }

    private static IReadOnlyDictionary<string, string> ExtractModalValues(JsonElement? data)
    {
        var result = new Dictionary<string, string>();
        if (data is null || !data.Value.TryGetProperty("components", out var rows)) return result;

        foreach (var row in rows.EnumerateArray())
        {
            if (!row.TryGetProperty("components", out var inputs)) continue;
            foreach (var input in inputs.EnumerateArray())
            {
                var customId = input.TryGetProperty("custom_id", out var cid) ? cid.GetString() : null;
                var value = input.TryGetProperty("value", out var v) ? v.GetString() : null;
                if (customId is not null && value is not null)
                    result[customId] = value;
            }
        }

        return result;
    }

    private static DiscordUserInfo MapUser(DiscordUser user) => new(
        UserId: user.Id,
        UserName: user.Username,
        FullName: user.GlobalName ?? user.Username,
        IsBot: user.Bot ?? false);

    /// <summary>Splits text into Discord messages of at most 2000 characters, at a paragraph or line break when it can.</summary>
    internal static IReadOnlyList<string> SplitMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        var chunks = new List<string>();
        var remaining = text;
        while (remaining.Length > MessageLimit)
        {
            var splitAt = remaining[..MessageLimit].LastIndexOf("\n\n", StringComparison.Ordinal);
            if (splitAt <= 0)
                splitAt = remaining[..MessageLimit].LastIndexOf('\n');
            if (splitAt <= 0)
                splitAt = char.IsHighSurrogate(remaining[MessageLimit - 1]) ? MessageLimit - 1 : MessageLimit;

            chunks.Add(remaining[..splitAt].TrimEnd());
            remaining = remaining[splitAt..].TrimStart();
        }

        if (!string.IsNullOrWhiteSpace(remaining))
            chunks.Add(remaining);
        return chunks;
    }

    private static string TruncateContent(string content)
        => content.Length <= MessageLimit ? content : content[..(MessageLimit - 3)] + "...";

    private static string Truncate(string value, int maximumLength)
        => value.Length <= maximumLength ? value : value[..(maximumLength - 1)] + "…";

    private static string NormalizeDiscordEmoji(string emojiName)
        => BotEmojiResolver.ToDiscordName(emojiName);

    private static bool CryptographicEquals(string left, string right)
    {
        var leftBytes = System.Text.Encoding.UTF8.GetBytes(left);
        var rightBytes = System.Text.Encoding.UTF8.GetBytes(right);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static BotAdapterResponse JsonResponse(DiscordInteractionResponse response)
        => BotAdapterResponse.Json(response, DiscordBotJsonContext.Default.DiscordInteractionResponse);

    private sealed record DiscordThreadParentCacheEntry(
        string ParentId,
        DateTimeOffset ExpiresAtUtc);
}

[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordInteraction))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordCommandOption))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordGatewayMessage))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordGatewayReaction))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordInteractionResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordModalResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordMessagePayload))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordEmbed))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordActionRow))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordButton))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordOpenDmRequest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordCreateThreadRequest))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordChannelInfo))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordUserProfile))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<DiscordMessage>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordThreadListResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordGatewayBotResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordGatewayFrame))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordGatewayOutgoingFrame))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordGatewayIdentifyPayload))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordGatewayIdentifyProperties))]
[System.Text.Json.Serialization.JsonSerializable(typeof(DiscordGatewayResumePayload))]
[System.Text.Json.Serialization.JsonSerializable(typeof(JsonElement))]
internal partial class DiscordBotJsonContext : System.Text.Json.Serialization.JsonSerializerContext { }
