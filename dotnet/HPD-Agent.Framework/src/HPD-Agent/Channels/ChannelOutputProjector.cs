using System.Text;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Channels;

/// <summary>
/// Turns one observation's deliveries into a channel's outputs, in order. One projector serves one read.
/// </summary>
/// <remarks>
/// <para>A conversation turn is one the channel answers. In session scope it ran on a root thread and its events
/// carry the channel's <see cref="ChannelLabels.Key"/>; in thread scope it ran on the attached thread. Turn, text and
/// replacement events of any other turn arrive as <see cref="ChannelOutput.Other"/>.</para>
/// <para>A cursor never lands inside a message. While a message is open, every output's cursor holds that message's
/// thread where it was before the message started, so reading after any cursor reads each message whole. Its
/// <see cref="ChannelOutput.TextCompleted"/> carries the cursor after its end.</para>
/// </remarks>
internal sealed class ChannelOutputProjector
{
    private readonly AgentChannels _channels;
    private readonly ISessionStore _store;
    private readonly string _key;
    private readonly ThreadKey? _attached;

    // Assistant messages of conversation turns that have started and not ended, with their text so far.
    private readonly Dictionary<(ThreadKey Thread, string MessageId), OpenText> _texts = [];

    // Every open text or reasoning message, with its thread's position before it started.
    private readonly Dictionary<(ThreadKey Thread, string MessageId, bool Reasoning), OpenMessage> _messages = [];

    // The agent of each conversation turn seen or looked up.
    private readonly Dictionary<string, string> _agents = new(StringComparer.Ordinal);

    internal ChannelOutputProjector(AgentChannels channels, ISessionStore store, ChannelKey key, ChannelScope scope)
    {
        _channels = channels;
        _store = store;
        _key = key.ToString();
        _attached = scope is ChannelScope.Thread thread ? thread.Key : null;
    }

    /// <summary>The output for one delivery, with its live flag and a cursor outside every open message.</summary>
    internal async ValueTask<ChannelOutput> ProjectAsync(ThreadSetDelivery delivery, CancellationToken cancellationToken)
    {
        Track(delivery);
        var output = await MapAsync(delivery.Delivery, cancellationToken).ConfigureAwait(false);
        return output with { IsLive = delivery.IsLive, Cursor = Hold(delivery.Cursor) };
    }

    /// <summary><paramref name="cursor"/> with each thread that has an open message moved back to before it.</summary>
    internal ThreadSetCursor Hold(ThreadSetCursor cursor)
    {
        foreach (var ((thread, _, _), message) in _messages)
        {
            if (message.Before.SequenceNumber < cursor[thread].SequenceNumber)
                cursor = cursor.With(thread, message.Before);
        }
        return cursor;
    }

    private async ValueTask<ChannelOutput> MapAsync(AgentEventDelivery source, CancellationToken cancellationToken)
    {
        var evt = source.Event;
        var thread = source.Route.Origin;
        switch (evt)
        {
            case ThreadExecutionStartedEvent started when IsConversation(source):
                _agents[started.ThreadExecutionId] = started.AgentId;
                return new ChannelOutput.TurnStarted(source, started.AgentId, started.Inputs);

            case TextMessageStartEvent start
                when start.Role == ChatRole.Assistant.Value &&
                     start.Visibility == AgentMessageVisibility.Transcript &&
                     ExecutionOf(source) is { } executionId &&
                     IsConversation(source):
                var agentId = await AgentOfAsync(thread, executionId, cancellationToken).ConfigureAwait(false);
                if (agentId is null)
                    return new ChannelOutput.Other(source);
                _texts[(thread, start.MessageId)] = new OpenText(executionId);
                return new ChannelOutput.TextStarted(source, start.MessageId, agentId);

            case TextDeltaEvent delta when _texts.TryGetValue((thread, delta.MessageId), out var text):
                text.Text.Append(delta.Text);
                return new ChannelOutput.TextDelta(source, delta.MessageId, delta.Text);

            case TextMessageEndEvent end when _texts.Remove((thread, end.MessageId), out var text):
                return new ChannelOutput.TextCompleted(source, end.MessageId, text.Text.ToString());

            case ThreadMessageReplacedEvent replaced
                when replaced.Replacement.Role == ChatRole.Assistant && IsConversation(source):
                return new ChannelOutput.TextReplaced(source, replaced.MessageId, replaced.Replacement.Text);

            case ThreadExecutionFinishedEvent finished when IsConversation(source):
                EndExecution(finished.ThreadExecutionId);
                return finished.Outcome == ThreadExecutionOutcome.Failed
                    ? new ChannelOutput.TurnFailed(source, finished.Error!.Type)
                    : new ChannelOutput.TurnFinished(source, finished.Outcome);

            case IAgentRequestEvent request:
                return new ChannelOutput.Request(source, request.RequestId, _channels.CreatePrompt(request));

            case IAgentResponseEvent response:
                return new ChannelOutput.RequestClosed(
                    source, response.RequestId, RequestClosedReason.Answered, ChannelResponder.Of(evt));

            case AgentRequestTerminatedEvent terminated:
                return new ChannelOutput.RequestClosed(source, terminated.RequestId, Reason(terminated.TerminalKind), null);

            case ThreadExecutionFinishedEvent finished:
                EndExecution(finished.ThreadExecutionId);
                return new ChannelOutput.Other(source);

            default:
                return new ChannelOutput.Other(source);
        }
    }

