using HPD.Agent.Channels;

namespace HPD.Agent.Voice;

/// <summary>What <see cref="IVoiceCallMiddleware.OnCallStartedAsync"/> gets for one call.</summary>
public sealed class CallStartedContext
{
    private readonly Func<string, CancellationToken, ValueTask> _say;

    internal CallStartedContext(Func<string, CancellationToken, ValueTask> say) => _say = say;

    /// <summary>The call, as <see cref="CallStartedEvent"/> and <see cref="CallEndedEvent"/> name it.</summary>
    public required string CallId { get; init; }

    /// <summary>
    /// The agent that answers the call with no input (the channel's binding, or what its route picks for no input), whose
    /// voice speaks: null for a binding to something else, such as a workflow.
    /// </summary>
    public required string? AgentId { get; init; }

    /// <summary>
    /// The voice behaviour of <see cref="AgentId"/>, its <see cref="AgentConfig.Voice"/> or the defaults: the greeting
    /// and its redial window, approvals, barge-in. Calls take no run configuration, so it is the agent's own.
    /// </summary>
    public required VoiceSettings Voice { get; init; }

    /// <summary>The call's channel: its key, and capabilities such as <see cref="ICallControl"/>.</summary>
    public required IChannelContext Channel { get; init; }

    /// <summary>The caller; its id is the channel key's value.</summary>
    public required ChannelParticipant Caller { get; init; }

    /// <summary>The runtime's services.</summary>
    public required IServiceProvider Services { get; init; }

    /// <summary>
    /// True when this call opened the channel: the caller's first call, or the first since the key was removed. Comes from
    /// the channel store, so it survives a restart.
    /// </summary>
    public required bool IsFirstCall { get; init; }

    /// <summary>
    /// How long ago this caller's last call ended, from this process's memory: null on a first call and after a restart.
    /// Call times are not stored; a "welcome back" that must survive restarts reads the session's
    /// <see cref="CallStartedEvent"/> and <see cref="CallEndedEvent"/> history instead.
    /// </summary>
    public TimeSpan? SinceLastCall { get; init; }

    /// <summary>
    /// True when the caller is continuing a conversation, so a greeting would interrupt it: a call answered with
    /// <c>AnswerCallAsync(call, thread, ...)</c> on a thread that already had messages, or a call on the caller's own
    /// channel whose thread already holds something the caller said (an earlier call's turns). False for a call that
    /// joined an empty thread, and for a caller whose earlier calls held only greetings. The same for every transport.
    /// </summary>
    public bool ContinuesConversation { get; init; }

    /// <summary>
    /// Writes <paramref name="text"/> to the conversation as an assistant message, without a model call, as
    /// <see cref="AgentChannel.SayAsync"/> does. On a call it is spoken, and a caller who talks over it cuts it short like
    /// any reply: history keeps what they heard. Returns when the message is written, not when it has been spoken.
    /// </summary>
    public ValueTask SayAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return _say(text, cancellationToken);
    }
}
