using System.Collections.Concurrent;
using HPD.Agent.Bots.Cards;
using HPD.Agent.Bots.Streaming;
using HPD.Agent.Channels;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Builder.App;
using Microsoft.Agents.Builder.State;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HPD.Agent.Bots.Teams;

/// <summary>
/// HPD bridge service for Microsoft Teams turns. The M365 Agents SDK owns the HTTP/auth/activity pipeline; this type
/// sends each message to its conversation's runtime channel and shows the channel's output in the live Teams turn.
/// </summary>
/// <remarks>
/// <para>Each Teams conversation is one conversation, keyed <c>teams</c> / <c>{conversation id}</c>; a message's
/// <c>ClientInputId</c> is <c>teams:{conversation id}:{activity id}</c>, so a redelivered activity is admitted once.</para>
/// <para>Output is shown only while the Teams turn that sent the message is open: the bot answers within that turn's
/// context, streaming natively. A message joined into the running turn is answered by that turn's stream; a queued
/// message's turn keeps its Teams turn open until it ends. Output with no open Teams turn, such as a turn read back
/// after a restart, is not shown.</para>
/// </remarks>
public sealed class TeamsBot : IBotChannelRenderer, IAsyncDisposable
{
    private const string PermissionChoiceActionId = "hpd.permission.select";

    private readonly TeamsBotConfig _config;
    private readonly HPDAgentHost _host;
    private readonly ILogger _logger;
    private readonly BotChannels _channels;
    private readonly TeamsCardRenderer _cardRenderer = new();
    private readonly TeamsFormatConverter _formatter = new();

    // The open Teams turns, by the ClientInputId of the message each one sent.
    private readonly ConcurrentDictionary<string, TeamsLiveTurn> _live = new(StringComparer.Ordinal);

    /// <summary>Creates the Teams bot.</summary>
    /// <param name="options">The bot's configuration.</param>
    /// <param name="host">The hosted runtime whose channels the bot uses.</param>
    /// <param name="streamingOptions">The <c>teams</c> streaming options; <see cref="TeamsBotServiceCollectionExtensions"/> sets every delta to be streamed.</param>
    /// <param name="logger">Logs Teams and channel failures.</param>
    public TeamsBot(
        IOptions<TeamsBotConfig> options,
        HPDAgentHost host,
        IOptionsMonitor<BotStreamingOptions>? streamingOptions = null,
        ILogger<TeamsBot>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(host);
        _config = options.Value;
        _host = host;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _channels = new BotChannels(
            host,
            TeamsConversation.Kind,
            this,
            _config,
            streamingOptions?.Get(TeamsConversation.Kind) ?? new BotStreamingOptions { EditInterval = TimeSpan.Zero },
            _logger);
    }

    internal TeamsBotConfig Config => _config;

    /// <summary>
    /// The bot's conversations, for your own code: open one, send to it, or stop its turn. Keys are <c>teams</c> /
    /// <c>{conversation id}</c>. Output of a turn with no open Teams turn is not shown.
    /// </summary>
    public BotChannels Channels => _channels;

    public event Action<TeamsCardActionEvent>? OnCardAction;

    public event Action<TeamsModalSubmitEvent>? OnModalSubmit;

    public event Action<TeamsReactionEvent>? OnReaction;

    /// <summary>Stops reading the bot's conversations. Running turns go on.</summary>
    public ValueTask DisposeAsync()
    {
        foreach (var live in _live.Values)
            live.Done.TrySetResult();
        return _channels.DisposeAsync();
    }

    /// <summary>
    /// Processes a Teams message activity from the M365 Agents SDK.
    /// </summary>
    public Task<bool> ProcessMessageAsync(ITurnContext turnContext, CancellationToken ct)
        => ProcessMessageAsync(new TeamsSdkTurn(turnContext), ct);

    /// <summary>
    /// Processes a Teams message activity and its turn state from the M365 Agents SDK.
    /// </summary>
    public Task<bool> ProcessMessageAsync(ITurnContext turnContext, ITurnState turnState, CancellationToken ct)
        => ProcessMessageAsync(new TeamsSdkTurn(turnContext, turnState), ct);

