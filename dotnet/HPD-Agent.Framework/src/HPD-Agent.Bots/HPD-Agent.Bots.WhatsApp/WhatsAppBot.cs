using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Bots.Cards;
using HPD.Agent.Bots.Contracts;
using HPD.Agent.Bots.Streaming;
using HPD.Agent.Channels;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

[assembly: InternalsVisibleTo("HPD-Agent.Bots.Tests")]

namespace HPD.Agent.Bots.WhatsApp;

/// <summary>
/// Connects HPD agents to WhatsApp through runtime channels: each chat with a WhatsApp user is one conversation, keyed
/// <c>whatsapp</c> / <c>{phone_number_id}:{wa_id}</c>.
/// </summary>
/// <remarks>
/// <para>Webhooks are acknowledged at once; each message is then marked read with a typing indicator, its media is
/// downloaded into the input's contents, and it is sent with <c>ClientInputId</c> <c>whatsapp:{wamid}</c>, so a
/// message Meta delivers again is answered once.</para>
/// <para>WhatsApp cannot edit messages, so streamed text is buffered and each assistant message is sent whole when it
/// completes. The message "stop" stops the running turn. A message that joins or queues behind the running turn gets a
/// reaction. A request is sent with a reply button per choice (three at most; more become a list message of up to ten
/// rows), and likewise per option of its only question; its questions are otherwise answered by the conversation's
/// next message (one line per question). Cards are sent as interactive messages or text.</para>
/// </remarks>
[HpdBot("whatsapp")]
[HpdHttpMethods("GET", "POST")]
[HpdStreaming(StreamingStrategy.BufferAndPost)]
public partial class WhatsAppBot : IBotChannelRenderer, IAsyncDisposable
{
    private const string Platform = "WhatsApp";
    private const int MessageLimit = 4096;
    private readonly WhatsAppBotConfig _config;
    private readonly WhatsAppApiClient? _api;
    private readonly WhatsAppFormatConverter _formatter;
    private readonly string _appSecret;
    private readonly string _verifyToken;
    private readonly string _phoneNumberId;
    private readonly ILogger _logger;
    private readonly BotChannels _channels;

    /// <summary>Creates the WhatsApp bot.</summary>
    /// <param name="options">The bot's configuration.</param>
    /// <param name="host">The hosted runtime whose channels the bot uses.</param>
    /// <param name="api">The Cloud API client; required to answer, and registered by <c>AddWhatsappBot(..., registerInfrastructure: true)</c>.</param>
    /// <param name="streamingOptions">The <c>whatsapp</c> streaming options; the generated registration sets them from <see cref="HpdStreamingAttribute"/>.</param>
    /// <param name="logger">Logs WhatsApp and channel failures.</param>
    public WhatsAppBot(
        IOptions<WhatsAppBotConfig> options,
        HPDAgentHost host,
        WhatsAppApiClient? api = null,
        IOptionsMonitor<BotStreamingOptions>? streamingOptions = null,
        ILogger<WhatsAppBot>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _config = options.Value;
        _api = api;
        _formatter = new WhatsAppFormatConverter();
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _appSecret = _config.ResolveAppSecret();
        _verifyToken = _config.ResolveVerifyToken();
        _phoneNumberId = _config.ResolvePhoneNumberId();
        _channels = new BotChannels(
            host,
            WhatsAppConversation.Kind,
            this,
            _config,
            streamingOptions?.Get(WhatsAppConversation.Kind) ?? new BotStreamingOptions { EditInterval = null },
            _logger);
    }

    /// <summary>
    /// The bot's conversations, for your own code: open one, send to it, or stop its turn. Keys are
    /// <c>whatsapp</c> / <c>{phone_number_id}:{wa_id}</c>.
    /// </summary>
    public BotChannels Channels => _channels;

