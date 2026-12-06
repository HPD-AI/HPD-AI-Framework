using HPD.Agent.Channels;

namespace HPD.Agent.Middleware;

/// <summary>
/// Context for <see cref="IAgentMiddleware.OnChannelOpenedAsync"/>: the channel whose key was just stored, before
/// any input.
/// </summary>
public sealed class ChannelOpenedContext
{
    private readonly AgentChannel _channel;

    internal ChannelOpenedContext(AgentChannel channel, IServiceProvider services)
    {
        _channel = channel;
        Services = services;
    }

    /// <summary>The channel: its key, scope and capabilities. Its <see cref="IChannelContext.Sender"/> is null.</summary>
    public IChannelContext Channel => _channel.Context;

    /// <summary>The runtime's services.</summary>
    public IServiceProvider Services { get; }

    /// <summary>
    /// Writes <paramref name="text"/> to the channel's conversation as an assistant message, without a model call,
    /// such as a greeting, as <see cref="AgentChannel.SayAsync"/> does. Returns when the message is committed.
    /// </summary>
    public ValueTask SayAsync(string text, CancellationToken cancellationToken = default) =>
        _channel.SayAsync(text, cancellationToken);
}
