using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace HPD.Agent;

/// <summary>
/// A reply prepared ahead of its turn (decision D20 (b)): the model's first response to an input that has not been sent,
/// streamed into a buffer and held. It writes nothing: no message, no event, no usage record, no tool call is run. The
/// turn that later runs the same input on the same thread takes it at its first model call: when the request the turn
/// would send is the one the speculation sent (the input's text compared normalized, everything else exactly), the turn
/// reads the held response instead of calling the model, and from there it is an ordinary turn (tools, approvals and
/// history as usual); otherwise the speculation is dropped and the turn calls the model.
/// </summary>
internal sealed class ReplySpeculation
{
    private readonly object _gate = new();
    private readonly List<ChatResponseUpdate> _updates = [];
    private readonly CancellationTokenSource _run = new();
    private readonly TaskCompletionSource<Channels.ChannelReplyPreparationOutcome> _outcome =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _failure;
    private bool _complete;
    private int _state; // 0 held, 1 taken
    private ITimer? _withdraw;

    internal ReplySpeculation(
        ThreadKey thread,
        ChatMessage input,
        IReadOnlyList<ChatMessage> messages,
        ChatOptions options,
        ProviderClientExecutionIdentity? identity)
    {
        Thread = thread;
        Input = input;
        MessageId = input.MessageId ?? throw new ArgumentException("A prepared reply's input needs a message id.", nameof(input));
        Messages = messages;
        Options = options;
        Identity = identity;
    }

    public ThreadKey Thread { get; }

    public ChatMessage Input { get; }

    public string MessageId { get; }

    /// <summary>The messages the speculation sent, as the model saw them.</summary>
    public IReadOnlyList<ChatMessage> Messages { get; }

    /// <summary>The options the speculation sent, before the call configured them.</summary>
    public ChatOptions Options { get; }

    public ProviderClientExecutionIdentity? Identity { get; }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    public Task<Channels.ChannelReplyPreparationOutcome> Outcome => _outcome.Task;

    internal CancellationToken Token => _run.Token;