    /// <summary>Stops reading the bot's conversations. Running turns go on and are shown when they are read again.</summary>
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return _channels.DisposeAsync();
    }

    public event Action<WhatsAppButtonClickEvent>? OnButtonClick;
    public event Action<WhatsAppReactionEvent>? OnReaction;

    [HpdBotPreDispatch]
    private async Task<BotAdapterResponse?> VerifyWhatsAppRequestAsync(BotRequestContext ctx, byte[] bodyBytes)
    {
        await Task.CompletedTask;

        if (string.Equals(ctx.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            var mode = ctx.QueryValue("hub.mode") ?? "";
            var token = ctx.QueryValue("hub.verify_token") ?? "";
            var challenge = ctx.QueryValue("hub.challenge") ?? "";
            return string.Equals(mode, "subscribe", StringComparison.Ordinal) &&
                string.Equals(token, _verifyToken, StringComparison.Ordinal)
                    ? BotAdapterResponse.Text(challenge)
                    : BotAdapterResponse.Status(403);
        }

        if (!string.Equals(ctx.Method, "POST", StringComparison.OrdinalIgnoreCase))
            return BotAdapterResponse.Status(405);

        return VerifySignature(bodyBytes, ctx.Header("x-hub-signature-256") ?? "")
            ? null
            : BotAdapterResponse.Status(401);
    }

    [HpdBotEnvelopeExtractor]
    private (string? eventType, byte[] dispatchBytes) ExtractWhatsAppEnvelope(BotRequestContext ctx, byte[] bodyBytes)
    {
        _ = ctx;
        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            var value = doc.RootElement
                .GetProperty("entry")[0]
                .GetProperty("changes")[0]
                .GetProperty("value");

            if (value.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0)
                return (messages[0].GetProperty("type").GetString(), bodyBytes);

            return (null, bodyBytes);
        }
        catch (JsonException)
        {
            return (null, bodyBytes);
        }
        catch (InvalidOperationException)
        {
            return (null, bodyBytes);
        }
        catch (KeyNotFoundException)
        {
            return (null, bodyBytes);
        }
    }

    [HpdBotEventHandler("text")]
    [HpdBotEventHandler("image")]
    [HpdBotEventHandler("document")]
    [HpdBotEventHandler("audio")]
    [HpdBotEventHandler("voice")]
    [HpdBotEventHandler("video")]
    [HpdBotEventHandler("sticker")]
    [HpdBotEventHandler("location")]
    private Task<BotAdapterResponse> HandleMessageAsync(BotRequestContext ctx, WhatsAppWebhookPayload payload)
        => ProcessWebhookMessages(payload);

    [HpdBotEventHandler("interactive")]
    private Task<BotAdapterResponse> HandleInteractiveAsync(BotRequestContext ctx, WhatsAppWebhookPayload payload)
        => ProcessWebhookMessages(payload);

    [HpdBotEventHandler("button")]
    private Task<BotAdapterResponse> HandleButtonAsync(BotRequestContext ctx, WhatsAppWebhookPayload payload)
        => ProcessWebhookMessages(payload);

    [HpdBotEventHandler("reaction")]
    private Task<BotAdapterResponse> HandleReactionAsync(BotRequestContext ctx, WhatsAppWebhookPayload payload)
        => ProcessWebhookMessages(payload);

    private Task<BotAdapterResponse> ProcessWebhookMessages(WhatsAppWebhookPayload payload)
    {
        foreach (var (value, inbound) in EnumerateMessages(payload))
        {
            switch (inbound.Type)
            {
                case "text":
                case "image":
                case "document":
                case "audio":
                case "voice":
                case "video":
                case "sticker":
                case "location":
                    AcceptMessage(value, inbound);
                    break;
                case "interactive":
                    ProcessInteractiveMessage(value, inbound);
                    break;
                case "button":
                    ProcessButtonMessage(value, inbound);
                    break;
                case "reaction":
                    ProcessReactionMessage(value, inbound);
                    break;
            }
        }

        return Task.FromResult(BotAdapterResponse.Ok());
    }

    // The webhook is answered at once; marking the message read, downloading its media and sending it to its
    // conversation run after, in order with the conversation's other messages.
    private void AcceptMessage(WhatsAppWebhookValue value, WhatsAppInboundMessage inbound)
    {
        var contact = value.Contacts?.FirstOrDefault(contact => contact.WaId == inbound.From)
            ?? value.Contacts?.FirstOrDefault();
        var conversation = new WhatsAppConversation(value.Metadata.PhoneNumberId, inbound.From);
        var parsed = ParseWhatsAppMessage(value.Metadata.PhoneNumberId, inbound, contact);

        var by = new ChannelParticipant(parsed.Author.UserId, parsed.Author.FullName);
        _channels.Enqueue(conversation.Key, async ct =>
        {
            if (_api is not null)
            {
                try { await _api.MarkReadAsync(inbound.Id, showTypingIndicator: true, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Marking a WhatsApp message read failed."); }
            }

            // "stop" stops the running turn; it is not sent to the agent.
            if (inbound.Type == "text" && string.Equals(parsed.Text.Trim(), StopKeyword, StringComparison.OrdinalIgnoreCase))
            {
                var note = await _channels.ClickAsync(conversation.Key, new BotControl(BotControlKind.Stop, "", 0, null), by, inbound.Id, ct);
                if (note is not null)
                    await PostMessageAsync(conversation.ThreadId, note, ct: ct);
                return;
            }

            // While a request's questions wait, the conversation's next text message answers them.
            if (inbound.Type == "text" &&
                await _channels.TryAnswerByTextAsync(conversation.Key, parsed.Text, by, ct) is { } answered)
            {
                if (!answered.Accepted)
                    await PostMessageAsync(conversation.ThreadId, BotChannelText.NotAnswered(answered.Status), ct: ct);
                return;
            }

            await _channels.SendAsync(conversation.Key, await BuildInputAsync(parsed, ct), cancellationToken: ct);
        });
    }

    private const string StopKeyword = "stop";

    private async Task<ChannelInput> BuildInputAsync(WhatsAppParsedMessage message, CancellationToken ct)
    {
        var text = message.Text;
        IReadOnlyList<AIContent> contents = [];
        try
        {
            contents = await DownloadAttachmentsAsync(message.Attachments, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Downloading the media of WhatsApp message {MessageId} failed.", message.Id);
            var note = $"[Attached but not read: {string.Join(", ", message.Attachments.Select(attachment => attachment.FileName ?? attachment.Kind))}]";
            text = text.Length == 0 ? note : $"{text}\n{note}";
        }

        return new ChannelInput
        {
            Sender = new ChannelParticipant(message.Author.UserId, message.Author.FullName),
            Text = text.Length == 0 ? null : text,
            Contents = contents,
            ClientInputId = WhatsAppInputId.ForMessage(message.Id),
        };
    }

    private void ProcessInteractiveMessage(WhatsAppWebhookValue value, WhatsAppInboundMessage inbound)
    {
        var reply = inbound.Interactive?.ButtonReply ?? inbound.Interactive?.ListReply;
        if (reply is null)
            return;

        // The bot's own buttons and list rows: a request's choices and options.
        if (BotControls.TryParse(reply.Id, out var control))
        {
            var conversation = new WhatsAppConversation(value.Metadata.PhoneNumberId, inbound.From);
            var clicker = value.Contacts?.FirstOrDefault(contact => contact.WaId == inbound.From);
            var by = new ChannelParticipant(inbound.From, clicker?.Profile?.Name ?? inbound.From);
            _channels.Enqueue(conversation.Key, async ct =>
            {
                var note = await _channels.ClickAsync(conversation.Key, control, by, inbound.Id, ct);
                if (note is not null)
                    await PostMessageAsync(conversation.ThreadId, note, ct: ct);
            });
            return;
        }

        var contact = value.Contacts?.FirstOrDefault(contact => contact.WaId == inbound.From)
            ?? value.Contacts?.FirstOrDefault();
        var threadId = WhatsAppThreadId.Format(value.Metadata.PhoneNumberId, inbound.From);
        var (actionId, callbackValue) = WhatsAppCardConverter.DecodeCallbackData(reply.Id);

        OnButtonClick?.Invoke(new WhatsAppButtonClickEvent(
            actionId,
            callbackValue ?? reply.Title,
            threadId,
            inbound.Context?.Id,
            BuildUser(inbound.From, contact),
            inbound));
    }

    private void ProcessButtonMessage(WhatsAppWebhookValue value, WhatsAppInboundMessage inbound)
    {
        if (inbound.Button is null)
            return;

        var contact = value.Contacts?.FirstOrDefault(contact => contact.WaId == inbound.From)
            ?? value.Contacts?.FirstOrDefault();
        var threadId = WhatsAppThreadId.Format(value.Metadata.PhoneNumberId, inbound.From);

        OnButtonClick?.Invoke(new WhatsAppButtonClickEvent(
            inbound.Button.Payload,
            inbound.Button.Text,
            threadId,
            inbound.Context?.Id,
            BuildUser(inbound.From, contact),
            inbound));
    }

    private void ProcessReactionMessage(WhatsAppWebhookValue value, WhatsAppInboundMessage inbound)
    {
        if (inbound.Reaction is null)
            return;

        var contact = value.Contacts?.FirstOrDefault(contact => contact.WaId == inbound.From)
            ?? value.Contacts?.FirstOrDefault();
        var threadId = WhatsAppThreadId.Format(value.Metadata.PhoneNumberId, inbound.From);
        var emoji = inbound.Reaction.Emoji ?? string.Empty;

        OnReaction?.Invoke(new WhatsAppReactionEvent(
            threadId,
            inbound.Reaction.MessageId,
            emoji,
            !string.IsNullOrEmpty(emoji),
            BuildUser(inbound.From, contact),
            inbound));
    }

    public async Task<string> PostMessageAsync(
        string threadId,
        string text,
        CardElement? card = null,
        CancellationToken ct = default)
    {
        if (_api is null)
            throw new InvalidOperationException("WhatsAppApiClient is required for outbound messages.");

        var thread = WhatsAppThreadId.Parse(threadId);
        var chunks = SplitMessage(card is null ? _formatter.RenderPlain(text) : _formatter.RenderCardFallback(card));
        if (chunks.Count == 0)
            throw new BotValidationException("WhatsApp message text cannot be empty.");

        string? lastMessageId = null;
        if (card is not null && chunks.Count == 1 && WhatsAppCardConverter.ToWhatsApp(card) is WhatsAppCardResult.Interactive interactive)
        {
            var sent = await _api.SendInteractiveAsync(thread.UserWaId, interactive.Message, ct);
            return sent.Messages?.FirstOrDefault()?.Id ?? string.Empty;
        }

        foreach (var chunk in chunks)
        {
            var sent = await _api.SendTextAsync(thread.UserWaId, chunk, ct);
            lastMessageId = sent.Messages?.FirstOrDefault()?.Id;
        }

        return lastMessageId ?? string.Empty;
    }

    public Task EditMessageAsync(string threadId, string messageId, string text, CancellationToken ct = default)
    {
        _ = threadId;
        _ = messageId;
        _ = text;
        _ = ct;
        throw new NotSupportedException("WhatsApp does not support editing messages.");
    }

    public Task DeleteMessageAsync(string threadId, string messageId, CancellationToken ct = default)
    {
        _ = threadId;
        _ = messageId;
        _ = ct;
        throw new NotSupportedException("WhatsApp does not support deleting messages.");
    }

    public async Task AddReactionAsync(string threadId, string messageId, string emoji, CancellationToken ct = default)
    {
        if (_api is null)
            throw new InvalidOperationException("WhatsAppApiClient is required for outbound reactions.");

        var thread = WhatsAppThreadId.Parse(threadId);
        await _api.SendReactionAsync(
            thread.UserWaId,
            messageId,
            BotEmojiResolver.ConvertPlaceholders(emoji, BotEmojiFormat.Unicode),
            ct);
    }

    public async Task RemoveReactionAsync(string threadId, string messageId, string emoji, CancellationToken ct = default)
    {
        _ = emoji;
        if (_api is null)
            throw new InvalidOperationException("WhatsAppApiClient is required for outbound reactions.");

        var thread = WhatsAppThreadId.Parse(threadId);
        await _api.SendReactionAsync(thread.UserWaId, messageId, string.Empty, ct);
    }

    public Task StartTypingAsync(string threadId, string? sourceMessageId = null, CancellationToken ct = default)
    {
        _ = threadId;
        return _api is not null && !string.IsNullOrWhiteSpace(sourceMessageId)
            ? _api.MarkReadAsync(sourceMessageId, showTypingIndicator: true, ct)
            : Task.CompletedTask;
    }

    public Task<WhatsAppFetchResult> FetchMessagesAsync(string threadId, CancellationToken ct = default)
    {
        _ = threadId;
        _ = ct;
        return Task.FromResult(new WhatsAppFetchResult([]));
    }

    public Task<string> OpenDmAsync(string userWaId, CancellationToken ct = default)
    {
        _ = ct;
        return Task.FromResult(WhatsAppThreadId.Format(_phoneNumberId, userWaId));
    }

    public Task<WhatsAppThreadInfo> FetchThreadAsync(string threadId, CancellationToken ct = default)
    {
        _ = ct;
        var parsed = WhatsAppThreadId.Parse(threadId);
        return Task.FromResult(new WhatsAppThreadInfo(
            threadId,
            parsed.ChannelId,
            $"WhatsApp: {parsed.UserWaId}",
            IsDM: true,
            Metadata: new { parsed.PhoneNumberId, parsed.UserWaId }));
    }

    public Task<WhatsAppChannelInfo> FetchChannelInfoAsync(string channelId, CancellationToken ct = default)
    {
        _ = ct;
        return Task.FromResult(new WhatsAppChannelInfo(
            channelId,
            $"WhatsApp: {channelId["whatsapp:".Length..]}",
            IsDM: false,
            MemberCount: null,
            Metadata: new { ChannelId = channelId }));
    }

    public static string ChannelIdFromThreadId(string threadId)
        => WhatsAppThreadId.ChannelIdFromThreadId(threadId);

    public static bool IsDm(string threadId)
    {
        _ = WhatsAppThreadId.Parse(threadId);
        return true;
    }

    public WhatsAppParsedMessage ParseMessage(WhatsAppRawMessage raw)
        => ParseWhatsAppMessage(raw.PhoneNumberId, raw.Message, raw.Contact);

    public string RenderFormatted(string text)
        => _formatter.RenderFormatted(text);

    internal WhatsAppParsedMessage ParseWhatsAppMessage(
        string phoneNumberId,
        WhatsAppInboundMessage inbound,
        WhatsAppContact? contact)
    {
        var threadId = WhatsAppThreadId.Format(phoneNumberId, inbound.From);
        return new WhatsAppParsedMessage(
            inbound.Id,
            threadId,
            ExtractTextContent(inbound),
            BuildUser(inbound.From, contact),
            ParseTimestamp(inbound.Timestamp),
            IsMention: false,
            BuildAttachments(inbound),
            inbound);
    }

    internal bool VerifySignature(byte[] body, string signature)
    {
        if (string.IsNullOrWhiteSpace(signature) ||
            !signature.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
            return false;

        var expected = "sha256=" + Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(_appSecret), body)).ToLowerInvariant();
        var actualBytes = Encoding.UTF8.GetBytes(signature);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return actualBytes.Length == expectedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    internal static string ExtractTextContent(WhatsAppInboundMessage message)
        => message.Type switch
        {
            "text" => message.Text?.Body ?? string.Empty,
            "image" => message.Image?.Caption ?? "[Image]",
            "document" => message.Document?.Caption ?? $"[Document: {message.Document?.FileName ?? "file"}]",
            "audio" => "[Audio message]",
            "voice" => "[Voice message]",
            "video" => message.Video?.Caption ?? "[Video]",
            "sticker" => "[Sticker]",
            "location" when message.Location is { } location => FormatLocation(location),
            _ => string.Empty,
        };

    internal static IReadOnlyList<WhatsAppAttachment> BuildAttachments(WhatsAppInboundMessage message)
    {
        var result = new List<WhatsAppAttachment>();
        AddMedia(result, "image", message.Image);
        AddMedia(result, "document", message.Document, message.Document?.FileName);
        AddMedia(result, "audio", message.Audio);
        AddMedia(result, "voice", message.Voice);
        AddMedia(result, "video", message.Video);
        AddMedia(result, "sticker", message.Sticker);
        if (message.Location is { } location)
        {
            result.Add(new WhatsAppAttachment(
                "location",
                $"{location.Latitude},{location.Longitude}",
                "application/geo+json",
                Caption: FormatLocation(location),
                Raw: new WhatsAppLocationAttachment(location.Latitude, location.Longitude, location.Name, location.Address)));
        }

        return result;
    }

    public async Task<IReadOnlyList<DataContent>> DownloadAttachmentsAsync(
        IReadOnlyList<WhatsAppAttachment> attachments,
        CancellationToken ct = default)
    {
        if (_api is null || attachments.Count == 0)
            return [];

        var result = new List<DataContent>(attachments.Count);
        foreach (var attachment in attachments)
        {
            if (attachment.Kind == "location")
            {
                var location = attachment.Raw as WhatsAppLocationAttachment;
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                    location,
                    WhatsAppBotJsonContext.Default.WhatsAppLocationAttachment));
                result.Add(new DataContent(bytes, "application/geo+json") { Name = "location.geojson" });
                continue;
            }

            var data = await _api.DownloadMediaAsync(attachment.MediaId, ct);
            DataContent content = attachment.Kind switch
            {
                "image" or "sticker" => new ImageContent(data, attachment.MimeType ?? "application/octet-stream"),
                "audio" or "voice" => new AudioContent(data, attachment.MimeType ?? "audio/ogg"),
                "video" => new VideoContent(data, attachment.MimeType ?? "video/mp4"),
                "document" => new DocumentContent(data, attachment.MimeType ?? "application/octet-stream"),
                _ => new DataContent(data, attachment.MimeType ?? "application/octet-stream"),
            };
            content.Name = attachment.FileName;
            result.Add(content);
        }

        return result;
    }

    internal static IReadOnlyList<string> SplitMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        if (text.Length <= MessageLimit)
            return [text];

        var chunks = new List<string>();
        var remaining = text;
        while (remaining.Length > MessageLimit)
        {
            var splitAt = LastIndexBefore(remaining, "\n\n", MessageLimit);
            if (splitAt <= 0)
                splitAt = LastIndexBefore(remaining, "\n", MessageLimit);
            if (splitAt <= 0)
                splitAt = MessageLimit;

            chunks.Add(remaining[..splitAt].Trim());
            remaining = remaining[splitAt..].TrimStart();
        }

        if (!string.IsNullOrWhiteSpace(remaining))
            chunks.Add(remaining);
        return chunks;
    }

    private static int LastIndexBefore(string value, string needle, int before)
        => value[..Math.Min(value.Length, before)].LastIndexOf(needle, StringComparison.Ordinal);

    // ── IBotChannelRenderer: how a conversation's output looks in WhatsApp ─────

    /// <inheritdoc />
    /// <remarks>WhatsApp has no placeholder: the typing indicator shown when the message was marked read stands for it.</remarks>
    public ValueTask StartTurnAsync(BotTurn turn, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    /// <remarks>WhatsApp cannot edit a message, so streamed text is not shown until the message completes.</remarks>
    public ValueTask UpdateTextAsync(BotTurn turn, BotText text, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public async ValueTask CompleteTextAsync(BotTurn turn, BotText text, CancellationToken cancellationToken)
    {
        // A message already sent cannot be changed, such as by a later redaction.
        if (text.Handle is not null)
            return;
        var conversation = WhatsAppConversation.Parse(turn.Key);
        text.Handle = await PostMessageAsync(conversation.ThreadId, text.Text, ct: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask FinishTurnAsync(BotTurn turn, BotTurnEnd end, CancellationToken cancellationToken)
    {
        if (BotChannelText.EndNote(end) is not { } note)
            return;
        var conversation = WhatsAppConversation.Parse(turn.Key);
        await PostMessageAsync(conversation.ThreadId, note, ct: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask PostCardAsync(
        ChannelKey key, BotTurn? turn, CardElement card, CancellationToken cancellationToken)
    {
        var conversation = WhatsAppConversation.Parse(key);
        await PostMessageAsync(conversation.ThreadId, CardFallbackText.From(card), card, cancellationToken);
    }

    /// <summary>
    /// Sends a request with a reply button per choice, or per option of its only question: three at most, and a list
    /// message beyond that. Other questions are answered by the next message.
    /// </summary>
    [HpdPermissionHandler]
    private async ValueTask<string?> RenderRequestCoreAsync(BotRequest request, CancellationToken cancellationToken)
    {
        var conversation = WhatsAppConversation.Parse(request.Key);
        var text = BotChannelText.Request(request, Platform, answerByText: true);
        if (_api is not null && RequestMessage(request, text) is { } interactive)
        {
            var sent = await _api.SendInteractiveAsync(conversation.WaId, interactive, cancellationToken);
            return sent.Messages?.FirstOrDefault()?.Id ?? string.Empty;
        }
        return await PostMessageAsync(conversation.ThreadId, text, ct: cancellationToken);
    }

    private const int MaxReplyButtons = 3;
    private const int MaxListRows = 10;

    /// <summary>
    /// The request as an interactive message: its only question's options, then its choices, as reply buttons or list rows;
    /// null when it has neither, or more than a list holds.
    /// </summary>
    internal static WhatsAppInteractiveMessage? RequestMessage(BotRequest request, string text)
    {
        if (request.Prompt is not { Answerable: true } prompt)
            return null;
        List<WhatsAppInteractiveButton> buttons = [];
        if (prompt.Questions is [{ Options: { Length: > 0 } options }] && prompt.CreateAnswersResponse is not null)
            buttons.AddRange(options.Select((option, index) => new WhatsAppInteractiveButton(BotControls.Option(request.RequestId, index), option.Label)));
        buttons.AddRange(prompt.Choices.Select((choice, index) => new WhatsAppInteractiveButton(BotControls.Choice(request.RequestId, index), choice.Label)));
        if (buttons.Count is 0 or > MaxListRows)
            return null;

        var body = text.Length <= 1024 ? text : text[..1023] + "…";
        return buttons.Count <= MaxReplyButtons
            ? new WhatsAppInteractiveMessage(body, [.. buttons.Select(button => button with { Title = Clip(button.Title, 20) })])
            : new WhatsAppInteractiveMessage(body, [.. buttons.Select(button => button with { Title = Clip(button.Title, 24) })], ListButton: "Choose");
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";

    /// <inheritdoc />
    /// <remarks>A sent WhatsApp message cannot be edited, so a closed request is left as it is.</remarks>
    public ValueTask CloseRequestAsync(BotRequestClosed closed, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public async ValueTask AcknowledgeAsync(
        BotInbound inbound, AgentAdmission admission, CancellationToken cancellationToken)
    {
        if (_api is null || !WhatsAppInputId.TryParse(inbound.Input.ClientInputId, out var wamid))
            return;
        var conversation = WhatsAppConversation.Parse(inbound.Key);
        await _api.SendReactionAsync(conversation.WaId, wamid, BotChannelText.AcknowledgeReaction, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask RenderRejectedAsync(
        BotInbound inbound, AgentAdmission.Rejected rejected, CancellationToken cancellationToken)
    {
        var conversation = WhatsAppConversation.Parse(inbound.Key);
        await PostMessageAsync(conversation.ThreadId, BotChannelText.Rejected, ct: cancellationToken);
    }

    private static IEnumerable<(WhatsAppWebhookValue Value, WhatsAppInboundMessage Message)> EnumerateMessages(
        WhatsAppWebhookPayload payload)
    {
        foreach (var entry in payload.Entry)
        {
            foreach (var change in entry.Changes)
            {
                if (change.Value.Messages is null)
                    continue;

                foreach (var message in change.Value.Messages)
                    yield return (change.Value, message);
            }
        }
    }

    private static void AddMedia(
        List<WhatsAppAttachment> result,
        string kind,
        WhatsAppMediaContent? media,
        string? fileName = null)
    {
        if (media is null)
            return;

        result.Add(new WhatsAppAttachment(
            kind,
            media.Id,
            media.MimeType,
            fileName,
            media.Caption,
            media.Sha256,
            media));
    }

    private static WhatsAppUserInfo BuildUser(string waId, WhatsAppContact? contact)
    {
        var name = contact?.Profile.Name;
        return new WhatsAppUserInfo(
            waId,
            name ?? waId,
            name ?? waId,
            IsBot: false);
    }

    private static DateTimeOffset ParseTimestamp(string timestamp)
        => long.TryParse(timestamp, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : DateTimeOffset.MinValue;

    private static string FormatLocation(WhatsAppLocationContent location)
    {
        var label = location.Name ?? "Location";
        if (!string.IsNullOrWhiteSpace(location.Address))
            return $"[{label}: {location.Address}]";
        return $"[{label}: {location.Latitude},{location.Longitude}]";
    }
}
