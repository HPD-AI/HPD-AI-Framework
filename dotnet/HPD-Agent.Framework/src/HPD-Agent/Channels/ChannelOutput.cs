namespace HPD.Agent.Channels;

/// <summary>
/// One thing a channel's reader gets: a projection of an event in the channel's scope. Nothing is filtered, so an
/// event without a case of its own arrives as <see cref="Other"/>. Turn, text and replacement cases come only from
/// the channel's conversation turns; requests come from anywhere in its scope.
/// </summary>
/// <param name="Source">The event and its route.</param>
public abstract record ChannelOutput(AgentEventDelivery Source)
{
    /// <summary>True when the event arrived live; false when it was read back from history.</summary>
    public bool IsLive { get; init; }

    /// <summary>
    /// Where to resume: reading from it reads what follows this output. Inside a message it stays before the
    /// message's start, so resuming there reads that message again whole, from <see cref="TextStarted"/>.
    /// </summary>
    public ThreadSetCursor Cursor { get; init; } = ThreadSetCursor.Start;

    /// <summary>A conversation turn started.</summary>
    /// <param name="Source">The event and its route.</param>
    /// <param name="AgentId">The agent that answers.</param>
    /// <param name="Inputs">The inputs the turn answers, with their senders.</param>
    public sealed record TurnStarted(AgentEventDelivery Source, string AgentId, IReadOnlyList<AgentTurnInput> Inputs)
        : ChannelOutput(Source);

    /// <summary>An assistant message of a conversation turn started.</summary>
    /// <param name="Source">The event and its route.</param>
    /// <param name="MessageId">The message.</param>
    /// <param name="AgentId">The agent that writes it.</param>
    public sealed record TextStarted(AgentEventDelivery Source, string MessageId, string AgentId) : ChannelOutput(Source);

    /// <summary>More text of a started message, delivered once: live chunks, or the stored text on replay.</summary>
    /// <param name="Source">The event and its route.</param>
    /// <param name="MessageId">The message.</param>
    /// <param name="Text">The text added.</param>
    public sealed record TextDelta(AgentEventDelivery Source, string MessageId, string Text) : ChannelOutput(Source);

    /// <summary>A message finished, with its whole text. A cursor never lands inside a message.</summary>
    /// <param name="Source">The event and its route.</param>
    /// <param name="MessageId">The message.</param>
    /// <param name="Text">The message's whole text.</param>
    public sealed record TextCompleted(AgentEventDelivery Source, string MessageId, string Text) : ChannelOutput(Source);

    /// <summary>An assistant message of a conversation turn was replaced, such as by the text a caller heard.</summary>
    /// <param name="Source">The event and its route.</param>
    /// <param name="MessageId">The message.</param>
    /// <param name="Text">The replacement's text.</param>
    public sealed record TextReplaced(AgentEventDelivery Source, string MessageId, string Text) : ChannelOutput(Source);

    /// <summary>A request opened anywhere in the channel's scope, inner threads included.</summary>
    /// <param name="Source">The event and its route.</param>
    /// <param name="RequestId">The request; answer it with <see cref="AgentChannel.RespondAsync"/>.</param>
    /// <param name="Prompt">What to show and how to answer, from the registered prompters; null when none knows the request.</param>
    public sealed record Request(AgentEventDelivery Source, string RequestId, ChannelRequestPrompt? Prompt)
        : ChannelOutput(Source);

    /// <summary>A request in the channel's scope closed, here or elsewhere.</summary>
    /// <param name="Source">The event and its route.</param>
    /// <param name="RequestId">The request.</param>
    /// <param name="Reason">Why it closed.</param>
    /// <param name="ResponderId">Who answered it, when it was answered and the responder is known.</param>
    public sealed record RequestClosed(
        AgentEventDelivery Source,
        string RequestId,
        RequestClosedReason Reason,
        string? ResponderId) : ChannelOutput(Source);

    /// <summary>A conversation turn ended without failing.</summary>
    /// <param name="Source">The event and its route.</param>
    /// <param name="Outcome"><see cref="ThreadExecutionOutcome.Succeeded"/> or <see cref="ThreadExecutionOutcome.Cancelled"/>.</param>
    public sealed record TurnFinished(AgentEventDelivery Source, ThreadExecutionOutcome Outcome) : ChannelOutput(Source);

    /// <summary>A conversation turn failed.</summary>
    /// <param name="Source">The event and its route.</param>
    /// <param name="SafeCode">The error's type, safe to show; never the error's message.</param>
    public sealed record TurnFailed(AgentEventDelivery Source, string SafeCode) : ChannelOutput(Source);

    /// <summary>Any other event, and every turn and text event of an inner thread, such as a subagent's.</summary>
    /// <param name="Source">The event and its route.</param>
    public sealed record Other(AgentEventDelivery Source) : ChannelOutput(Source);
}

/// <summary>Why a request closed.</summary>
public enum RequestClosedReason
{
    /// <summary>A response was accepted.</summary>
    Answered,

    /// <summary>Its deadline passed.</summary>
    Expired,

    /// <summary>Cancellation ended it.</summary>
    Cancelled,

    /// <summary>The execution that owned it ended or was lost, such as in a crash.</summary>
    Abandoned
}
