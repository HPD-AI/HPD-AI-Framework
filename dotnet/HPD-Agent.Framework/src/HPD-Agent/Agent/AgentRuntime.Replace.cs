using Microsoft.Extensions.AI;

namespace HPD.Agent;

public sealed partial class AgentRuntime
{
    /// <summary>
    /// Replaces the message <paramref name="messageId"/> of <paramref name="thread"/> with
    /// <paramref name="replacement"/>, which keeps <paramref name="messageId"/> as its ID. Use it to correct a message
    /// already written, such as the part of a spoken reply the caller actually heard. The model sees the replacement
    /// in history on the next turn, and observers get a <see cref="ThreadMessageReplacedEvent"/>.
    /// </summary>
    /// <remarks>
    /// It runs as its own execution on the thread and always waits behind any running turn
    /// (<see cref="AgentBusyBehavior.Queue"/>), whatever <see cref="AgentRunOptions.WhenBusy"/> says. The agent's
    /// input hooks see it; no turn hooks run, and no model is called. Returns when the replacement is committed.
    /// The replacement is the whole message: copy from the original whatever it keeps, such as its role.
    /// </remarks>
    /// <param name="thread">The thread that holds the message.</param>
    /// <param name="messageId">The ID of the message to replace.</param>
    /// <param name="replacement">The new message. Leave its <c>MessageId</c> empty, or set it to <paramref name="messageId"/>.</param>
    /// <param name="reason">Why the message was replaced, such as <c>heard</c>; recorded on the event.</param>
    /// <param name="options">
    /// The execution's <see cref="AgentRunOptions.Labels"/> and <see cref="AgentRunOptions.EventRoot"/>; every event of
    /// it carries them.
    /// </param>
    /// <param name="agentId">The agent whose input hooks see the replacement. Null uses the default agent.</param>
    /// <param name="cancellationToken">Cancels waiting for the thread and writing.</param>
    /// <exception cref="SessionNotFoundException">The thread does not exist.</exception>
    /// <exception cref="ThreadMessageNotFoundException">The thread has no message <paramref name="messageId"/>.</exception>
    /// <exception cref="NoDefaultAgentException">No agent was named and the runtime has no default agent.</exception>
    /// <exception cref="KeyNotFoundException">The runtime does not know <paramref name="agentId"/>.</exception>
    public async ValueTask ReplaceMessageAsync(
        ThreadKey thread,
        string messageId,
        ChatMessage replacement,
        string reason,
        AgentRunOptions? options = null,
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId, nameof(thread));
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId, nameof(thread));
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(replacement);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (replacement.MessageId is { Length: > 0 } replacementId &&
            !string.Equals(replacementId, messageId, StringComparison.Ordinal))
            throw new ArgumentException(
                $"The replacement keeps the ID of the message it replaces. Leave its MessageId empty or set it to '{messageId}'.",
                nameof(replacement));
        ThrowIfDisposed();
        _ = await RunAsync(
                new ReplaceMessageInputEvent
                {
                    MessageId = messageId,
                    Replacement = replacement,
                    Reason = reason,
                    SessionId = thread.SessionId,
                    ThreadId = thread.ThreadId,
                    AgentId = agentId
                },
                QueuedOptions(options),
                cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Replaces a committed message of its thread. Work, so it takes the thread lease and runs as an execution; not
/// submittable over hosted <c>/inputs</c>.
/// </summary>
internal sealed record ReplaceMessageInputEvent : AgentInputEvent
{
    public required string MessageId { get; init; }
    public required ChatMessage Replacement { get; init; }
    public required string Reason { get; init; }
}

internal sealed class ReplaceMessageInputHandler : IBuiltInInputHandler<ReplaceMessageInputEvent>
{
    public async ValueTask<AgentInputResult> HandleAsync(
        ReplaceMessageInputEvent input,
        AgentInputHandlingContext context,
        CancellationToken cancellationToken)
    {
        await context.ReplaceMessageAsync(input, cancellationToken).ConfigureAwait(false);
        return AgentInputResults.Completed(input);
    }
}