    /// <summary>
    /// Sends a message turn to its conversation and keeps the Teams turn open while the agent's turn that answers it
    /// runs, so its output streams into it.
    /// </summary>
    /// <returns>False for a message with no text, and for a redelivered one.</returns>
    internal async Task<bool> ProcessMessageAsync(ITeamsTurn turn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(turn);

        var text = _formatter.ToPlainText(turn.Text).Trim();
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var conversation = new TeamsConversation(turn.ConversationId);
        // Teams sends every message activity with an ID; without one the message is not deduplicated.
        var clientInputId = TeamsInputId.ForMessage(turn.ConversationId, turn.ActivityId ?? Guid.NewGuid().ToString("N"));
        var live = new TeamsLiveTurn(conversation.Key, turn);
        _live[clientInputId] = live;
        try
        {
            var channel = await _channels.OpenAsync(conversation.Key, ct);
            await PersistTeamsMetadataAsync(channel, turn, ct);

            var admission = await _channels.SendAsync(conversation.Key, new ChannelInput
            {
                Sender = new ChannelParticipant(turn.FromId ?? "", turn.FromName),
                Text = text,
                Contents = MapInputFiles(turn.InputFiles),
                ClientInputId = clientInputId,
            }, clientInputId, ct);

            if (admission is AgentAdmission.Started or AgentAdmission.Queued or AgentAdmission.Interrupted)
                await live.Done.Task.WaitAsync(ct);
            return admission is not AgentAdmission.Duplicate;
        }
        finally
        {
            _live.TryRemove(new KeyValuePair<string, TeamsLiveTurn>(clientInputId, live));
        }
    }

    public Task ProcessReactionAsync(ITurnContext turnContext, CancellationToken ct)
        => ProcessReactionAsync(new TeamsSdkTurn(turnContext), added: true, ct);

    internal Task ProcessReactionAsync(ITeamsTurn turn, bool added, CancellationToken ct)
    {
        var threadId = TeamsThreadId.FormatRaw(turn.ConversationId, turn.ServiceUrl);
        var reaction = turn.Values.TryGetValue("reactionsAdded.0.type", out var addedReaction)
            ? addedReaction
            : turn.Values.TryGetValue("reactionsRemoved.0.type", out var removedReaction)
                ? removedReaction
                : null;

        OnReaction?.Invoke(new TeamsReactionEvent(threadId, turn.ReplyToId, reaction, added));
        return Task.CompletedTask;
    }

    public Task ProcessInvokeAsync(ITurnContext turnContext, CancellationToken ct)
        => ProcessActionAsync(turnContext, ct);

    public Task ProcessActionAsync(ITurnContext turnContext, CancellationToken ct)
        => ProcessActionAsync(new TeamsSdkTurn(turnContext), ct);

    internal async Task ProcessActionAsync(ITeamsTurn turn, CancellationToken ct)
    {
        var threadId = TeamsThreadId.FormatRaw(turn.ConversationId, turn.ServiceUrl);
        var actionId = ReadValue(turn.Values, "actionId");
        if (string.IsNullOrWhiteSpace(actionId))
            return;

        if (string.Equals(turn.ActivityName, "task/submit", StringComparison.OrdinalIgnoreCase))
        {
            OnModalSubmit?.Invoke(new TeamsModalSubmitEvent(actionId, turn.Values, threadId));
            return;
        }

        if (actionId == PermissionChoiceActionId)
        {
            await ProcessPermissionActionAsync(turn, ct);
            return;
        }

        OnCardAction?.Invoke(new TeamsCardActionEvent(actionId, turn.Values, threadId));
    }

    internal Task ProcessInvokeAsync(ITeamsTurn turn, CancellationToken ct)
        => ProcessActionAsync(turn, ct);

    // A permission card's choice: answers the request in the conversation the card was clicked in.
    private async Task ProcessPermissionActionAsync(ITeamsTurn turn, CancellationToken ct)
    {
        var requestId = ReadValue(turn.Values, "requestId");
        var choiceId = ReadValue(turn.Values, "choiceId");
        if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(choiceId))
            return;

