namespace HPD.Agent;

public sealed partial class AgentRuntime
{
    /// <summary>
    /// Writes <paramref name="text"/> to <paramref name="thread"/> as an assistant message, without a model call.
    /// It runs as its own execution on the thread and always waits behind any running turn
    /// (<see cref="AgentBusyBehavior.Queue"/>), whatever <see cref="AgentRunOptions.WhenBusy"/> says. The agent's
    /// input hooks see it; no turn hooks run. Observers get ordinary text events, and the model sees the message in
    /// history on the next turn. Returns when the message is committed. An input hook that cancels the input drops
    /// the message.
    /// </summary>
    /// <param name="thread">The thread to write to.</param>
    /// <param name="text">The text of the assistant message.</param>
    /// <param name="options">
    /// The execution's <see cref="AgentRunOptions.Labels"/> and <see cref="AgentRunOptions.EventRoot"/>; every event of
    /// it carries them.
    /// </param>
    /// <param name="agentId">The agent that writes the message. Null uses the default agent.</param>
    /// <param name="cancellationToken">Cancels waiting for the thread and writing.</param>
    /// <remarks>
    /// Inside an execution (a tool, or a hook of a running input) use <c>SayAsync</c> on the hook or function context
    /// instead: this method would wait for that execution to end.
    /// </remarks>
    /// <exception cref="SessionNotFoundException">The thread does not exist.</exception>
    /// <exception cref="NoDefaultAgentException">No agent was named and the runtime has no default agent.</exception>
    /// <exception cref="KeyNotFoundException">The runtime does not know <paramref name="agentId"/>.</exception>
    public async ValueTask SayAsync(
        ThreadKey thread,
        string text,
        AgentRunOptions? options = null,
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId, nameof(thread));
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId, nameof(thread));
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ThrowIfDisposed();
        _ = await RunAsync(
                new SayInputEvent
                {
                    Text = text,
                    SessionId = thread.SessionId,
                    ThreadId = thread.ThreadId,
                    AgentId = agentId
                },
                QueuedOptions(options),
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The caller's options for runtime-written work, which always waits behind the running turn.</summary>
    private static AgentRunOptions QueuedOptions(AgentRunOptions? options) =>
        (options ?? new AgentRunOptions()) with { WhenBusy = AgentBusyBehavior.Queue };
}

/// <summary>
/// Writes text to its thread as an assistant message, without a model call. Work, so it takes the thread lease and
/// runs as an execution; not submittable over hosted <c>/inputs</c>.
/// </summary>
internal sealed record SayInputEvent : AgentInputEvent
{
    public required string Text { get; init; }
}

internal sealed class SayInputHandler : IBuiltInInputHandler<SayInputEvent>
{
    public async ValueTask<AgentInputResult> HandleAsync(
        SayInputEvent input,
        AgentInputHandlingContext context,
        CancellationToken cancellationToken)
    {
        context.SaidOutput.Stage(input.Text);
        await AgentInputDispatcher.CommitSaidAsync(input, context, cancellationToken).ConfigureAwait(false);
        return AgentInputResults.Completed(input);
    }
}
