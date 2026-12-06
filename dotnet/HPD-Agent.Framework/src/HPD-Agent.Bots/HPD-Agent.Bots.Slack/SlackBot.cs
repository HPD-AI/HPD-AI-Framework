using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using HPD.Agent;
using HPD.Agent.Bots.Cards;
using HPD.Agent.Bots.AspNetCore.Verification;
using HPD.Agent.Bots.Slack.Payloads;
using HPD.Agent.Bots.Slack.SocketMode;
using HPD.Agent.Bots.Streaming;
using HPD.Agent.Channels;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

[assembly: InternalsVisibleTo("HPD-Agent.Bots.Tests")]

namespace HPD.Agent.Bots.Slack;

// ── Bot event types ────────────────────────────────────────────────────────

/// <summary>Raised when a slash command is received.</summary>
public record SlackSlashCommandReceivedEvent(
    SlackSlashCommandPayload Payload,
    string UserName);

/// <summary>Raised when a Slack reaction is added or removed on any message.</summary>
public record SlackReactionReceivedEvent(
    SlackReactionEvent Payload,
    string? TeamId);

/// <summary>Raised when a Slack block action is not one of the bot's own controls (stop, request answers).</summary>
public record SlackBlockActionReceivedEvent(
    SlackAction Action,
    SlackBlockActionsPayload Payload);

/// <summary>Raised on view_submission of a modal that is not the bot's own answer form.</summary>
public record SlackViewSubmittedEvent(
    string CallbackId,
    string ViewId,
    IReadOnlyDictionary<string, string> Values,
    string? PrivateMetadata,
    string? ContextId,
    SlackUser User);

/// <summary>Raised on view_closed.</summary>
public record SlackViewClosedEvent(
    string CallbackId,
    string ViewId,
    string? PrivateMetadata,
    string? ContextId,
    SlackUser User);

/// <summary>Raised when assistant thread context changes (user navigates channels).</summary>
public record SlackAssistantContextChangedReceivedEvent(
    SlackAssistantContextChangedEvent Payload);

/// <summary>Raised when user opens the bot's Home tab.</summary>
public record SlackAppHomeOpenedReceivedEvent(
    SlackAppHomeOpenedPayload Payload);

// ── Main adapter class ─────────────────────────────────────────────────────────

/// <summary>
/// Connects HPD agents to Slack through runtime channels: each Slack thread (or a direct message's top level) is one
/// conversation, keyed <c>slack</c> / <c>{team}:{channel}:{thread_ts}</c>.
/// </summary>
/// <remarks>
/// <para>Inbound events are acknowledged at once (Slack wants an answer within 3 seconds); the message is then sent to
/// its conversation with <see cref="BotChannels.SendAsync"/>, with <c>ClientInputId</c> <c>slack:{channel}:{ts}</c>
/// (so the <c>message</c> and <c>app_mention</c> deliveries of one message are admitted once) or
/// <c>slack:cmd:{trigger_id}</c> for a slash command. Shared files are downloaded into the input's contents.</para>
/// <para>A turn posts a placeholder with a Stop button, streams its text into it (or with Slack's native streaming in
/// assistant threads), and posts cards after the text. A message that joins a running turn gets a reaction instead of a
/// reply. Requests are posted with their choices as buttons; questions open a form.</para>
/// </remarks>
[HpdSocketTransport(typeof(SlackSocketModeService), ConfigProperty = nameof(SlackBotConfig.AppToken))]
[HpdBot("slack")]
[HpdStreaming(StreamingStrategy.PostAndEdit, EditIntervalMs = 500)]
public partial class SlackBot : IBotChannelRenderer, IAsyncDisposable
{
    internal const string StopActionId = "hpd:stop";
    internal const string AnswerActionId = "hpd:answer";
    internal const string ChoiceActionPrefix = "hpd:req:";
    internal const string AnswerCallbackId = "hpd:answer";
    internal const string JoinedReaction = "eyes";
    internal const string QueuedReaction = "hourglass_flowing_sand";
    private const string StreamHandlePrefix = "stream:";
    private const int SectionLimit = 3000;
    private const int MaxSectionsPerMessage = 45;
    private const int FallbackLimit = 3000;
    private const string NoReplyText = "_(no reply)_";

    private static readonly Regex SlackUserId = new("^[UW][A-Z0-9]+$", RegexOptions.CultureInvariant);