    /// <summary>Withdraws the speculation unless a turn took it within <paramref name="after"/>.</summary>
    internal void WithdrawAfter(TimeSpan after, TimeProvider time, Action<ReplySpeculation> withdraw)
    {
        if (after <= TimeSpan.Zero || after == Timeout.InfiniteTimeSpan)
            return;
        _withdraw = time.CreateTimer(_ => withdraw(this), null, after, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Reads the model's stream into the buffer, until it ends or the speculation is dropped.</summary>
    internal async Task FillAsync(IAsyncEnumerable<ChatResponseUpdate> stream, Func<ValueTask> release)
    {
        try
        {
            await foreach (var update in stream.WithCancellation(_run.Token).ConfigureAwait(false))
            {
                lock (_gate)
                    _updates.Add(update);
                Signal();
            }
        }
        catch (Exception exception)
        {
            lock (_gate)
                _failure = exception;
            // A speculation that failed before a turn took it is of no use; the turn calls the model itself.
            if (Volatile.Read(ref _state) == 0)
                _outcome.TrySetResult(Channels.ChannelReplyPreparationOutcome.Failed);
        }
        finally
        {
            lock (_gate)
                _complete = true;
            Signal();
            try
            {
                await release().ConfigureAwait(false);
            }
            catch
            {
                // The client lease ends with the speculation.
            }
        }
    }

    /// <summary>Takes it for the turn; false when it was already taken, withdrawn or failed.</summary>
    internal bool TryTake()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) != 0 || _outcome.Task.IsCompleted)
            return false;
        _withdraw?.Dispose();
        return true;
    }

    /// <summary>Withdraws it unless a turn took it.</summary>
    internal void TryWithdraw()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
            Drop(Channels.ChannelReplyPreparationOutcome.Withdrawn);
    }

    /// <summary>The turn adopted it: <see cref="ReadAsync"/> gives its response.</summary>
    internal void Adopt() => _outcome.TrySetResult(Channels.ChannelReplyPreparationOutcome.Adopted);

    /// <summary>Drops it: the model call stops, and nothing it produced is used.</summary>
    internal void Drop(Channels.ChannelReplyPreparationOutcome outcome)
    {
        _withdraw?.Dispose();
        Interlocked.Exchange(ref _state, 1);
        _outcome.TrySetResult(outcome);
        try
        {
            _run.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>The held response from its start, then live as it continues. Ending the read stops the model call.</summary>
    internal async IAsyncEnumerable<Middleware.AgentModelUpdate> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var stop = cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), _run);
        try
        {
            var next = 0;
            while (true)
            {
                ChatResponseUpdate? update = null;
                Task wait;
                Exception? failure;
                bool complete;
                lock (_gate)
                {
                    wait = _changed.Task;
                    if (next < _updates.Count)
                        update = _updates[next++];
                    failure = _failure;
                    complete = _complete;
                }
                if (update is not null)
                {
                    yield return new Middleware.AgentChatModelUpdate(update);
                    continue;
                }
                if (complete)
                {
                    if (failure is not null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                    yield break;
                }
                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // A cancelled wait can end the read, and with it the registration above, before that has run.
            _run.Cancel();
        }
    }

    private void Signal()
    {
        TaskCompletionSource changed;
        lock (_gate)
        {
            changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }
}

/// <summary>The runtime's prepared replies, at most one per thread.</summary>
internal sealed class ReplySpeculations
{
    private readonly ConcurrentDictionary<ThreadKey, ReplySpeculation> _held = new();
    private readonly ILogger? _logger;

    internal ReplySpeculations(ILogger? logger) => _logger = logger;

    /// <summary>Holds <paramref name="speculation"/> for its thread; one already held there is withdrawn.</summary>
    internal void Hold(ReplySpeculation speculation)
    {
        ReplySpeculation? replaced = null;
        _held.AddOrUpdate(
            speculation.Thread,
            speculation,
            (_, existing) =>
            {
                replaced = existing;
                return speculation;
            });
        replaced?.TryWithdraw();
    }

    /// <summary>Withdraws <paramref name="speculation"/> if no turn took it.</summary>
    internal void Withdraw(ReplySpeculation speculation)
    {
        _held.TryRemove(new KeyValuePair<ThreadKey, ReplySpeculation>(speculation.Thread, speculation));
        speculation.TryWithdraw();
    }

    /// <summary>
    /// At a turn's first model call: the speculation held for the turn's input on <paramref name="thread"/>, adopted when
    /// <paramref name="request"/> is the request it sent, or dropped. Null when none is held for this input, or it was not
    /// the same request; the turn then calls the model.
    /// </summary>
    internal ReplySpeculation? TakeFor(
        ThreadKey thread,
        IReadOnlyList<ChatMessage> newInput,
        Middleware.AgentModelTurnRequest request,
        ProviderClientExecutionIdentity? identity)
    {
        if (!_held.TryGetValue(thread, out var speculation) ||
            !newInput.Any(message => string.Equals(message.MessageId, speculation.MessageId, StringComparison.Ordinal)))
            return null;
        _held.TryRemove(new KeyValuePair<ThreadKey, ReplySpeculation>(thread, speculation));
        if (!speculation.TryTake())
            return null;
        string? difference;
        try
        {
            difference = ReplySpeculationMatch.Difference(speculation, request, identity);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A request that cannot be compared is not the same request: the turn calls the model.
            difference = "comparison failed: " + exception.Message;
        }
        if (difference is not null)
        {
            _logger?.LogDebug(
                "Prepared reply for message {MessageId} on {Thread} dropped: the turn's request differs ({Difference}).",
                speculation.MessageId, thread, difference);
            speculation.Drop(Channels.ChannelReplyPreparationOutcome.Discarded);
            return null;
        }
        _logger?.LogDebug(
            "Prepared reply for message {MessageId} on {Thread} adopted, {Lead} ms after it started.",
            speculation.MessageId, thread, (DateTimeOffset.UtcNow - speculation.StartedAt).TotalMilliseconds);
        speculation.Adopt();
        return speculation;
    }
}

/// <summary>
/// Whether a turn's model request is the one a speculation sent. The turn's own input is compared by its text normalized
/// (case, punctuation and spacing ignored, as pipecat's <c>NormalizedMatch</c> and LiveKit's
/// <c>_transcripts_equivalent</c> do: speech-to-text formats a committed transcript differently from an interim one);
/// everything else exactly: the other messages, the instructions, the tools and their schemas (in any order), the other options, and the
/// chat client.
/// </summary>
internal static class ReplySpeculationMatch
{
    /// <summary>Null when the requests match; otherwise what differs, for the debug trace.</summary>
    internal static string? Difference(
        ReplySpeculation speculation,
        Middleware.AgentModelTurnRequest request,
        ProviderClientExecutionIdentity? identity)
    {
        if (request.Transport is not Middleware.AgentModelTransport.Chat)
            return "transport";
        if (!Equals(speculation.Identity, identity))
            return "chat client";
        if (speculation.Messages.Count != request.Messages.Count)
            return "message count";
        for (var i = 0; i < request.Messages.Count; i++)
        {
            var mine = speculation.Messages[i];
            var theirs = request.Messages[i];
            var isInput = string.Equals(theirs.MessageId, speculation.MessageId, StringComparison.Ordinal);
            if (!SameMessage(mine, theirs, normalizeText: isInput))
                return isInput ? "input text" : $"message {i}";
        }
        return OptionsDifference(speculation.Options, request.Options);
    }

    /// <summary>Lower case, letters, digits and single spaces only.</summary>
    internal static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text.Normalize(NormalizationForm.FormC))
        {
            if (char.IsLetterOrDigit(c))
            {
                if (space && builder.Length > 0)
                    builder.Append(' ');
                space = false;
                builder.Append(char.ToLowerInvariant(c));
            }
            else if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c))
            {
                space = true;
            }
        }
        return builder.ToString();
    }

    private static bool SameMessage(ChatMessage a, ChatMessage b, bool normalizeText)
    {
        if (a.Role != b.Role || !string.Equals(a.AuthorName, b.AuthorName, StringComparison.Ordinal) ||
            !string.Equals(a.MessageId, b.MessageId, StringComparison.Ordinal))
            return false;
        if (normalizeText)
        {
            if (!string.Equals(Normalize(a.Text), Normalize(b.Text), StringComparison.Ordinal))
                return false;
            var otherA = a.Contents.Where(static c => c is not TextContent).ToList();
            var otherB = b.Contents.Where(static c => c is not TextContent).ToList();
            return otherA.Count == otherB.Count && otherA.Zip(otherB).All(pair => SameContent(pair.First, pair.Second));
        }
        return a.Contents.Count == b.Contents.Count && a.Contents.Zip(b.Contents).All(pair => SameContent(pair.First, pair.Second));
    }

    private static bool SameContent(AIContent a, AIContent b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a.GetType() != b.GetType())
            return false;
        return (a, b) switch
        {
            (TextContent x, TextContent y) => string.Equals(x.Text, y.Text, StringComparison.Ordinal),
            (TextReasoningContent x, TextReasoningContent y) => string.Equals(x.Text, y.Text, StringComparison.Ordinal) &&
                string.Equals(x.ProtectedData, y.ProtectedData, StringComparison.Ordinal),
            (FunctionCallContent x, FunctionCallContent y) => x.CallId == y.CallId && x.Name == y.Name &&
                FunctionCallArgumentSerializer.Serialize(x) == FunctionCallArgumentSerializer.Serialize(y),
            (FunctionResultContent x, FunctionResultContent y) => x.CallId == y.CallId &&
                string.Equals(x.Result?.ToString(), y.Result?.ToString(), StringComparison.Ordinal),
            (DataContent x, DataContent y) => x.MediaType == y.MediaType && x.Data.Span.SequenceEqual(y.Data.Span),
            (UriContent x, UriContent y) => x.Uri == y.Uri && x.MediaType == y.MediaType,
            _ => false
        };
    }

    private static string? OptionsDifference(ChatOptions a, ChatOptions b)
    {
        if (!string.Equals(a.Instructions, b.Instructions, StringComparison.Ordinal))
            return "instructions";
        if (a.ModelId != b.ModelId || a.Temperature != b.Temperature || a.TopP != b.TopP || a.TopK != b.TopK ||
            a.MaxOutputTokens != b.MaxOutputTokens || a.FrequencyPenalty != b.FrequencyPenalty ||
            a.PresencePenalty != b.PresencePenalty || a.Seed != b.Seed || a.AllowMultipleToolCalls != b.AllowMultipleToolCalls ||
            a.ConversationId != b.ConversationId ||
            !(a.StopSequences ?? []).SequenceEqual(b.StopSequences ?? []) ||
            (a.RawRepresentationFactory is null) != (b.RawRepresentationFactory is null))
            return "options";
        if (ToolMode(a.ToolMode) != ToolMode(b.ToolMode))
            return "tool mode";
        if (a.ResponseFormat?.GetType() != b.ResponseFormat?.GetType() ||
            Raw((a.ResponseFormat as ChatResponseFormatJson)?.Schema) != Raw((b.ResponseFormat as ChatResponseFormatJson)?.Schema))
            return "response format";
        if (!SameProperties(a.AdditionalProperties, b.AdditionalProperties))
            return "additional properties";
        var toolsA = a.Tools ?? [];
        var toolsB = b.Tools ?? [];
        // The same tools, in any order: the turn's middleware may list them in another order than the speculation did.
        if (toolsA.Count != toolsB.Count ||
            !toolsA.Select(Tool).Order(StringComparer.Ordinal).SequenceEqual(toolsB.Select(Tool).Order(StringComparer.Ordinal), StringComparer.Ordinal))
            return "tools";
        return null;
    }

    private static string? ToolMode(ChatToolMode? mode) => mode switch
    {
        null => null,
        RequiredChatToolMode required => "required:" + required.RequiredFunctionName,
        _ => mode.GetType().Name
    };

    private static string Tool(AITool tool) => tool is AIFunctionDeclaration function
        ? $"{tool.GetType().Name}|{function.Name}|{function.Description}|{Raw(function.JsonSchema)}"
        : $"{tool.GetType().Name}|{tool.Name}|{tool.Description}";

    // A schema's text; a default (undefined) element has none.
    private static string? Raw(System.Text.Json.JsonElement? element) =>
        element is { ValueKind: not System.Text.Json.JsonValueKind.Undefined } defined ? defined.GetRawText() : null;

    private static bool SameProperties(AdditionalPropertiesDictionary? a, AdditionalPropertiesDictionary? b)
    {
        if ((a?.Count ?? 0) != (b?.Count ?? 0))
            return false;
        if (a is null || b is null)
            return true;
        foreach (var (key, value) in a)
        {
            if (!b.TryGetValue(key, out var other) || !string.Equals(value?.ToString(), other?.ToString(), StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
