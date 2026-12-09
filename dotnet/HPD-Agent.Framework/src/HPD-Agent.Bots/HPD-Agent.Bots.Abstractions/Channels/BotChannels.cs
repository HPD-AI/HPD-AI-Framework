using System.Collections.Concurrent;
using HPD.Agent.Bots.Streaming;
using HPD.Agent.Channels;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Agent.Bots;

/// <summary>
/// A bot's conversations on runtime channels: one channel per platform conversation, with a long-lived reader of its
/// output that drives the adapter's <see cref="IBotChannelRenderer"/>. An adapter builds one, sends each platform
/// message with <see cref="SendAsync"/>, and answers its buttons with <see cref="RespondAsync"/>,
/// <see cref="AnswerAsync"/> and <see cref="InterruptAsync"/>; it only builds keys, inputs and platform messages.
/// </summary>
/// <remarks>
/// <para>For each conversation it opens the channel with the bot's <see cref="BotChannelConfig"/>, reads its output
/// from the conversation's checkpoint in <see cref="AgentRuntime.ChannelStore"/>, and writes the checkpoint as turns,
/// messages and requests end. A conversation read for the first time is read from its beginning; a stored
/// conversation with no checkpoint is read live, with its pending requests shown first. After a restart, the first
/// conversation the bot opens also reopens every conversation of its <see cref="Kind"/> that a checkpoint shows with a
/// running turn or an open request (<see cref="ResumeAsync"/>).</para>
/// <para>Reply targets: <see cref="SendAsync"/> keeps a bounded map from each input's <c>ClientInputId</c> to the
/// reply target the adapter passed. A turn replies to the target of the first input its
/// <see cref="ChannelOutput.TurnStarted"/> names (<see cref="BotTurn.ReplyTarget"/>). An input joined into a running
/// turn, or queued behind it, gets only <see cref="IBotChannelRenderer.AcknowledgeAsync"/>; a refused one gets
/// <see cref="IBotChannelRenderer.RenderRejectedAsync"/>.</para>
/// <para>Streamed text is throttled to <see cref="BotStreamingOptions.EditInterval"/> per turn. Each assistant message
/// with text is shown once, the first one in the turn's placeholder. Cards (<see cref="CardContentEvent"/>) are posted
/// as new messages after the text that was streaming. A channel with nothing running closes after
/// <see cref="BotChannelConfig.IdleTimeout"/> and reopens on the conversation's next message.</para>
/// </remarks>
public sealed partial class BotChannels : IAsyncDisposable
{
    private const int TargetCapacity = 10_000;

    private readonly HPDAgentHost _host;
    private readonly IBotChannelRenderer _renderer;
    private readonly BotChannelConfig _config;
    private readonly TimeSpan? _editInterval;
    private readonly ILogger _logger;
    private readonly ReplyTargets _targets = new(TargetCapacity);
    private readonly ConcurrentDictionary<ChannelKey, Lazy<Task<Pump>>> _pumps = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _queueLock = new();
    private readonly Dictionary<ChannelKey, Task> _queues = [];
    private Task _resume = Task.CompletedTask;
    private int _resumeStarted;
    private int _disposed;

