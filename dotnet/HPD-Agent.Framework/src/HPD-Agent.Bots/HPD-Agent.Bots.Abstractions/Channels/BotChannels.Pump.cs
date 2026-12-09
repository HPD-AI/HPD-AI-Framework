using HPD.Agent.Channels;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Bots;

public sealed partial class BotChannels
{
    private const int RecentTextCapacity = 64;

    /// <summary>
    /// The reader of one conversation's output: it keeps the turns, messages and requests the platform shows, calls
    /// the renderer, and writes the checkpoint. Everything but the counters runs on its read loop.
    /// </summary>
    private sealed class Pump
    {
        private readonly BotChannels _owner;
        private readonly CancellationTokenSource _stop;
        private readonly CancellationToken _token;
        private readonly Dictionary<string, BotTurn> _turns = new(StringComparer.Ordinal);
        private readonly Dictionary<string, BotRequestState> _requests = new(StringComparer.Ordinal);
        private readonly LinkedList<(BotTurn Turn, BotText Text)> _recent = new();
        private Task _loop = Task.CompletedTask;
        private long _lastActivity = System.Environment.TickCount64;
        private int _sending;
        private int _openWork;
        private volatile bool _closing;

        public Pump(BotChannels owner, ChannelKey key, AgentChannel channel, BotChannelState state)
        {
            _owner = owner;
            Key = key;
            Channel = channel;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(owner._stopping.Token);
            _token = _stop.Token;
            foreach (var turn in state.Turns)
            {
                _turns[turn.Id] = new BotTurn(key, turn.Id, turn.AgentId, [], turn.Target, isLive: false, owner._editInterval)
                {
                    Placeholder = turn.Placeholder,
                    PlaceholderUsed = turn.PlaceholderUsed,
                    ResumedTextHandle = turn.Text
                };
            }
            foreach (var request in state.Requests)
                _requests[request.Id] = request;
            UpdateOpenWork();
        }

        public ChannelKey Key { get; }

        public AgentChannel Channel { get; }

        public bool IsRunning => !_closing && !_loop.IsCompleted && !Channel.Completion.IsCompleted;

        private IBotChannelRenderer Renderer => _owner._renderer;

        private CancellationToken Token => _token;

        public void Start(ThreadSetReadStart from, bool showPending)
        {
            // The read is opened here, before the caller sends, so nothing the send starts is missed.
            var reader = Channel.ReadOutputAsync(from, Token);
            _loop = Task.Run(() => RunAsync(reader, showPending));
            _ = Task.Run(WatchIdleAsync);
        }

        public void BeginSend()
        {
            Interlocked.Increment(ref _sending);
            Touch();
        }

        public void EndSend()
        {
            Interlocked.Decrement(ref _sending);
            Touch();
        }

        public IReadOnlyList<ChannelPendingRequest> Pending()
        {
            try
            {
                return Channel.GetPendingRequests();
            }
            catch (ObjectDisposedException)
            {
                return [];
            }
        }

