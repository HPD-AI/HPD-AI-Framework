namespace HPD.Agent;

public sealed partial class AgentRuntime
{
    /// <summary>
    /// Writes <paramref name="text"/> to <paramref name="thread"/> as an assistant message, without a model call.
    /// It runs as its own execution on the thread, on the default agent, and waits behind any running turn
    /// (<see cref="AgentBusyBehavior.Queue"/>). The agent's input hooks see it; no turn hooks run. Observers get
    /// ordinary text events, and the model sees the message in history on the next turn. Returns when the message is
    /// committed. An input hook that cancels the input drops the message.
    /// </summary>
    /// <remarks>
    /// Inside an execution (a tool, or a hook of a running input) use <c>SayAsync</c> on the hook or function context
    /// instead: this method would wait for that execution to end.
    /// </remarks>
    /// <exception cref="SessionNotFoundException">The thread does not exist.</exception>
    /// <exception cref="NoDefaultAgentException">The runtime has no default agent.</exception>
    public async ValueTask SayAsync(ThreadKey thread, string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId, nameof(thread));
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId, nameof(thread));
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ThrowIfDisposed();
        _ = await RunAsync(
                new SayInputEvent { Text = text, SessionId = thread.SessionId, ThreadId = thread.ThreadId },
                new AgentRunOptions { WhenBusy = AgentBusyBehavior.Queue },
                cancellationToken)
            .ConfigureAwait(false);
    }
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
