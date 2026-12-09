using HPD.Agent.Channels;

namespace HPD.Agent.Voice;

/// <summary>What <see cref="IVoiceCallMiddleware.OnCallEndedAsync"/> gets for one call. The call is gone: nothing can be said.</summary>
public sealed class CallEndedContext
{
    /// <summary>The call, as <see cref="CallEndedEvent"/> names it.</summary>
    public required string CallId { get; init; }

    /// <summary>The agent that answered the call with no input, as <see cref="CallStartedContext.AgentId"/>.</summary>
    public required string? AgentId { get; init; }

    /// <summary>The call's channel, already closed for this call; its key and scope still name the conversation.</summary>
    public required IChannelContext Channel { get; init; }

    /// <summary>The caller.</summary>
    public required ChannelParticipant Caller { get; init; }

    /// <summary>The runtime's services.</summary>
    public required IServiceProvider Services { get; init; }

    /// <summary>Why the call ended.</summary>
    public required CallEndReason Reason { get; init; }

    /// <summary>How long the call lasted, from the start of its session to its end.</summary>
    public required TimeSpan Duration { get; init; }
}
