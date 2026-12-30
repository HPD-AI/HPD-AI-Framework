using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace HPD.Agent;

public sealed partial class AgentRuntime
{
    /// <summary>
    /// Writes <paramref name="message"/> to <paramref name="thread"/> as a user message, without a model call. Use it for
    /// something the user said that nobody is to answer, such as the last words of a call that was hung up. Observers
    /// get an ordinary user message event, and the model sees the message in history on the next turn.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It runs as its own execution on the thread and always waits behind any running turn
    /// (<see cref="AgentBusyBehavior.Queue"/>), whatever <see cref="AgentRunOptions.WhenBusy"/> says. The agent's
    /// input hooks see it as an <see cref="AppendUserMessageInputEvent"/>, and a hook that cancels the input drops the
    /// message; no turn hooks run. <see cref="PIIMiddleware"/> handles it. A filter of your own that checks or changes what
    /// users say in a turn hook, or that is set for one run or one harness only, does not see it: handle this input in
    /// <see cref="IAgentMiddleware.BeforeInputAsync"/> too.
    /// </para>
    /// <para>
    /// A <c>MessageId</c> makes a repeat safe: when the thread already has a message with that ID, nothing is written and
    /// the first message stays, even if the text differs. Without one the message gets a new ID, and a repeat is written
    /// again.
    /// </para>
    /// <para>
    /// Do not await it inside an execution on the same thread (a tool, or a hook of a running input): it would wait for
    /// that execution to end.
    /// </para>
    /// </remarks>
    /// <param name="thread">The thread to write to.</param>
    /// <param name="message">The message. Its role must be <see cref="ChatRole.User"/>, and it needs content.</param>
    /// <param name="options">
    /// The execution's <see cref="AgentRunOptions.Labels"/> and <see cref="AgentRunOptions.EventRoot"/>; every event of
    /// it carries them.
    /// </param>
    /// <param name="agentId">The agent whose input hooks see the message. Null uses the default agent.</param>
    /// <param name="cancellationToken">
    /// Stops waiting. The message is not withdrawn: it is still written when the thread is free, unless the runtime is
    /// disposed first, which is logged.
    /// </param>
    /// <returns>Completes when the message is committed, already there, or dropped by a hook.</returns>
    /// <exception cref="ArgumentException">The message is not a user message, or is empty.</exception>
    /// <exception cref="SessionNotFoundException">The thread does not exist.</exception>
    /// <exception cref="NoDefaultAgentException">No agent was named and the runtime has no default agent.</exception>
    /// <exception cref="KeyNotFoundException">The runtime does not know <paramref name="agentId"/>.</exception>
    public ValueTask AppendUserMessageAsync(
        ThreadKey thread,
        ChatMessage message,
        AgentRunOptions? options = null,
        string? agentId = null,
        CancellationToken cancellationToken = default) =>
        AppendUserMessageAsync(thread, message, clientInputId: null, options, agentId, cancellationToken);

    internal async ValueTask AppendUserMessageAsync(
        ThreadKey thread,
        ChatMessage message,
        string? clientInputId,
        AgentRunOptions? options,
        string? agentId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId, nameof(thread));
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId, nameof(thread));
        AppendUserMessageInputHandler.Check(message, nameof(message));
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var writing = WriteAsync();
        try
        {
            await writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!writing.IsCompleted)
        {
            _ = writing.ContinueWith(
                lost => _logger?.LogWarning(
                    lost.Exception?.GetBaseException(),
                    "User message {MessageId} was not written to thread {ThreadId} of session {SessionId}.",
                    message.MessageId, thread.ThreadId, thread.SessionId),
                CancellationToken.None, TaskContinuationOptions.NotOnRanToCompletion, TaskScheduler.Default);
            throw;
        }

        async Task WriteAsync() => _ = await RunAsync(
                new AppendUserMessageInputEvent
                {
                    Message = message,
                    ClientInputId = clientInputId,
                    SessionId = thread.SessionId,
                    ThreadId = thread.ThreadId,
                    AgentId = agentId
                },
                QueuedOptions(options),
                CancellationToken.None)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Writes a user message to its thread without a model call: what the input hooks see of
/// <see cref="AgentRuntime.AppendUserMessageAsync(ThreadKey, ChatMessage, AgentRunOptions?, string?, CancellationToken)"/>.
/// Work, so it takes the thread lease and runs as an execution; clients cannot submit it over hosted <c>/inputs</c>.
/// </summary>
public sealed record AppendUserMessageInputEvent : AgentInputEvent
{
    /// <summary>The user message to write. A hook changes it by replacing the input with another one of this type.</summary>
    public required ChatMessage Message { get; init; }
}

internal sealed class AppendUserMessageInputHandler : IBuiltInInputHandler<AppendUserMessageInputEvent>
{
    public async ValueTask<AgentInputResult> HandleAsync(
        AppendUserMessageInputEvent input,
        AgentInputHandlingContext context,
        CancellationToken cancellationToken)
    {
        // A hook may have replaced it.
        Check(input.Message, nameof(input));
        await context.AppendUserMessageAsync(input, cancellationToken).ConfigureAwait(false);
        return AgentInputResults.Completed(input);
    }

    internal static void Check(ChatMessage message, string name)
    {
        ArgumentNullException.ThrowIfNull(message, name);
        if (message.Role != ChatRole.User)
            throw new ArgumentException(
                $"Only a user message is appended, not one of role '{message.Role}'. Use SayAsync for an assistant message.", name);
        if (message.Contents.All(static content => content is TextContent { Text: var text } && string.IsNullOrWhiteSpace(text)))
            throw new ArgumentException("The user message is empty. Give it text or other content.", name);
    }
}