    /// <summary>Creates a bot's conversations.</summary>
    /// <param name="host">The hosted runtime; its runtime is read on first use, after the host starts.</param>
    /// <param name="kind">The <see cref="ChannelKey.Kind"/> of the bot's conversations, such as <c>slack</c>.</param>
    /// <param name="renderer">Shows the output on the platform.</param>
    /// <param name="config">Who answers, sessions, busy behavior and idle timeout.</param>
    /// <param name="streaming">How streamed text is edited; 500 ms edits when null.</param>
    /// <param name="logger">Logs platform and channel failures.</param>
    public BotChannels(
        HPDAgentHost host,
        string kind,
        IBotChannelRenderer renderer,
        BotChannelConfig config,
        BotStreamingOptions? streaming = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(config);
        _host = host;
        Kind = kind;
        _renderer = renderer;
        _config = config;
        _editInterval = (streaming ?? new BotStreamingOptions()).EditInterval;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>The <see cref="ChannelKey.Kind"/> of the bot's conversations.</summary>
    public string Kind { get; }

    private AgentRuntime Runtime => _host.Runtime;

    /// <summary>
    /// Runs <paramref name="work"/> for a conversation after the platform's request was acknowledged: in order with
    /// the conversation's other work, beside other conversations' work, and stopped when the bot stops. Use it to
    /// return a webhook's response first and open the channel, look up users and download files after it.
    /// </summary>
    /// <param name="key">The conversation.</param>
    /// <param name="work">The work; an exception from it is logged.</param>
    public void Enqueue(ChannelKey key, Func<CancellationToken, Task> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        ThrowIfDisposed();
        lock (_queueLock)
        {
            var previous = _queues.GetValueOrDefault(key) ?? Task.CompletedTask;
            var next = RunQueuedAsync(key, previous, work);
            _queues[key] = next;
            _ = next.ContinueWith(
                done =>
                {
                    lock (_queueLock)
                    {
                        if (_queues.TryGetValue(key, out var current) && current == done)
                            _queues.Remove(key);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Opens a conversation's channel, as its first message would, and starts reading its output; an open
    /// conversation is returned as it is. Opening a new conversation fires the runtime's channel-opened hook.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not of this bot's <see cref="Kind"/>.</exception>
    public async ValueTask<AgentChannel> OpenAsync(ChannelKey key, CancellationToken cancellationToken = default) =>
        (await EnsurePumpAsync(key, cancellationToken).ConfigureAwait(false)).Channel;

    /// <summary>
    /// Sends a platform message to its conversation and shows its admission: a joined or queued message is
    /// acknowledged, a refused one is told so, and a started turn is shown from the channel's output.
    /// </summary>
    /// <param name="key">The conversation.</param>
    /// <param name="input">The message; set its <c>ClientInputId</c> from the platform's message ID so a redelivery is a duplicate.</param>
    /// <param name="replyTarget">
    /// Where a turn this message starts replies, in the adapter's own encoding, such as an interaction token; null
    /// when the conversation itself is the target. Kept by <c>ClientInputId</c> in a bounded map.
    /// </param>
    /// <param name="cancellationToken">Withdraws the message while it waits to be admitted.</param>
    /// <returns>The admission.</returns>
    public async ValueTask<AgentAdmission> SendAsync(
        ChannelKey key,
        ChannelInput input,
        string? replyTarget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.ClientInputId is { } clientInputId && replyTarget is not null)
            _targets.Set(clientInputId, replyTarget);

        AgentAdmission admission;
        for (var attempt = 0; ; attempt++)
        {
            var pump = await EnsurePumpAsync(key, cancellationToken).ConfigureAwait(false);
            pump.BeginSend();
            try
            {
                admission = await pump.Channel.SendAsync(input, cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (ObjectDisposedException) when (attempt == 0)
            {
                // The channel closed between opening and sending, such as when it went idle: open it again.
            }
            finally
            {
                pump.EndSend();
            }
        }

        var inbound = new BotInbound(key, input, replyTarget);
        switch (admission)
        {
            case AgentAdmission.Joined or AgentAdmission.Queued:
                await RenderAsync(key, () => _renderer.AcknowledgeAsync(inbound, admission, _stopping.Token)).ConfigureAwait(false);
                break;
            case AgentAdmission.Rejected rejected:
                await RenderAsync(key, () => _renderer.RenderRejectedAsync(inbound, rejected, _stopping.Token)).ConfigureAwait(false);
                break;
        }
        return admission;
    }

    /// <summary>
    /// Answers a pending request with one of its prompt's choices, such as an approval button, naming who answered.
    /// </summary>
    /// <param name="key">The conversation.</param>
    /// <param name="requestId">The request.</param>
    /// <param name="choiceId">The choice's <see cref="ChannelRequestChoice.Id"/>.</param>
    /// <param name="by">Who answered.</param>
    /// <param name="cancellationToken">Cancels the answer.</param>
    /// <returns>
    /// The result: <see cref="AgentRespondStatus.NotFound"/> when the request is not pending (answered, ended, or of
    /// another conversation), <see cref="AgentRespondStatus.InvalidResponse"/> when it cannot be answered here or the
    /// choice is not one of its choices.
    /// </returns>
    public async ValueTask<AgentRespondResult> RespondAsync(
        ChannelKey key,
        string requestId,
        string choiceId,
        ChannelParticipant by,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(choiceId);
        return await RespondCoreAsync(key, requestId, by, prompt =>
            prompt.Choices.Any(choice => string.Equals(choice.Id, choiceId, StringComparison.Ordinal))
                ? prompt.CreateChoiceResponse(choiceId)
                : null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Answers the questions of a pending request, naming who answered.</summary>
    /// <param name="key">The conversation.</param>
    /// <param name="requestId">The request.</param>
    /// <param name="answers">One answer per question.</param>
    /// <param name="by">Who answered.</param>
    /// <param name="cancellationToken">Cancels the answer.</param>
    /// <returns>
    /// The result: <see cref="AgentRespondStatus.NotFound"/> when the request is not pending,
    /// <see cref="AgentRespondStatus.InvalidResponse"/> when it asks no questions or cannot be answered here.
    /// </returns>
    public async ValueTask<AgentRespondResult> AnswerAsync(
        ChannelKey key,
        string requestId,
        IReadOnlyList<QuestionAnswer> answers,
        ChannelParticipant by,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(answers);
        return await RespondCoreAsync(key, requestId, by, prompt =>
            prompt.CreateAnswersResponse?.Invoke(answers, QuestionOutcome.Answered), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A request pending in a conversation, with its prompt; null when it is not pending.</summary>
    public async ValueTask<ChannelPendingRequest?> GetPendingRequestAsync(
        ChannelKey key,
        string requestId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        var pump = await EnsurePumpAsync(key, cancellationToken).ConfigureAwait(false);
        return pump.FindPending(requestId);
    }

    /// <summary>
    /// A request pending in a conversation whose <see cref="BotControls.RequestToken"/> is <paramref name="token"/>: how a
    /// button that carries only the token finds its request. Null when none is pending.
    /// </summary>
    internal async ValueTask<ChannelPendingRequest?> GetPendingRequestByTokenAsync(
        ChannelKey key,
        string token,
        CancellationToken cancellationToken = default)
    {
        var pump = await EnsurePumpAsync(key, cancellationToken).ConfigureAwait(false);
        return pump.Pending().FirstOrDefault(pending =>
            string.Equals(BotControls.RequestToken(pending.RequestId), token, StringComparison.Ordinal));
    }

    /// <summary>
    /// Acts on a click of one of the bot's own buttons in a conversation: stops the turn, or answers the request with the
    /// choice or option picked.
    /// </summary>
    /// <param name="key">The conversation the button was clicked in.</param>
    /// <param name="control">The button.</param>
    /// <param name="by">Who clicked.</param>
    /// <param name="clickId">The platform's ID of the click, so a redelivered stop is the same stop.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Null when it was done; otherwise what to tell the person who clicked.</returns>
    internal async ValueTask<string?> ClickAsync(
        ChannelKey key,
        BotControl control,
        ChannelParticipant by,
        string clickId,
        CancellationToken cancellationToken = default)
    {
        if (control.Kind == BotControlKind.Stop)
        {
            var stopped = await InterruptAsync(
                key, $"{Kind}:stop:{clickId}", control.ExecutionId, $"{Kind}:stop", cancellationToken).ConfigureAwait(false);
            return stopped.Disposition == AgentInputDisposition.Accepted ? null : "Nothing is running to stop.";
        }

        var pending = await GetPendingRequestByTokenAsync(key, control.Token, cancellationToken).ConfigureAwait(false);
        if (pending?.Prompt is not { Answerable: true } prompt)
            return BotChannelText.NotAnswered(AgentRespondStatus.NotFound);
        AgentRespondResult result;
        switch (control.Kind)
        {
            case BotControlKind.Choice when control.Index >= 0 && control.Index < prompt.Choices.Count:
                result = await RespondAsync(key, pending.RequestId, prompt.Choices[control.Index].Id, by, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case BotControlKind.Option when BotQuestionAnswers.FromOption(prompt, control.Index) is { } answers:
                result = await AnswerAsync(key, pending.RequestId, answers, by, cancellationToken).ConfigureAwait(false);
                break;
            default:
                return BotChannelText.NotAnswered(AgentRespondStatus.InvalidResponse);
        }
        return result.Accepted ? null : BotChannelText.NotAnswered(result.Status);
    }

    /// <summary>
    /// Answers the oldest pending request with questions in a conversation with a message's text, for a platform with no
    /// form (see <see cref="BotQuestionAnswers"/>). The message is then not sent as input.
    /// </summary>
    /// <returns>Null when no answerable request with questions is pending; otherwise the result.</returns>
    internal async ValueTask<AgentRespondResult?> TryAnswerByTextAsync(
        ChannelKey key,
        string? text,
        ChannelParticipant by,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var pump = await EnsurePumpAsync(key, cancellationToken).ConfigureAwait(false);
        var pending = pump.Pending().FirstOrDefault(static pending =>
            pending.Prompt is { Answerable: true, Questions.Count: > 0, CreateAnswersResponse: not null });
        if (pending is null)
            return null;
        return await AnswerAsync(key, pending.RequestId, BotQuestionAnswers.FromText(pending.Prompt!, text), by, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Stops a turn of a conversation, such as from the stop control on its placeholder. The turn ends as
    /// <see cref="ThreadExecutionOutcome.Cancelled"/>.
    /// </summary>
    /// <param name="key">The conversation.</param>
    /// <param name="interruptId">The stop's own ID, such as the platform's click ID; a retry passes the same one.</param>
    /// <param name="threadExecutionId">The turn to stop (<see cref="BotTurn.ThreadExecutionId"/>); null stops the turn running now.</param>
    /// <param name="reason">Why, recorded with the cancellation.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// <see cref="AgentInputDisposition.Accepted"/> when the turn was stopped, <see cref="AgentInputDisposition.NoActiveExecution"/>
    /// when nothing ran, <see cref="AgentInputDisposition.ActiveExecutionMismatch"/> when another turn runs than the one named.
    /// </returns>
    public async ValueTask<AgentInputResult.Control> InterruptAsync(
        ChannelKey key,
        string interruptId,
        string? threadExecutionId = null,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var pump = await EnsurePumpAsync(key, cancellationToken).ConfigureAwait(false);
        return await pump.Channel.InterruptAsync(interruptId, threadExecutionId, reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reopens every conversation of this bot's <see cref="Kind"/> whose checkpoint shows a running turn or an open
    /// request, so their output is shown and their placeholders finished. The first conversation the bot opens starts
    /// it once in the background; call it to resume at a time of your choice.
    /// </summary>
    public async Task ResumeAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _resumeStarted, 1);
        await foreach (var (key, checkpoint) in Runtime.ChannelStore.ListCheckpointsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!string.Equals(key.Kind, Kind, StringComparison.Ordinal) ||
                !BotChannelState.Parse(checkpoint.AdapterState).HasOpenWork)
                continue;
            try
            {
                await EnsurePumpAsync(key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Resuming conversation {Key} failed.", key);
            }
        }
    }

    /// <summary>
    /// Stops reading every conversation and closes their channels. Running turns go on, and their output is shown
    /// when the conversations open again.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _stopping.CancelAsync().ConfigureAwait(false);
        foreach (var pump in _pumps.Values)
        {
            if (!pump.IsValueCreated)
                continue;
            try
            {
                await (await pump.Value.ConfigureAwait(false)).StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "A conversation did not open before the bot stopped.");
            }
        }
        await Task.WhenAll(QueuedWork()).ConfigureAwait(false);
        await _resume.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stopping.Dispose();
    }

    /// <summary>Completes when the work queued with <see cref="Enqueue"/> so far has run.</summary>
    internal Task WhenQueuedWorkDoneAsync() => Task.WhenAll(QueuedWork());

    /// <summary>The reader of an open conversation, for tests.</summary>
    internal bool TryGetOpen(ChannelKey key, out AgentChannel channel)
    {
        channel = null!;
        if (!_pumps.TryGetValue(key, out var lazy) || !lazy.IsValueCreated || !lazy.Value.IsCompletedSuccessfully)
            return false;
        var pump = lazy.Value.Result;
        if (!pump.IsRunning)
            return false;
        channel = pump.Channel;
        return true;
    }

    private Task[] QueuedWork()
    {
        lock (_queueLock)
            return [.. _queues.Values];
    }

    private async Task RunQueuedAsync(ChannelKey key, Task previous, Func<CancellationToken, Task> work)
    {
        // Return to the caller at once, so the platform gets its response before any of the work runs.
        await Task.Yield();
        await previous.ConfigureAwait(false);
        if (_stopping.IsCancellationRequested)
            return;
        try
        {
            await work(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Handling a message for conversation {Key} failed.", key);
        }
    }

    private async ValueTask<Pump> EnsurePumpAsync(ChannelKey key, CancellationToken cancellationToken)
    {
        if (!string.Equals(key.Kind, Kind, StringComparison.Ordinal))
            throw new ArgumentException($"Conversation '{key}' is not a '{Kind}' conversation.", nameof(key));
        ThrowIfDisposed();
        StartResume();
        while (true)
        {
            var lazy = _pumps.GetOrAdd(key, static (key, owner) => new Lazy<Task<Pump>>(() => owner.StartPumpAsync(key)), this);
            Pump pump;
            try
            {
                pump = await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                _pumps.TryRemove(new KeyValuePair<ChannelKey, Lazy<Task<Pump>>>(key, lazy));
                throw;
            }
            if (pump.IsRunning)
                return pump;
            _pumps.TryRemove(new KeyValuePair<ChannelKey, Lazy<Task<Pump>>>(key, lazy));
        }
    }

    private async Task<Pump> StartPumpAsync(ChannelKey key)
    {
        var runtime = Runtime;
        var ct = _stopping.Token;
        var stored = await runtime.ChannelStore.GetAsync(key, ct).ConfigureAwait(false);
        var channel = await runtime.Channels.GetOrOpenAsync(key, _config.ToChannelOptions(), ct).ConfigureAwait(false);
        var checkpoint = await runtime.ChannelStore.GetCheckpointAsync(key, ct).ConfigureAwait(false);
        var from = checkpoint is not null
            ? ThreadSetReadStart.After(checkpoint.Cursor)
            : stored is null ? ThreadSetReadStart.Beginning : ThreadSetReadStart.Live;
        var pump = new Pump(this, key, channel, BotChannelState.Parse(checkpoint?.AdapterState));
        pump.Start(from, showPending: checkpoint is null && stored is not null);
        return pump;
    }

    private void StartResume()
    {
        if (Interlocked.Exchange(ref _resumeStarted, 1) == 0)
            _resume = Task.Run(() => ResumeAsync(_stopping.Token));
    }

    private void Forget(Pump pump)
    {
        foreach (var (key, lazy) in _pumps)
        {
            if (key == pump.Key && lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully && lazy.Value.Result == pump)
                _pumps.TryRemove(new KeyValuePair<ChannelKey, Lazy<Task<Pump>>>(key, lazy));
        }
    }

    // A platform call that fails is logged; the conversation goes on.
    private async ValueTask RenderAsync(ChannelKey key, Func<ValueTask> render)
    {
        try
        {
            await render().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Showing output of conversation {Key} on the platform failed.", key);
        }
    }

    private async ValueTask<T?> RenderAsync<T>(ChannelKey key, Func<ValueTask<T?>> render)
    {
        try
        {
            return await render().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            return default;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Showing output of conversation {Key} on the platform failed.", key);
            return default;
        }
    }

    private async ValueTask<AgentRespondResult> RespondCoreAsync(
        ChannelKey key,
        string requestId,
        ChannelParticipant by,
        Func<ChannelRequestPrompt, AgentEvent?> respond,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(by);
        var pump = await EnsurePumpAsync(key, cancellationToken).ConfigureAwait(false);
        var pending = pump.FindPending(requestId);
        if (pending is null)
            return new AgentRespondResult(
                AgentRespondStatus.NotFound, requestId, $"No request '{requestId}' is pending in conversation '{key}'.");
        if (pending.Prompt is not { Answerable: true } prompt || respond(prompt) is not { } response)
            return new AgentRespondResult(
                AgentRespondStatus.InvalidResponse, requestId, $"Request '{requestId}' cannot be answered that way here.");
        return await pump.Channel.RespondAsync(requestId, response, by, cancellationToken).ConfigureAwait(false);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>A bounded map from client input ID to reply target; the oldest entry goes first.</summary>
    private sealed class ReplyTargets(int capacity)
    {
        private readonly Dictionary<string, string> _targets = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();
        private readonly object _lock = new();

        public void Set(string clientInputId, string target)
        {
            lock (_lock)
            {
                if (_targets.TryAdd(clientInputId, target))
                {
                    _order.Enqueue(clientInputId);
                    while (_order.Count > capacity)
                        _targets.Remove(_order.Dequeue());
                }
            }
        }

        public string? Get(string clientInputId)
        {
            lock (_lock)
                return _targets.GetValueOrDefault(clientInputId);
        }
    }
}