    private readonly SlackBotConfig _config;
    private readonly SlackApiClient _api;
    private readonly ILogger _logger;
    private readonly SlackFormatConverter _formatter = new();
    private readonly SlackUserCache _userCache;
    private readonly BotChannels _channels;
    // Inputs queued behind a running turn and marked with QueuedReaction, by ClientInputId.
    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.Ordinal);
    // The text of each request message shown, by its ts, to keep when the request closes.
    private readonly ConcurrentDictionary<string, string> _requestTexts = new(StringComparer.Ordinal);

    /// <summary>Creates the Slack bot.</summary>
    /// <param name="options">The bot's configuration.</param>
    /// <param name="host">The hosted runtime whose channels the bot uses.</param>
    /// <param name="api">The Slack Web API client.</param>
    /// <param name="streamingOptions">The <c>slack</c> streaming options; the generated registration sets them from <see cref="HpdStreamingAttribute"/>.</param>
    /// <param name="logger">Logs Slack and channel failures.</param>
    public SlackBot(
        IOptions<SlackBotConfig> options,
        HPDAgentHost host,
        SlackApiClient api,
        IOptionsMonitor<BotStreamingOptions>? streamingOptions = null,
        ILogger<SlackBot>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(api);
        _config = options.Value;
        _api = api;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _userCache = new SlackUserCache(api);
        _channels = new BotChannels(
            host,
            SlackConversation.Kind,
            this,
            _config,
            streamingOptions?.Get(SlackConversation.Kind),
            _logger);
    }

    /// <summary>
    /// The bot's conversations, for your own code: open one, send to it, or stop its turn. Keys are
    /// <c>slack</c> / <c>{team}:{channel}:{thread_ts}</c>.
    /// </summary>
    public BotChannels Channels => _channels;

    /// <summary>Stops reading the bot's conversations. Running turns go on and are shown when they are read again.</summary>
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return _channels.DisposeAsync();
    }

    // ── Pre-dispatch: signature verification ───────────────────────────────────

    [HpdBotPreDispatch]
    private async Task<BotAdapterResponse?> PreDispatchAsync(BotRequestContext ctx, byte[] bodyBytes)
    {
        // url_verification challenge must respond without signature check (Slack sends none)
        var quickType = ExtractJsonType(bodyBytes);
        if (quickType == "url_verification")
            return null; // let it fall through to the handler

        if (!WebhookSignatureVerifier.Verify(
            HmacFormat.V0TimestampBody,
            bodyBytes,
            ctx.Headers,
            _config.SigningSecret,
            "X-Slack-Signature",
            "X-Slack-Request-Timestamp",
            300))
        {
            return BotAdapterResponse.Status(401);
        }

        return null; // verified — continue
    }

    // ── Body extractor: form-urlencoded interactive payloads ───────────────────

    [HpdBotEnvelopeExtractor]
    private (string? eventType, byte[] dispatchBytes) ExtractDispatch(
        BotRequestContext ctx, byte[] bodyBytes)
    {
        // Slack sends interactive payloads (block_actions, view_submission, etc.) as form-urlencoded
        var contentType = ctx.Header("Content-Type") ?? "";
        if (contentType.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            var form = Encoding.UTF8.GetString(bodyBytes);
            var payloadJson = HttpUtility.ParseQueryString(form)["payload"];
            if (payloadJson is not null)
            {
                var payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
                return (ExtractJsonType(payloadBytes), payloadBytes);
            }
        }

        // JSON events: outer type or inner event.type for event_callback
        return (ExtractEventType(bodyBytes), bodyBytes);
    }

    // ── Type extraction helpers ────────────────────────────────────────────────

    private static string? ExtractJsonType(byte[] bodyBytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            if (doc.RootElement.TryGetProperty("type", out var t)) return t.GetString();
        }
        catch { }
        return null;
    }

    private static string? ExtractEventType(byte[] bodyBytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            var root = doc.RootElement;
            if (root.TryGetProperty("type", out var outerType))
            {
                var outer = outerType.GetString();
                if (outer == "event_callback" &&
                    root.TryGetProperty("event", out var evt) &&
                    evt.TryGetProperty("type", out var innerType))
                {
                    return innerType.GetString();
                }
                return outer;
            }
        }
        catch { }
        return null;
    }

    // ── Bot events (user code subscribes to these) ─────────────────────────

    public event Action<SlackSlashCommandReceivedEvent>? OnSlashCommand;
    public event Action<SlackReactionReceivedEvent>? OnReaction;
    public event Action<SlackBlockActionReceivedEvent>? OnBlockAction;
    public event Action<SlackViewSubmittedEvent>? OnViewSubmission;
    public event Action<SlackViewClosedEvent>? OnViewClosed;
    public event Action<SlackAssistantContextChangedReceivedEvent>? OnAssistantContextChanged;
    public event Action<SlackAppHomeOpenedReceivedEvent>? OnAppHomeOpened;


    // ── Bot event handlers ───────────────────────────────────────────────────────

    [HpdBotEventHandler("url_verification")]
    private Task<BotAdapterResponse> HandleUrlVerificationAsync(
        BotRequestContext ctx, SlackEventEnvelope envelope)
    {
        var body = System.Text.Encoding.UTF8.GetBytes($"{{\"challenge\":\"{envelope.Challenge}\"}}");
        _ = ctx;
        return Task.FromResult(new BotAdapterResponse
        {
            ContentType = "application/json",
            Body = body,
        });
    }

    [HpdBotEventHandler("app_mention")]
    [HpdBotEventHandler("message")]
    private Task<BotAdapterResponse> HandleMessageAsync(
        BotRequestContext ctx, SlackEventEnvelope envelope)
    {
        AcceptMessage(envelope);
        return Task.FromResult(BotAdapterResponse.Ok());
    }

    [HpdBotEventHandler("reaction_added")]
    [HpdBotEventHandler("reaction_removed")]
    private Task<BotAdapterResponse> HandleReactionAsync(
        BotRequestContext ctx, SlackEventEnvelope envelope)
    {
        AcceptReaction(envelope);
        return Task.FromResult(BotAdapterResponse.Ok());
    }

    [HpdBotEventHandler("assistant_thread_started")]
    private async Task<BotAdapterResponse> HandleAssistantThreadStartedAsync(
        BotRequestContext ctx, SlackEventEnvelope envelope)
    {
        await AcceptAssistantThreadStartedAsync(envelope, ctx.CancellationToken);
        return BotAdapterResponse.Ok();
    }

    [HpdBotEventHandler("assistant_thread_context_changed")]
    private Task<BotAdapterResponse> HandleAssistantContextChangedAsync(
        BotRequestContext ctx, SlackEventEnvelope envelope)
    {
        AcceptAssistantContextChanged(envelope);
        return Task.FromResult(BotAdapterResponse.Ok());
    }

    [HpdBotEventHandler("app_home_opened")]
    private Task<BotAdapterResponse> HandleAppHomeOpenedAsync(
        BotRequestContext ctx, SlackEventEnvelope envelope)
    {
        AcceptAppHomeOpened(envelope);
        return Task.FromResult(BotAdapterResponse.Ok());
    }

    // Slash commands arrive as form-urlencoded with a `command` field (no `payload` wrapper).
    // The generator detects form-urlencoded Content-Type + `command` field and routes here.

    [HpdBotEventHandler("slash_command")]
    private Task<BotAdapterResponse> HandleSlashCommandAsync(
        BotRequestContext ctx, SlackSlashCommandPayload payload)
    {
        AcceptSlashCommand(payload);
        return Task.FromResult(BotAdapterResponse.Ok());
    }

    // Interactive payloads arrive as form-urlencoded with a `payload` JSON field.
    // The generator detects Content-Type and routes accordingly.

    [HpdBotEventHandler("block_actions")]
    private Task<BotAdapterResponse> HandleBlockActionsAsync(
        BotRequestContext ctx, SlackBlockActionsPayload payload)
    {
        AcceptBlockActions(payload);
        return Task.FromResult(BotAdapterResponse.Ok());
    }

    [HpdBotEventHandler("view_submission")]
    private Task<BotAdapterResponse> HandleViewSubmissionAsync(
        BotRequestContext ctx, SlackViewSubmissionPayload payload)
    {
        AcceptViewSubmission(payload);
        return Task.FromResult(BotAdapterResponse.Ok());
    }

    [HpdBotEventHandler("view_closed")]
    private Task<BotAdapterResponse> HandleViewClosedAsync(
        BotRequestContext ctx, SlackViewClosedPayload payload)
    {
        AcceptViewClosed(payload);
        return Task.FromResult(BotAdapterResponse.Ok());
    }

    // ── Inbound: shared by the HTTP and Socket Mode paths ──────────────────────
    // Each handler returns at once; the work that calls Slack or the runtime is queued on the conversation.

    private void AcceptMessage(SlackEventEnvelope envelope)
    {
        var ev = DeserializeEvent<SlackMessageEvent>(envelope.Event);
        if (ShouldSkip(ev))
            return;

        var conversation = new SlackConversation(envelope.TeamId ?? "", ev!.Channel!, GetThreadTs(ev));
        _logger.LogDebug(
            "Received Slack message. Conversation={Key}, Type={Type}, Subtype={Subtype}",
            conversation.Key,
            ev.Type,
            ev.Subtype);

        _channels.Enqueue(conversation.Key, async ct =>
        {
            var input = await BuildInputAsync(ev, ct);
            await _channels.SendAsync(conversation.Key, input, cancellationToken: ct);
        });
    }

    private void AcceptSlashCommand(SlackSlashCommandPayload payload)
    {
        // Slash commands have no thread: they belong to the channel's (or direct message's) top level.
        var conversation = new SlackConversation(payload.TeamId ?? "", payload.ChannelId, "");
        _channels.Enqueue(conversation.Key, async ct =>
        {
            var userName = await DisplayNameAsync(payload.UserId, ct);
            OnSlashCommand?.Invoke(new SlackSlashCommandReceivedEvent(payload, userName));
            await _channels.SendAsync(conversation.Key, new ChannelInput
            {
                Sender = new ChannelParticipant(payload.UserId, userName),
                Text = $"{payload.Command} {payload.Text}".Trim(),
                ClientInputId = SlackInputId.ForCommand(payload.TriggerId),
            }, cancellationToken: ct);
        });
    }

    private void AcceptReaction(SlackEventEnvelope envelope)
    {
        var ev = DeserializeEvent<SlackReactionEvent>(envelope.Event);
        if (ev is not null)
            OnReaction?.Invoke(new SlackReactionReceivedEvent(ev, envelope.TeamId));
    }

    private async Task AcceptAssistantThreadStartedAsync(SlackEventEnvelope envelope, CancellationToken ct)
    {
        var ev = DeserializeEvent<SlackAssistantThreadStartedEvent>(envelope.Event);
        if (ev is null)
            return;
        var thread = ev.AssistantThread;
        await _api.TrySetAssistantStatusAsync(thread.ChannelId, thread.ThreadTs, "Ready", ct);
    }

    private void AcceptAssistantContextChanged(SlackEventEnvelope envelope)
    {
        var ev = DeserializeEvent<SlackAssistantContextChangedEvent>(envelope.Event);
        if (ev is not null)
            OnAssistantContextChanged?.Invoke(new SlackAssistantContextChangedReceivedEvent(ev));
    }

    private void AcceptAppHomeOpened(SlackEventEnvelope envelope)
    {
        var ev = DeserializeEvent<SlackAppHomeOpenedPayload>(envelope.Event);
        if (ev?.Tab == "home")
            OnAppHomeOpened?.Invoke(new SlackAppHomeOpenedReceivedEvent(ev));
    }

    private void AcceptBlockActions(SlackBlockActionsPayload payload)
    {
        foreach (var action in payload.Actions)
        {
            if (!TryReadControl(action.ActionId, action.Value, out var conversation, out var id))
            {
                OnBlockAction?.Invoke(new SlackBlockActionReceivedEvent(action, payload));
                continue;
            }

            var key = conversation.Key;
            var by = Participant(payload.User);
            if (action.ActionId == StopActionId)
                _channels.Enqueue(key, ct => StopAsync(key, id, action.ActionTs, ct));
            else if (action.ActionId == AnswerActionId)
                _channels.Enqueue(key, ct => OpenAnswerFormAsync(conversation, id, payload.TriggerId, by, ct));
            else
                _channels.Enqueue(key, ct => AnswerChoiceAsync(conversation, id, action.ActionId[ChoiceActionPrefix.Length..], by, ct));
        }
    }

    private void AcceptViewSubmission(SlackViewSubmissionPayload payload)
    {
        if (payload.View.CallbackId == AnswerCallbackId)
        {
            if (TryReadTarget(payload.View.PrivateMetadata, out var conversation, out var requestId))
            {
                var values = FlattenViewState(payload.View.State.Values);
                var by = Participant(payload.User);
                _channels.Enqueue(conversation.Key, ct => AnswerQuestionsAsync(conversation, requestId, values, by, ct));
            }
            return;
        }

        var (contextId, privateMetadata) = SlackModalConverter.DecodeMetadata(payload.View.PrivateMetadata);
        OnViewSubmission?.Invoke(new SlackViewSubmittedEvent(
            CallbackId:      payload.View.CallbackId ?? "",
            ViewId:          payload.View.Id,
            Values:          FlattenViewState(payload.View.State.Values),
            PrivateMetadata: privateMetadata,
            ContextId:       contextId,
            User:            payload.User));
    }

    private void AcceptViewClosed(SlackViewClosedPayload payload)
    {
        var (contextId, privateMetadata) = SlackModalConverter.DecodeMetadata(payload.View.PrivateMetadata);
        OnViewClosed?.Invoke(new SlackViewClosedEvent(
            CallbackId:      payload.View.CallbackId ?? "",
            ViewId:          payload.View.Id,
            PrivateMetadata: privateMetadata,
            ContextId:       contextId,
            User:            payload.User));
    }

    // ── Inbound work ───────────────────────────────────────────────────────────

    private async Task<ChannelInput> BuildInputAsync(SlackMessageEvent ev, CancellationToken ct)
    {
        var userId = ev.User ?? ev.BotId ?? "unknown";
        var userName = ev.Username ?? await DisplayNameAsync(userId, ct);
        var text = _formatter.ToPlainText(await ResolveMentionsAsync(ev.Text ?? "", ct));

        List<AIContent> contents = [];
        List<string> skipped = [];
        foreach (var file in ev.Files ?? [])
        {
            if (await DownloadAsync(file, ct) is { } content)
                contents.Add(content);
            else
                skipped.Add(file.Name ?? file.Id);
        }
        if (skipped.Count > 0)
        {
            var note = $"[Attached but not read: {string.Join(", ", skipped)}]";
            text = text.Length == 0 ? note : $"{text}\n{note}";
        }

        return new ChannelInput
        {
            Sender = new ChannelParticipant(userId, userName),
            Text = text.Length == 0 ? null : text,
            Contents = contents,
            ClientInputId = SlackInputId.ForMessage(ev.Channel!, ev.Ts!),
        };
    }

    // A shared file, downloaded with the bot token; null when it has no download URL, is too large, or fails.
    private async Task<AIContent?> DownloadAsync(SlackFileInfo file, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(file.UrlPrivateDownload) || file.Size > _config.MaxAttachmentBytes)
            return null;
        try
        {
            var bytes = await _api.DownloadFileAsync(file.UrlPrivateDownload, _config.MaxAttachmentBytes, ct);
            return bytes is null
                ? null
                : new DataContent(bytes, file.MimeType ?? "application/octet-stream") { Name = file.Name };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Downloading Slack file {FileId} failed.", file.Id);
            return null;
        }
    }

    private async Task<string> DisplayNameAsync(string userId, CancellationToken ct)
    {
        try
        {
            return await _userCache.GetDisplayNameAsync(userId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Looking up Slack user {UserId} failed.", userId);
            return userId;
        }
    }

    private async Task<string> ResolveMentionsAsync(string text, CancellationToken ct)
    {
        try
        {
            return await _userCache.ResolveInlineMentionsAsync(text, _config.BotUserId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Resolving Slack mentions failed.");
            return text;
        }
    }

    private async Task StopAsync(ChannelKey key, string threadExecutionId, string actionTs, CancellationToken ct)
    {
        var result = await _channels.InterruptAsync(
            key, $"slack:stop:{actionTs}", threadExecutionId, "slack:stop-button", ct);
        _logger.LogDebug("Slack stop button. Conversation={Key}, Result={Disposition}", key, result.Disposition);
    }

    private async Task AnswerChoiceAsync(
        SlackConversation conversation, string requestId, string choiceId, ChannelParticipant by, CancellationToken ct)
    {
        var result = await _channels.RespondAsync(conversation.Key, requestId, choiceId, by, ct);
        if (!result.Accepted)
            await TellAsync(conversation, by.Id, NotAnsweredText(result.Status), ct);
    }

    private async Task OpenAnswerFormAsync(
        SlackConversation conversation, string requestId, string triggerId, ChannelParticipant by, CancellationToken ct)
    {
        var pending = await _channels.GetPendingRequestAsync(conversation.Key, requestId, ct);
        if (pending?.Prompt is not { Answerable: true, Questions.Count: > 0 } prompt)
        {
            await TellAsync(conversation, by.Id, NotAnsweredText(AgentRespondStatus.NotFound), ct);
            return;
        }
        await _api.OpenModalAsync(triggerId, BuildAnswerForm(conversation.Key, requestId, prompt), ct);
    }

    private async Task AnswerQuestionsAsync(
        SlackConversation conversation,
        string requestId,
        IReadOnlyDictionary<string, string> values,
        ChannelParticipant by,
        CancellationToken ct)
    {
        var pending = await _channels.GetPendingRequestAsync(conversation.Key, requestId, ct);
        if (pending?.Prompt is not { } prompt)
        {
            await TellAsync(conversation, by.Id, NotAnsweredText(AgentRespondStatus.NotFound), ct);
            return;
        }

        var result = await _channels.AnswerAsync(conversation.Key, requestId, ReadAnswers(prompt, values), by, ct);
        if (!result.Accepted)
            await TellAsync(conversation, by.Id, NotAnsweredText(result.Status), ct);
    }

    private async Task TellAsync(SlackConversation conversation, string userId, string text, CancellationToken ct)
    {
        try
        {
            await _api.PostEphemeralAsync(conversation.Channel, userId, text, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Posting an ephemeral Slack message failed.");
        }
    }

    // ── IBotChannelRenderer: how a conversation's output looks in Slack ────────

    /// <inheritdoc />
    public async ValueTask StartTurnAsync(BotTurn turn, CancellationToken cancellationToken)
    {
        var conversation = SlackConversation.Parse(turn.Key);

        // Inputs that waited behind the last turn lose their hourglass when their own turn starts.
        foreach (var input in turn.Inputs)
        {
            if (input.ClientInputId is { } id &&
                _queued.TryRemove(id, out _) &&
                SlackInputId.TryParseMessage(id, out var channel, out var ts))
            {
                try { await _api.RemoveReactionAsync(channel, ts, QueuedReaction, cancellationToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Removing a Slack reaction failed."); }
            }
        }

        if (!turn.IsLive)
            return;

        StateOf(turn);
        if (_config.UseNativeStreaming &&
            conversation.IsAssistantThread &&
            conversation.TeamId.Length > 0 &&
            turn.Inputs.FirstOrDefault()?.AuthorId is { Length: > 0 } recipientUserId)
        {
            var streamTs = await _api.StartStreamAsync(
                conversation.Channel, conversation.ThreadTs, recipientUserId, conversation.TeamId, cancellationToken);
            turn.Placeholder = StreamHandlePrefix + streamTs;
            return;
        }

        turn.Placeholder = await _api.PostMessageAsync(
            conversation.Channel, conversation.ThreadTs, "…", MessageBlocks(["…"], turn), cancellationToken);
        if (conversation.IsAssistantThread)
            await _api.TrySetAssistantStatusAsync(conversation.Channel, conversation.ThreadTs, "is thinking...", cancellationToken);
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
        var conversation = SlackConversation.Parse(turn.Key);
        var state = StateOf(turn);
        state.Finished = true;
        try
        {
            if (turn.Placeholder is not { } placeholder)
                return;

            var note = EndNote(end);
            if (placeholder.StartsWith(StreamHandlePrefix, StringComparison.Ordinal))
            {
                if (state.StreamStopped)
                    return;
                var tail = turn.PlaceholderUsed
                    ? note is null ? null : $"\n\n{note}"
                    : note ?? NoReplyText;
                await _api.StopStreamAsync(
                    conversation.Channel, placeholder[StreamHandlePrefix.Length..], tail, null, cancellationToken);
                state.StreamStopped = true;
                return;
            }

            // Show the placeholder's final text without its Stop button.
            var message = turn.Messages.FirstOrDefault(message => message.Handle == placeholder);
            var body = message is null || string.IsNullOrWhiteSpace(message.Text)
                ? note ?? NoReplyText
                : note is null ? _formatter.ToMrkdwn(message.Text) : $"{_formatter.ToMrkdwn(message.Text)}\n\n{note}";
            await _api.UpdateMessageAsync(
                conversation.Channel,
                placeholder,
                Truncate(body, FallbackLimit),
                MessageBlocks(Chunk(body, SectionLimit).Take(MaxSectionsPerMessage).ToList(), null),
                cancellationToken);
        }
        finally
        {
            if (conversation.IsAssistantThread)
                await _api.TryClearAssistantStatusAsync(conversation.Channel, conversation.ThreadTs, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async ValueTask PostCardAsync(
        ChannelKey key, BotTurn? turn, CardElement card, CancellationToken cancellationToken)
    {
        var conversation = SlackConversation.Parse(key);
        await _api.PostMessageAsync(
            conversation.Channel,
            conversation.ThreadTs,
            Truncate(CardFallbackText.From(card), FallbackLimit),
            new SlackCardRenderer().RenderCard(card),
            cancellationToken);
    }

    /// <summary>
    /// Posts a request with its choices as buttons, and an Answer button that opens a form when it asks questions.
    /// </summary>
    [HpdPermissionHandler]
    private async ValueTask<string?> RenderRequestCoreAsync(BotRequest request, CancellationToken cancellationToken)
    {
        var conversation = SlackConversation.Parse(request.Key);
        var (text, blocks) = BuildRequestMessage(request);
        var ts = await _api.PostMessageAsync(
            conversation.Channel, conversation.ThreadTs, Truncate(text, FallbackLimit), blocks, cancellationToken);
        _requestTexts[ts] = text;
        return ts;
    }

    /// <inheritdoc />
    public async ValueTask CloseRequestAsync(BotRequestClosed closed, CancellationToken cancellationToken)
    {
        var conversation = SlackConversation.Parse(closed.Key);
        _requestTexts.TryRemove(closed.Handle, out var text);
        var status = ClosedText(closed);
        List<SlackBlock> blocks = text is null
            ? []
            : [.. Chunk(text, SectionLimit).Take(MaxSectionsPerMessage).Select(section => new SlackSectionBlock(new SlackMrkdwn(section)))];
        blocks.Add(new SlackContextBlock([new SlackMrkdwn(status)]));
        await _api.UpdateMessageAsync(
            conversation.Channel,
            closed.Handle,
            Truncate(text is null ? status : $"{text}\n{status}", FallbackLimit),
            blocks,
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask AcknowledgeAsync(
        BotInbound inbound, AgentAdmission admission, CancellationToken cancellationToken)
    {
        var queued = admission is AgentAdmission.Queued;
        if (SlackInputId.TryParseMessage(inbound.Input.ClientInputId, out var channel, out var ts))
        {
            if (queued)
                _queued[inbound.Input.ClientInputId!] = 0;
            await _api.AddReactionAsync(channel, ts, queued ? QueuedReaction : JoinedReaction, cancellationToken);
            return;
        }

        var conversation = SlackConversation.Parse(inbound.Key);
        await _api.PostEphemeralAsync(
            conversation.Channel,
            inbound.Input.Sender.Id,
            queued ? "Got it. I'll answer after the current reply." : "Got it. I'm adding it to the current reply.",
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask RenderRejectedAsync(
        BotInbound inbound, AgentAdmission.Rejected rejected, CancellationToken cancellationToken)
    {
        var conversation = SlackConversation.Parse(inbound.Key);
        await _api.PostEphemeralAsync(
            conversation.Channel,
            inbound.Input.Sender.Id,
            "I'm still answering the last message here. Send yours again when I'm done.",
            cancellationToken);
    }

    private async Task ShowTextAsync(BotTurn turn, BotText text, bool completed, CancellationToken ct)
    {
        var conversation = SlackConversation.Parse(turn.Key);
        text.Handle ??= turn.TakePlaceholder();
        if (text.Handle is { } handle && handle.StartsWith(StreamHandlePrefix, StringComparison.Ordinal))
        {
            await StreamTextAsync(conversation, turn, text, handle[StreamHandlePrefix.Length..], completed, ct);
            return;
        }

        var mrkdwn = _formatter.ToMrkdwn(text.Text);
        var sections = Chunk(mrkdwn, SectionLimit);
        var shown = sections.Take(MaxSectionsPerMessage).ToList();
        // The placeholder keeps its Stop button until the turn finishes.
        var stop = text.Handle is not null && text.Handle == turn.Placeholder && !StateOf(turn).Finished ? turn : null;
        var blocks = MessageBlocks(shown.Count > 0 ? shown : ["…"], stop);
        var fallback = Truncate(mrkdwn, FallbackLimit);

        if (text.Handle is null)
            text.Handle = await _api.PostMessageAsync(conversation.Channel, conversation.ThreadTs, fallback, blocks, ct);
        else
            await _api.UpdateMessageAsync(conversation.Channel, text.Handle, fallback, blocks, ct);

        if (!completed)
            return;
        // Text longer than one message continues in new messages.
        foreach (var rest in sections.Skip(MaxSectionsPerMessage).Chunk(MaxSectionsPerMessage))
        {
            await _api.PostMessageAsync(
                conversation.Channel,
                conversation.ThreadTs,
                Truncate(string.Join("\n", rest), FallbackLimit),
                MessageBlocks(rest, null),
                ct);
        }
    }

    // Native streaming appends only the text not yet sent, and ends the stream when the message completes.
    private async Task StreamTextAsync(
        SlackConversation conversation, BotTurn turn, BotText text, string ts, bool completed, CancellationToken ct)
    {
        var state = StateOf(turn);
        var full = text.Text;
        if (state.StreamStopped)
        {
            // Replaced after the stream ended, such as by a redaction: edit the message.
            await _api.UpdateMessageAsync(conversation.Channel, ts, _formatter.ToMrkdwn(full), ct);
            return;
        }

        var delta = state.Streamed <= full.Length ? full[state.Streamed..] : "";
        if (!completed)
        {
            if (delta.Length == 0)
                return;
            await _api.AppendStreamAsync(conversation.Channel, ts, delta, ct);
            state.Streamed = full.Length;
            return;
        }

        await _api.StopStreamAsync(conversation.Channel, ts, delta.Length > 0 ? delta : null, null, ct);
        state.Streamed = full.Length;
        state.StreamStopped = true;
    }

    private static SlackTurnState StateOf(BotTurn turn)
    {
        if (turn.State is not SlackTurnState state)
            turn.State = state = new SlackTurnState();
        return state;
    }

    private sealed class SlackTurnState
    {
        // Characters of the native stream's message already appended.
        public int Streamed { get; set; }

        public bool StreamStopped { get; set; }

        public bool Finished { get; set; }
    }

    // ── Message building ───────────────────────────────────────────────────────

    /// <summary>Sections of text, and the Stop button of <paramref name="stopTurn"/> when given.</summary>
    internal static IReadOnlyList<SlackBlock> MessageBlocks(IReadOnlyList<string> sections, BotTurn? stopTurn)
    {
        List<SlackBlock> blocks = [.. sections.Select(section => new SlackSectionBlock(new SlackMrkdwn(section)))];
        if (stopTurn is not null)
        {
            blocks.Add(new SlackActionsBlock(
                [new SlackButton(StopActionId, new SlackPlainText("Stop"), $"{stopTurn.Key.Value}|{stopTurn.ThreadExecutionId}", "danger")],
                BlockId: StopActionId));
        }
        return blocks;
    }

    /// <summary>The message that shows a request: its text, and its choices and Answer button when it can be answered here.</summary>
    internal static (string Text, IReadOnlyList<SlackBlock> Blocks) BuildRequestMessage(BotRequest request)
    {
        if (request.Prompt is not { } prompt)
        {
            const string unknown = "The agent is waiting for an answer this app cannot show.";
            return (unknown, [new SlackSectionBlock(new SlackMrkdwn(unknown))]);
        }

        var text = new StringBuilder($"*{Escape(prompt.Title)}*");
        if (!string.IsNullOrWhiteSpace(prompt.Text))
            text.Append('\n').Append(Escape(prompt.Text));
        foreach (var question in prompt.Questions)
            text.Append("\n• ").Append(Escape(question.Text));

        List<SlackBlock> blocks = [.. Chunk(text.ToString(), SectionLimit)
            .Take(MaxSectionsPerMessage)
            .Select(section => new SlackSectionBlock(new SlackMrkdwn(section)))];
        if (request.IsFromInnerThread)
            blocks.Add(new SlackContextBlock([new SlackMrkdwn("Asked by a subagent.")]));

        if (!prompt.Answerable)
        {
            blocks.Add(new SlackContextBlock([new SlackMrkdwn("This can't be answered from Slack.")]));
            return (text.ToString(), blocks);
        }

        var value = $"{request.Key.Value}|{request.RequestId}";
        List<SlackButton> buttons = [];
        if (prompt.Questions.Count > 0)
            buttons.Add(new SlackButton(AnswerActionId, new SlackPlainText("Answer…"), value, "primary"));
        foreach (var choice in prompt.Choices)
        {
            buttons.Add(new SlackButton(
                ChoiceActionPrefix + choice.Id,
                new SlackPlainText(Truncate(choice.Label, 75)),
                value,
                choice.Kind switch
                {
                    ChannelRequestChoiceKind.Approve => "primary",
                    ChannelRequestChoiceKind.Deny => "danger",
                    _ => null,
                }));
        }
        if (buttons.Count > 0)
            blocks.Add(new SlackActionsBlock([.. buttons.Take(25)], BlockId: "hpd:request"));
        return (text.ToString(), blocks);
    }

    /// <summary>The form that answers a request's questions: a select per question with options, a text box otherwise.</summary>
    internal static SlackModalView BuildAnswerForm(ChannelKey key, string requestId, ChannelRequestPrompt prompt)
    {
        List<SlackBlock> blocks = [];
        if (!string.IsNullOrWhiteSpace(prompt.Text))
            blocks.Add(new SlackSectionBlock(new SlackMrkdwn(Truncate(Escape(prompt.Text), SectionLimit))));

        for (var index = 0; index < prompt.Questions.Count; index++)
        {
            var question = prompt.Questions[index];
            SlackInputElement element;
            if (question.Options is { Length: > 0 } options)
            {
                var choices = options
                    .Take(100)
                    .Select(option => new SlackOption(
                        new SlackPlainText(Truncate(option.Label, 75)),
                        option.Id,
                        option.Description is null ? null : new SlackPlainText(Truncate(option.Description, 75))))
                    .ToArray();
                element = new SlackStaticSelect(
                    question.Id,
                    choices,
                    InitialOption: choices.FirstOrDefault(option => option.Value == question.RecommendedOptionId));
            }
            else
            {
                element = new SlackPlainTextInput(question.Id, Multiline: true);
            }

            blocks.Add(new SlackModalInputBlock(
                new SlackPlainText(Truncate(question.Text, 2000)),
                element,
                Hint: question.Header is null ? null : new SlackPlainText(Truncate(question.Header, 2000)),
                BlockId: $"q{index}"));
        }

        return new SlackModalView(
            "modal",
            new SlackPlainText(Truncate(prompt.Title, 24)),
            blocks,
            Submit: new SlackPlainText("Send"),
            Close: new SlackPlainText("Cancel"),
            CallbackId: AnswerCallbackId,
            PrivateMetadata: $"{key.Value}|{requestId}");
    }

    /// <summary>One answer per question from a submitted form's values, keyed by the question's ID.</summary>
    internal static IReadOnlyList<QuestionAnswer> ReadAnswers(
        ChannelRequestPrompt prompt, IReadOnlyDictionary<string, string> values) =>
        [.. prompt.Questions.Select(question =>
            !values.TryGetValue(question.Id, out var value) || value.Length == 0
                ? new QuestionAnswer(question.Id, [])
                : question.Options is { Length: > 0 }
                    ? new QuestionAnswer(question.Id, [value])
                    : new QuestionAnswer(question.Id, [], CustomText: value))];

    /// <summary>Splits text into pieces of at most <paramref name="limit"/> characters, at a line or word break when it can.</summary>
    internal static List<string> Chunk(string text, int limit)
    {
        List<string> chunks = [];
        var rest = text;
        while (rest.Length > limit)
        {
            var cut = rest.LastIndexOf('\n', limit - 1);
            if (cut < limit / 2)
                cut = rest.LastIndexOf(' ', limit - 1);
            var separator = cut >= limit / 2;
            if (!separator)
                cut = char.IsHighSurrogate(rest[limit - 1]) ? limit - 1 : limit;
            chunks.Add(rest[..cut]);
            rest = separator ? rest[(cut + 1)..] : rest[cut..];
        }
        if (rest.Length > 0)
            chunks.Add(rest);
        return chunks;
    }

    private static string? EndNote(BotTurnEnd end) => end.Outcome switch
    {
        ThreadExecutionOutcome.Cancelled => "_(stopped)_",
        ThreadExecutionOutcome.Failed => end.SafeCode is { } code
            ? $"Sorry, something went wrong ({code})."
            : "Sorry, something went wrong.",
        _ => null,
    };

    private static string ClosedText(BotRequestClosed closed) => closed.Reason switch
    {
        RequestClosedReason.Answered when closed.ResponderId is { } responder =>
            SlackUserId.IsMatch(responder) ? $"Answered by <@{responder}>." : $"Answered by {Escape(responder)}.",
        RequestClosedReason.Answered => "Answered.",
        RequestClosedReason.Expired => "Expired without an answer.",
        RequestClosedReason.Cancelled => "Cancelled.",
        _ => "No longer needed.",
    };

    private static string NotAnsweredText(AgentRespondStatus status) => status switch
    {
        AgentRespondStatus.AlreadyResolved => "That was already answered.",
        AgentRespondStatus.InvalidResponse or AgentRespondStatus.ResponseTypeMismatch => "That answer can't be used here.",
        _ => "That is no longer waiting for an answer.",
    };

    // ── Private helpers ────────────────────────────────────────────────────────

    private bool ShouldSkip(SlackMessageEvent? ev)
    {
        if (ev?.Channel is null || ev.Ts is null) return true;
        if (ev.BotId is not null && ev.Type != "app_mention") return true; // suppress echo loops
        if (_config.BotUserId is { Length: > 0 } self && ev.User == self) return true;
        // Skip edits, deletes, joins and the like; keep plain messages, file shares and thread broadcasts.
        return ev.Subtype is not (null or "bot_message" or "file_share" or "thread_broadcast");
    }

    private static string GetThreadTs(SlackMessageEvent ev)
        // DM top-level → empty (single conversation per DM).
        // DM thread reply / channel message → thread_ts ?? ts.
        => ev.ChannelType == "im" && ev.ThreadTs is null
            ? ""
            : ev.ThreadTs ?? ev.Ts ?? "";

    // A control of the bot's own: its action ID, and a value of "{conversation key}|{id}".
    private static bool TryReadControl(
        string actionId, string? value, out SlackConversation conversation, out string id)
    {
        conversation = null!;
        id = "";
        return (actionId == StopActionId ||
                actionId == AnswerActionId ||
                (actionId.StartsWith(ChoiceActionPrefix, StringComparison.Ordinal) && actionId.Length > ChoiceActionPrefix.Length)) &&
               TryReadTarget(value, out conversation, out id);
    }

    private static bool TryReadTarget(string? value, out SlackConversation conversation, out string id)
    {
        conversation = null!;
        id = "";
        var bar = value?.IndexOf('|') ?? -1;
        if (bar <= 0 || bar == value!.Length - 1 || SlackConversation.TryParse(value[..bar]) is not { } parsed)
            return false;
        conversation = parsed;
        id = value[(bar + 1)..];
        return true;
    }

    private static ChannelParticipant Participant(SlackUser user) =>
        new(user.Id, user.Name ?? user.Username);

    private static string Escape(string text) =>
        text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string Truncate(string value, int maximumLength) =>
        value.Length <= maximumLength ? value : value[..Math.Max(0, maximumLength - 1)] + "…";

    private static TEvent? DeserializeEvent<TEvent>(JsonElement? element) where TEvent : class
    {
        if (element is null)
            return null;

        if (typeof(TEvent) == typeof(SlackMessageEvent))
            return (TEvent?)(object?)element.Value.Deserialize(SlackBotJsonContext.Default.SlackMessageEvent);
        if (typeof(TEvent) == typeof(SlackReactionEvent))
            return (TEvent?)(object?)element.Value.Deserialize(SlackBotJsonContext.Default.SlackReactionEvent);
        if (typeof(TEvent) == typeof(SlackAssistantThreadStartedEvent))
            return (TEvent?)(object?)element.Value.Deserialize(SlackBotJsonContext.Default.SlackAssistantThreadStartedEvent);
        if (typeof(TEvent) == typeof(SlackAssistantContextChangedEvent))
            return (TEvent?)(object?)element.Value.Deserialize(SlackBotJsonContext.Default.SlackAssistantContextChangedEvent);
        if (typeof(TEvent) == typeof(SlackAppHomeOpenedPayload))
            return (TEvent?)(object?)element.Value.Deserialize(SlackBotJsonContext.Default.SlackAppHomeOpenedPayload);

        throw new NotSupportedException($"Slack event type '{typeof(TEvent).Name}' is not registered.");
    }

    private static Dictionary<string, string> FlattenViewState(
        Dictionary<string, Dictionary<string, SlackViewStateValue>> values)
    {
        var flat = new Dictionary<string, string>();
        foreach (var block in values.Values)
            foreach (var (actionId, input) in block)
                flat[actionId] = input.Value ?? input.SelectedOption?.Value ?? "";
        return flat;
    }

    // ── Socket Mode dispatch ───────────────────────────────────────────────────

    /// <summary>
    /// Called by <see cref="SlackSocketModeService"/> for each envelope received over the Socket Mode WebSocket, after
    /// it was acknowledged. Dispatches to the same code as the HTTP path.
    /// </summary>
    /// <returns>Always true: unknown and <c>disconnect</c> envelopes are ignored.</returns>
    internal async Task<bool> HandleSocketEnvelopeAsync(
        SlackSocketEnvelope envelope, CancellationToken ct)
    {
        // Deserialize with the hand-written JsonSerializerContext, as the HTTP path does (NativeAOT).
        switch (envelope.Type)
        {
            case "events_api":
            {
                var inner = envelope.Payload?.Deserialize(SlackBotJsonContext.Default.SlackEventEnvelope);
                if (inner?.Event is not { ValueKind: JsonValueKind.Object } evt ||
                    !evt.TryGetProperty("type", out var type))
                    break;
                switch (type.GetString())
                {
                    case "message":
                    case "app_mention":
                        AcceptMessage(inner);
                        break;
                    case "reaction_added":
                    case "reaction_removed":
                        AcceptReaction(inner);
                        break;
                    case "assistant_thread_started":
                        await AcceptAssistantThreadStartedAsync(inner, ct);
                        break;
                    case "assistant_thread_context_changed":
                        AcceptAssistantContextChanged(inner);
                        break;
                    case "app_home_opened":
                        AcceptAppHomeOpened(inner);
                        break;
                }
                break;
            }
            case "slash_commands":
            {
                var command = envelope.Payload?.Deserialize(SlackBotJsonContext.Default.SlackSlashCommandPayload);
                if (command is not null)
                    AcceptSlashCommand(command);
                break;
            }
            case "interactive":
            {
                if (envelope.Payload is not { ValueKind: JsonValueKind.Object } payload ||
                    !payload.TryGetProperty("type", out var type))
                    break;
                switch (type.GetString())
                {
                    case "block_actions":
                        if (payload.Deserialize(SlackBotJsonContext.Default.SlackBlockActionsPayload) is { } actions)
                            AcceptBlockActions(actions);
                        break;
                    case "view_submission":
                        if (payload.Deserialize(SlackBotJsonContext.Default.SlackViewSubmissionPayload) is { } submission)
                            AcceptViewSubmission(submission);
                        break;
                    case "view_closed":
                        if (payload.Deserialize(SlackBotJsonContext.Default.SlackViewClosedPayload) is { } closed)
                            AcceptViewClosed(closed);
                        break;
                }
                break;
            }
            // disconnect and unknown types: ACK and ignore — safe by design.
            // The forced close arrives 10s later and the normal reconnect path handles it.
        }
        return true;
    }
}

// ── JSON serializer context ────────────────────────────────────────────────────

/// <summary>
/// AOT-safe source-generated JSON context for all Slack payload types.
/// Keep this list explicit because the bot source generator intentionally does
/// not emit <c>JsonSerializerContext</c> subclasses.
/// </summary>
// Socket Mode envelope
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackSocketEnvelope))]
// Inbound bot payloads
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackEventEnvelope))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackMessageEvent))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackReactionEvent))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackBlockActionsPayload))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackViewSubmissionPayload))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackViewClosedPayload))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackAssistantThreadStartedEvent))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackAssistantContextChangedEvent))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackAppHomeOpenedPayload))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackSlashCommandPayload))]
// Web API helper types
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackEphemeralMessageEnvelope))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackChannelInfo))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackUserInfo))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackUserProfile))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackMessage))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackSuggestedPrompt[]))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackFileCompletion[]))]
// Block Kit outbound types
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackBlock[]))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackSectionBlock))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackActionsBlock))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackHeaderBlock))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackContextBlock))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackImageBlock))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackDividerBlock))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackButton))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackPlainText))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackMrkdwn))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackConfirmationDialog))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackOption))]
// Modal view types
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackModalView))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackModalInputBlock))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackPlainTextInput))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackStaticSelect))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SlackRadioButtons))]
[System.Text.Json.Serialization.JsonSourceGenerationOptions(
    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
internal partial class SlackBotJsonContext : System.Text.Json.Serialization.JsonSerializerContext { }