        public ChannelPendingRequest? FindPending(string requestId)
        {
            try
            {
                return Channel.GetPendingRequests()
                    .FirstOrDefault(pending => string.Equals(pending.RequestId, requestId, StringComparison.Ordinal));
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }

        public async Task StopAsync()
        {
            _closing = true;
            try
            {
                await Channel.CloseAsync("bot stopped").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _owner._logger.LogDebug(ex, "Closing conversation {Key} failed.", Key);
            }
            try
            {
                await _stop.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The read already ended.
            }
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        private void Touch() => Volatile.Write(ref _lastActivity, System.Environment.TickCount64);

        private void UpdateOpenWork() => Volatile.Write(ref _openWork, _turns.Count + _requests.Count);

        private async Task RunAsync(IAsyncEnumerable<ChannelOutput> reader, bool showPending)
        {
            try
            {
                if (showPending)
                    await ShowPendingAsync().ConfigureAwait(false);
                while (true)
                {
                    try
                    {
                        await foreach (var output in reader.ConfigureAwait(false))
                        {
                            Touch();
                            await HandleAsync(output).ConfigureAwait(false);
                            UpdateOpenWork();
                        }
                        return;
                    }
                    catch (ThreadSetObservationFellBehindException behind)
                    {
                        _owner._logger.LogWarning("Reading conversation {Key} fell behind; reading again after its cursor.", Key);
                        reader = Channel.ReadOutputAsync(ThreadSetReadStart.After(behind.Cursor), Token);
                    }
                }
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested)
            {
            }
            catch (ObjectDisposedException) when (_closing || Channel.Completion.IsCompleted)
            {
            }
            catch (Exception ex)
            {
                // The channel faulted; it is closed, and the conversation's next message opens it again.
                _owner._logger.LogError(ex, "Reading conversation {Key} failed; the channel ended.", Key);
            }
            finally
            {
                _closing = true;
                _owner.Forget(this);
                _stop.Cancel();
                _stop.Dispose();
            }
        }

        // A conversation stored before any checkpoint is read live; requests already waiting are shown first.
        private async Task ShowPendingAsync()
        {
            foreach (var pending in Channel.GetPendingRequests())
            {
                if (_requests.ContainsKey(pending.RequestId) || pending.Snapshot.Request is not AgentEvent request)
                    continue;
                await ShowRequestAsync(pending.RequestId, pending.Prompt, request, isInner: false, turn: null).ConfigureAwait(false);
            }
            UpdateOpenWork();
        }

        internal async Task HandleAsync(ChannelOutput output)
        {
            var executionId = output.Source.Event.ThreadExecutionId ?? output.Source.Route.ThreadExecutionId;
            switch (output)
            {
                case ChannelOutput.TurnStarted started:
                    await StartTurnAsync(started).ConfigureAwait(false);
                    await SaveAsync(output.Cursor).ConfigureAwait(false);
                    break;

                case ChannelOutput.TextStarted text:
                    TurnOf(executionId, text.AgentId).AddMessage(text.MessageId);
                    break;

                case ChannelOutput.TextDelta delta when TextOf(executionId, delta.MessageId) is (var turn, var text):
                    text.Append(delta.Text);
                    if (output.IsLive && !string.IsNullOrWhiteSpace(text.Text) && turn.Throttle.TryEnter())
                    {
                        var shown = text.Handle is not null;
                        await _owner.RenderAsync(Key, () => Renderer.UpdateTextAsync(turn, text, Token)).ConfigureAwait(false);
                        if (!shown && text.Handle is not null)
                            await SaveAsync(output.Cursor).ConfigureAwait(false);
                    }
                    break;

                case ChannelOutput.TextCompleted completed when TextOf(executionId, completed.MessageId) is (var turn, var text):
                    text.Set(completed.Text);
                    text.IsCompleted = true;
                    if (!string.IsNullOrWhiteSpace(completed.Text))
                    {
                        await _owner.RenderAsync(Key, () => Renderer.CompleteTextAsync(turn, text, Token)).ConfigureAwait(false);
                        Remember(turn, text);
                    }
                    if (!turn.IsStreaming)
                        await PostPendingCardsAsync(turn).ConfigureAwait(false);
                    await SaveAsync(output.Cursor).ConfigureAwait(false);
                    break;

                case ChannelOutput.TextReplaced replaced when Recent(replaced.MessageId) is (var turn, var text):
                    text.Set(replaced.Text);
                    await _owner.RenderAsync(Key, () => Renderer.CompleteTextAsync(turn, text, Token)).ConfigureAwait(false);
                    break;

                case ChannelOutput.Request request:
                    await RequestAsync(request, executionId).ConfigureAwait(false);
                    await SaveAsync(output.Cursor).ConfigureAwait(false);
                    break;

                case ChannelOutput.RequestClosed closed:
                    if (_requests.Remove(closed.RequestId, out var shownRequest))
                    {
                        await _owner.RenderAsync(Key, () => Renderer.CloseRequestAsync(
                            new BotRequestClosed(Key, closed.RequestId, shownRequest.Handle, shownRequest.Target, closed.Reason, closed.ResponderId),
                            Token)).ConfigureAwait(false);
                        await SaveAsync(output.Cursor).ConfigureAwait(false);
                    }
                    break;

                case ChannelOutput.TurnFinished finished:
                    await FinishTurnAsync(executionId, new BotTurnEnd(finished.Outcome)).ConfigureAwait(false);
                    await SaveAsync(output.Cursor).ConfigureAwait(false);
                    break;

                case ChannelOutput.TurnFailed failed:
                    await FinishTurnAsync(executionId, new BotTurnEnd(ThreadExecutionOutcome.Failed, failed.SafeCode)).ConfigureAwait(false);
                    await SaveAsync(output.Cursor).ConfigureAwait(false);
                    break;

                case ChannelOutput.Other { Source.Event: CardContentEvent card }:
                    // A card published outside the turn's own events belongs to the turn running now, as a request does.
                    var cardTurn = executionId is not null && _turns.TryGetValue(executionId, out var own)
                        ? own
                        : _turns.Values.LastOrDefault();
                    if (cardTurn is { IsStreaming: true })
                    {
                        cardTurn.PendingCards.Add(card.Card);
                        break;
                    }
                    await _owner.RenderAsync(Key, () => Renderer.PostCardAsync(Key, cardTurn, card.Card, Token)).ConfigureAwait(false);
                    await SaveAsync(output.Cursor).ConfigureAwait(false);
                    break;
            }
        }

        private async Task StartTurnAsync(ChannelOutput.TurnStarted started)
        {
            var executionId = ((ThreadExecutionStartedEvent)started.Source.Event).ThreadExecutionId;
            var target = started.Inputs.FirstOrDefault()?.ClientInputId is { } clientInputId
                ? _owner._targets.Get(clientInputId)
                : null;
            if (_turns.TryGetValue(executionId, out var resumed))
            {
                // Resumed from a checkpoint: it keeps its placeholder and is not started again.
                resumed.AgentId = started.AgentId;
                resumed.Inputs = started.Inputs;
                resumed.ReplyTarget ??= target;
                return;
            }

            var turn = new BotTurn(Key, executionId, started.AgentId, started.Inputs, target, started.IsLive, _owner._editInterval);
            _turns[executionId] = turn;
            await _owner.RenderAsync(Key, () => Renderer.StartTurnAsync(turn, Token)).ConfigureAwait(false);
        }

        private async Task FinishTurnAsync(string? executionId, BotTurnEnd end)
        {
            if (executionId is null || !_turns.Remove(executionId, out var turn))
                return;
            await PostPendingCardsAsync(turn).ConfigureAwait(false);
            await _owner.RenderAsync(Key, () => Renderer.FinishTurnAsync(turn, end, Token)).ConfigureAwait(false);
        }

        private async Task RequestAsync(ChannelOutput.Request request, string? executionId)
        {
            if (_requests.ContainsKey(request.RequestId))
                return;
            // A request read back from history is shown only while it still waits.
            if (!request.IsLive && FindPending(request.RequestId) is null)
                return;
            var turn = executionId is not null && _turns.TryGetValue(executionId, out var own)
                ? own
                : _turns.Values.LastOrDefault();
            await ShowRequestAsync(
                    request.RequestId, request.Prompt, request.Source.Event, request.Source.Route.Path.Count > 1, turn)
                .ConfigureAwait(false);
        }

        private async Task ShowRequestAsync(
            string requestId,
            ChannelRequestPrompt? prompt,
            AgentEvent evt,
            bool isInner,
            BotTurn? turn)
        {
            var shown = new BotRequest(Key, requestId, prompt, evt, isInner, turn);
            var handle = await _owner.RenderAsync(Key, () => Renderer.RenderRequestAsync(shown, Token)).ConfigureAwait(false);
            if (handle is not null)
                _requests[requestId] = new BotRequestState(requestId, handle, turn?.ReplyTarget);
        }

        private async Task PostPendingCardsAsync(BotTurn turn)
        {
            foreach (var card in turn.PendingCards)
                await _owner.RenderAsync(Key, () => Renderer.PostCardAsync(Key, turn, card, Token)).ConfigureAwait(false);
            turn.PendingCards.Clear();
        }

        // A turn whose start this read did not see, such as one under way when a live read opened: it posts no
        // placeholder.
        private BotTurn TurnOf(string? executionId, string agentId)
        {
            executionId ??= "";
            if (!_turns.TryGetValue(executionId, out var turn))
                _turns[executionId] = turn = new BotTurn(Key, executionId, agentId, [], null, isLive: false, _owner._editInterval);
            return turn;
        }

        private (BotTurn, BotText)? TextOf(string? executionId, string messageId) =>
            _turns.GetValueOrDefault(executionId ?? "") is { } turn && turn.FindMessage(messageId) is { IsCompleted: false } text
                ? (turn, text)
                : null;

        private void Remember(BotTurn turn, BotText text)
        {
            _recent.AddLast((turn, text));
            while (_recent.Count > RecentTextCapacity)
                _recent.RemoveFirst();
        }

        private (BotTurn, BotText)? Recent(string messageId)
        {
            for (var node = _recent.Last; node is not null; node = node.Previous)
            {
                if (string.Equals(node.Value.Text.MessageId, messageId, StringComparison.Ordinal))
                    return node.Value;
            }
            return null;
        }

        private async Task SaveAsync(ThreadSetCursor cursor)
        {
            var state = new BotChannelState(
                [
                    .. _turns.Values.Select(static turn => new BotTurnState(
                        turn.ThreadExecutionId,
                        turn.AgentId,
                        turn.ReplyTarget,
                        turn.Placeholder,
                        turn.PlaceholderUsed,
                        turn.Messages.LastOrDefault(static message => !message.IsCompleted)?.Handle ?? turn.ResumedTextHandle))
                ],
                [.. _requests.Values]);
            try
            {
                await _owner.Runtime.ChannelStore.SetCheckpointAsync(
                        Key, new ChannelCheckpoint(cursor, state.HasOpenWork ? state.Serialize() : null), Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _owner._logger.LogWarning(ex, "Saving the checkpoint of conversation {Key} failed.", Key);
            }
        }

        private async Task WatchIdleAsync()
        {
            var idle = _owner._config.IdleTimeout;
            if (idle <= TimeSpan.Zero || idle == Timeout.InfiniteTimeSpan)
                return;
            var period = TimeSpan.FromTicks(Math.Clamp(idle.Ticks / 4, TimeSpan.FromMilliseconds(10).Ticks, TimeSpan.FromMinutes(1).Ticks));
            try
            {
                while (!_loop.IsCompleted)
                {
                    await Task.Delay(period, Token).ConfigureAwait(false);
                    var quiet = TimeSpan.FromMilliseconds(System.Environment.TickCount64 - Volatile.Read(ref _lastActivity));
                    if (quiet < idle || Volatile.Read(ref _sending) > 0 || Volatile.Read(ref _openWork) > 0 ||
                        FindAnyPending())
                        continue;
                    _closing = true;
                    _owner.Forget(this);
                    await Channel.CloseAsync("bot idle").ConfigureAwait(false);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                _owner._logger.LogWarning(ex, "Closing idle conversation {Key} failed.", Key);
            }
        }

        private bool FindAnyPending()
        {
            try
            {
                return Channel.GetPendingRequests().Count > 0;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }
}
