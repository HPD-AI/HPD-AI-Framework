using HPD.Agent.Channels;
using HPD.Audio.Calls;

namespace HPD.Agent.Voice;

/// <summary>A thread an application owns that a call joins, and the agent that answers it (null: chosen as for any call).</summary>
internal sealed record CallThread(ThreadKey Thread, string? AgentId);

/// <summary>Why a call cannot join a thread (<see cref="VoiceFeature.CheckAsync"/>).</summary>
internal enum CallThreadProblem
{
    /// <summary>The session or the thread does not exist.</summary>
    ThreadNotFound,

    /// <summary>The named agent does not exist.</summary>
    AgentNotFound,

    /// <summary>No agent was named, and the voice options and the runtime choose none.</summary>
    NoAgent,

    /// <summary>Another channel, such as another call, is open on the thread.</summary>
    InUse
}

/// <summary>Calls on threads an application owns (D21): each call gets a channel of its own, attached to the thread.</summary>
internal sealed partial class VoiceFeature
{
    /// <summary>
    /// Runs <paramref name="call"/> to its end on <paramref name="target"/>'s thread: the channel <c>("call", callId)</c>
    /// attached to it, not persisted, answered by the named agent or the one the voice options choose when the call opens.
    /// </summary>
    /// <exception cref="InvalidOperationException">The thread does not exist, no agent answers, or the thread is in use.</exception>
    /// <exception cref="KeyNotFoundException">The named agent does not exist.</exception>
    public async Task AnswerOnThreadAsync(AudioCall call, CallThread target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (await CheckAsync(target, cancellationToken).ConfigureAwait(false) is { } problem)
            throw ToException(problem.Problem, problem.Message);
        var session = new VoiceCallSession(this, call, binding: null, target).RunAsync(cancellationToken);
        _sessions[call.Id] = session;
        await ForgetWhenDoneAsync(call.Id, session).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a call can join <paramref name="target"/>: its session and thread exist, the named agent exists (or one is
    /// chosen without a name), and no channel is open on the thread. Null when it can.
    /// </summary>
    /// <remarks>
    /// A key stored for the thread or its session by a channel that is not open, such as a bot's, is found only when the
    /// call's channel attaches, and ends the call.
    /// </remarks>
    public async Task<(CallThreadProblem Problem, string Message)?> CheckAsync(CallThread target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var runtime = Context.Runtime;
        var thread = target.Thread;
        if (await runtime.SessionStore.LoadSessionAsync(thread.SessionId, cancellationToken).ConfigureAwait(false) is null ||
            await runtime.SessionStore.GetThreadAsync(thread, cancellationToken).ConfigureAwait(false) is null)
            return (CallThreadProblem.ThreadNotFound,
                $"Thread '{thread.ThreadId}' of session '{thread.SessionId}' does not exist. Create it with " +
                "AgentRuntime.CreateThreadAsync first.");
        if (target.AgentId is { } agentId)
        {
            if (await runtime.Agents.GetAsync(agentId, cancellationToken).ConfigureAwait(false) is null)
                return (CallThreadProblem.AgentNotFound, $"Agent '{agentId}' does not exist.");
        }
        else if (Options.Route is null && Options.Binding is null &&
            !(await runtime.Agents.ListAsync(cancellationToken).ConfigureAwait(false)).Any(agent => agent.IsDefault))
        {
            return (CallThreadProblem.NoAgent,
                "The call names no agent, and the runtime has no default agent and no VoiceOptions.Route or Binding. " +
                "Name the agent that answers.");
        }

        var scope = new ChannelScope.Thread(thread);
        if (runtime.Channels.Open.FirstOrDefault(channel => channel.Scope == scope) is { } open)
            return (CallThreadProblem.InUse,
                $"Channel '{open.Key}' is open on thread '{thread.ThreadId}' of session '{thread.SessionId}': a thread " +
                "has one live call (or other channel) at a time.");
        return null;
    }

    /// <summary>Attaches the call's channel to the thread: not persisted, so it leaves no key behind.</summary>
    public async Task<AgentChannel> AttachAsync(ChannelKey key, CallThread target, CancellationToken cancellationToken)
    {
        var binding = target.AgentId is { } agentId ? new ChannelBinding.Agent(agentId) : null;
        return await Context.Runtime.Channels
            .AttachAsync(key, target.Thread, Options.ToChannelOptions(binding) with { Persist = false }, cancellationToken)
            .ConfigureAwait(false);
    }

    private static Exception ToException(CallThreadProblem problem, string message) => problem switch
    {
        CallThreadProblem.AgentNotFound => new KeyNotFoundException(message),
        _ => new InvalidOperationException(message)
    };
}