    private bool IsConversation(AgentEventDelivery source) => _attached is { } attached
        ? source.Route.Origin == attached
        : source.Route.Path.Count == 1 &&
          source.Event.Labels?.TryGetValue(ChannelLabels.Key, out var key) == true &&
          string.Equals(key, _key, StringComparison.Ordinal);

    private static string? ExecutionOf(AgentEventDelivery source) =>
        source.Event.ThreadExecutionId ?? source.Route.ThreadExecutionId;

    // Opens and closes the messages that hold the cursor back.
    private void Track(ThreadSetDelivery delivery)
    {
        var thread = delivery.Delivery.Route.Origin;
        switch (delivery.Delivery.Event)
        {
            case TextMessageStartEvent start:
                Open((thread, start.MessageId, false), delivery);
                break;
            case ReasoningMessageStartEvent start:
                Open((thread, start.MessageId, true), delivery);
                break;
            case TextMessageEndEvent end:
                _messages.Remove((thread, end.MessageId, false));
                break;
            case ReasoningMessageEndEvent end:
                _messages.Remove((thread, end.MessageId, true));
                break;
        }
    }

    private void Open((ThreadKey Thread, string MessageId, bool Reasoning) message, ThreadSetDelivery delivery)
    {
        // A committed start sits right after the position before it; an uncommitted one leaves its thread where it was.
        var sequence = delivery.Delivery.Event.ThreadSequenceNumber;
        var before = sequence > 0 ? new ThreadJournalCursor(sequence - 1) : delivery.Cursor[message.Thread];
        _messages[message] = new OpenMessage(before, ExecutionOf(delivery.Delivery));
    }

    // A turn's end closes whatever it left open, so a message that never ended does not hold the cursor forever.
    private void EndExecution(string executionId)
    {
        foreach (var key in _texts.Where(pair => pair.Value.ExecutionId == executionId).Select(pair => pair.Key).ToList())
            _texts.Remove(key);
        foreach (var key in _messages.Where(pair => pair.Value.ExecutionId == executionId).Select(pair => pair.Key).ToList())
            _messages.Remove(key);
    }

    /// <summary>
    /// The agent of a conversation turn. A read that starts inside the turn has not seen its start, so the start is
    /// read from the thread's journal.
    /// </summary>
    private async ValueTask<string?> AgentOfAsync(ThreadKey thread, string executionId, CancellationToken cancellationToken)
    {
        if (_agents.TryGetValue(executionId, out var known))
            return known;
        await foreach (var batch in _store.ReadThreadEventsAsync(
                           thread, new ThreadEventReadRequest(ThreadJournalCursor.Start), cancellationToken)
                           .ConfigureAwait(false))
        {
            foreach (var evt in batch.Events)
            {
                if (evt is ThreadExecutionStartedEvent started &&
                    string.Equals(started.ThreadExecutionId, executionId, StringComparison.Ordinal))
                {
                    _agents[executionId] = started.AgentId;
                    return started.AgentId;
                }
            }
        }
        return null;
    }

    private static RequestClosedReason Reason(AgentRequestTerminalKind kind) => kind switch
    {
        AgentRequestTerminalKind.Expired => RequestClosedReason.Expired,
        AgentRequestTerminalKind.Cancelled => RequestClosedReason.Cancelled,
        AgentRequestTerminalKind.Abandoned => RequestClosedReason.Abandoned,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown request terminal kind.")
    };

    private sealed class OpenText(string executionId)
    {
        public string ExecutionId { get; } = executionId;

        public StringBuilder Text { get; } = new();
    }

    private sealed record OpenMessage(ThreadJournalCursor Before, string? ExecutionId);
}