        var result = await _channels.RespondAsync(
            new TeamsConversation(turn.ConversationId).Key,
            requestId,
            choiceId,
            new ChannelParticipant(turn.FromId ?? "", turn.FromName),
            ct);
        if (result.Status != AgentRespondStatus.Accepted)
            _logger.LogDebug("Teams permission choice {ChoiceId} for request {RequestId} was not accepted: {Status}.", choiceId, requestId, result.Status);
    }

    internal Task<string> OpenDmAsync(string userId, CancellationToken ct = default)
        => throw new NotSupportedException(
            "Opening Teams direct messages requires proactive conversation wiring for the host tenant.");

    internal Task ProcessProactiveContinueAsync(ITurnContext turnContext, CancellationToken ct)
        => turnContext.SendActivityAsync("Teams proactive continuation received.", cancellationToken: ct);

    internal Task AddReactionAsync(string threadId, string messageId, string reaction, CancellationToken ct = default)
        => throw new NotSupportedException("Teams Bot API does not support adding reactions.");

    internal Task RemoveReactionAsync(string threadId, string messageId, string reaction, CancellationToken ct = default)
        => throw new NotSupportedException("Teams Bot API does not support removing reactions.");

    // ── IBotChannelRenderer ──────────────────────────────────────────────────

    async ValueTask IBotChannelRenderer.StartTurnAsync(BotTurn turn, CancellationToken cancellationToken)
    {
        if (!turn.IsLive || Live(turn) is not { } live)
        {
            _logger.LogDebug("Teams turn {Execution} in {Key} has no open Teams turn to show it.", turn.ThreadExecutionId, turn.Key);
            return;
        }

        turn.State = live;
        await live.Turn.QueueInformativeUpdateAsync("Thinking...", cancellationToken);
    }

    ValueTask IBotChannelRenderer.UpdateTextAsync(BotTurn turn, BotText text, CancellationToken cancellationToken)
    {
        Stream(turn, text);
        return ValueTask.CompletedTask;
    }

    ValueTask IBotChannelRenderer.CompleteTextAsync(BotTurn turn, BotText text, CancellationToken cancellationToken)
    {
        Stream(turn, text);
        return ValueTask.CompletedTask;
    }

    async ValueTask IBotChannelRenderer.FinishTurnAsync(BotTurn turn, BotTurnEnd end, CancellationToken cancellationToken)
    {
        if (turn.State is TeamsLiveTurn live)
        {
            try
            {
                if (BotChannelText.EndNote(end) is { } note)
                    live.QueueText(live.WroteText ? "\n\n" + note : note);
                await live.Turn.EndStreamAsync(cancellationToken);
            }
            finally
            {
                live.Done.TrySetResult();
            }
        }

        // Every message the turn answered ends its Teams turn, including queued ones it took in.
        foreach (var input in turn.Inputs)
        {
            if (input.ClientInputId is { } id && _live.TryGetValue(id, out var other))
                other.Done.TrySetResult();
        }
    }

    async ValueTask IBotChannelRenderer.PostCardAsync(ChannelKey key, BotTurn? turn, CardElement card, CancellationToken cancellationToken)
    {
        if ((turn?.State as TeamsLiveTurn ?? LiveIn(key)) is not { } live)
        {
            _logger.LogDebug("A card in {Key} has no open Teams turn to show it.", key);
            return;
        }

        await live.Turn.SendCardAsync(_cardRenderer.Render(card), cancellationToken);
    }

    async ValueTask<string?> IBotChannelRenderer.RenderRequestAsync(BotRequest request, CancellationToken cancellationToken)
    {
        if ((request.Turn?.State as TeamsLiveTurn ?? LiveIn(request.Key)) is not { } live)
        {
            _logger.LogDebug("Request {RequestId} in {Key} has no open Teams turn to show it.", request.RequestId, request.Key);
            return null;
        }

        if (request.Event is PermissionRequestEvent permission && request.Prompt is { Answerable: true } prompt)
            await live.Turn.SendCardAsync(BuildPermissionCard(request.RequestId, permission, prompt), cancellationToken);
        else
            await live.Turn.SendTextAsync(BotChannelText.Request(request, "Teams"), cancellationToken);
        return null;
    }

    ValueTask IBotChannelRenderer.CloseRequestAsync(BotRequestClosed closed, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    // A joined message is answered by the running turn's stream, and a queued one by its own turn: neither gets a reply.
    ValueTask IBotChannelRenderer.AcknowledgeAsync(BotInbound inbound, AgentAdmission admission, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    async ValueTask IBotChannelRenderer.RenderRejectedAsync(BotInbound inbound, AgentAdmission.Rejected rejected, CancellationToken cancellationToken)
    {
        if (inbound.Input.ClientInputId is { } id && _live.TryGetValue(id, out var live))
            await live.Turn.SendTextAsync(BotChannelText.Rejected, cancellationToken);
    }

    private TeamsLiveTurn? Live(BotTurn turn) =>
        turn.ReplyTarget is { } target && _live.TryGetValue(target, out var live) ? live : null;

    private TeamsLiveTurn? LiveIn(ChannelKey key) =>
        _live.Values.FirstOrDefault(live => live.Key == key && live.IsStreaming);

    // Teams streams by appending chunks, so each message's new text is queued once; the messages of a turn are
    // separated by a blank line.
    private static void Stream(BotTurn turn, BotText text)
    {
        if (turn.State is not TeamsLiveTurn live)
            return;

        text.Handle ??= text.MessageId;
        var current = text.Text;
        var sent = live.Sent.GetValueOrDefault(text) ?? "";

        // A message replaced with other text cannot be changed in the stream; only an extension of it is sent.
        if (current.Length <= sent.Length || !current.StartsWith(sent, StringComparison.Ordinal))
            return;

        if (sent.Length == 0 && live.WroteText)
            live.QueueText("\n\n");
        live.QueueText(current[sent.Length..]);
        live.Sent[text] = current;
    }

    private static string? ReadValue(IReadOnlyDictionary<string, string> values, string name) =>
        values.GetValueOrDefault(name)
            ?? values.GetValueOrDefault("action.data." + name)
            ?? values.GetValueOrDefault("data." + name);

    private static TeamsAdaptiveCard BuildPermissionCard(string requestId, PermissionRequestEvent permission, ChannelRequestPrompt prompt)
    {
        var body = new List<object>
        {
            new TeamsTextBlock(permission.Reason ?? prompt.Title, Weight: "Bolder", Size: "Medium"),
            new TeamsFactSet([new TeamsFact("Function", permission.FunctionName ?? permission.Authority ?? ""),
                new TeamsFact("Action", permission.Action ?? ""),
                new TeamsFact("Risk", permission.Risk?.ToString() ?? "Unspecified"),
                new TeamsFact("Source", permission.SourceName)])
        };
        if (permission.Arguments is { ValueKind: not System.Text.Json.JsonValueKind.Undefined } arguments)
            body.Add(new TeamsTextBlock(
                $"Arguments: {Truncate(arguments.GetRawText(), 500)}", Wrap: true));
        if (permission.Invocation is { } invocation)
            body.Add(new TeamsTextBlock(
                $"Mode: {invocation.Mode} | Input checks: {invocation.Validation} | Input origin: {invocation.IngressProvenance}", Wrap: true));
        if (permission.PersistenceUnavailableReason is { } unavailable)
            body.Add(new TeamsTextBlock($"Reusable approval unavailable: {unavailable}", Wrap: true));
        return new TeamsAdaptiveCard(Body: body, Actions: prompt.Choices.Select(choice => new TeamsSubmitAction(
            Title: choice.Label, Data: new Dictionary<string, string>
            {
                ["actionId"] = PermissionChoiceActionId, ["requestId"] = requestId, ["choiceId"] = choice.Id
            }, Style: choice.Kind switch
            {
                ChannelRequestChoiceKind.Approve => "positive",
                ChannelRequestChoiceKind.Deny => "destructive",
                _ => null,
            })).ToArray());
    }

    private static string Truncate(string value, int maximumLength) =>
        value.Length <= maximumLength ? value : value[..Math.Max(0, maximumLength - 3)] + "...";

    private static IReadOnlyList<AIContent> MapInputFiles(IReadOnlyList<InputFile> inputFiles)
    {
        if (inputFiles.Count == 0)
            return [];

        var attachments = new List<AIContent>(inputFiles.Count);
        foreach (var file in inputFiles)
        {
            var contentType = string.IsNullOrWhiteSpace(file.ContentType)
                ? "application/octet-stream"
                : file.ContentType;

            attachments.Add(new DataContent(file.Content.ToMemory(), contentType)
            {
                Name = file.Filename,
            });
        }

        return attachments;
    }

    private async Task PersistTeamsMetadataAsync(AgentChannel channel, ITeamsTurn turn, CancellationToken ct)
    {
        var store = _host.Store;
        var session = await store.LoadSessionAsync(channel.Scope.SessionId, ct);
        if (session is null)
            return;

        session.Metadata["teams.conversationId"] = turn.ConversationId;
        session.Metadata["teams.serviceUrl"] = turn.ServiceUrl;

        if (!string.IsNullOrWhiteSpace(turn.TenantId))
            session.Metadata["teams.tenantId"] = turn.TenantId;

        if (TryBuildChannelContext(turn.Values) is { } channelContext)
            session.Metadata["teams.channelContext"] = channelContext;

        await store.SaveSessionAsync(session, ct);
    }

    private static Dictionary<string, string>? TryBuildChannelContext(IReadOnlyDictionary<string, string> values)
    {
        var teamId = values.TryGetValue("channelData.team.id", out var nestedTeamId)
            ? nestedTeamId
            : values.TryGetValue("team.id", out var teamIdValue)
                ? teamIdValue
                : null;

        var channelId = values.TryGetValue("channelData.channel.id", out var nestedChannelId)
            ? nestedChannelId
            : values.TryGetValue("channel.id", out var channelIdValue)
                ? channelIdValue
                : null;

        return string.IsNullOrWhiteSpace(teamId) || string.IsNullOrWhiteSpace(channelId)
            ? null
            : new Dictionary<string, string>
            {
                ["teamId"] = teamId,
                ["channelId"] = channelId,
            };
    }

    // An open Teams turn: its stream, what each message has sent into it, and when the agent's turn that answers it ended.
    private sealed class TeamsLiveTurn(ChannelKey key, ITeamsTurn turn)
    {
        public ChannelKey Key { get; } = key;

        public ITeamsTurn Turn { get; } = turn;

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // The text of each message sent into the stream so far.
        public Dictionary<BotText, string> Sent { get; } = [];

        public bool WroteText { get; private set; }

        public bool IsStreaming => !Done.Task.IsCompleted;

        public void QueueText(string text)
        {
            Turn.QueueTextChunk(text);
            WroteText = true;
        }
    }
}
