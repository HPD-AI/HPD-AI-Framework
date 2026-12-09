using HPD.Events;

namespace HPD.Agent.Channels;

/// <summary>
/// The channel a run answers, as tools and middleware see it: <c>context.Channel</c> on hook, function and input
/// contexts. It is null for a run no channel started.
/// </summary>
/// <remarks>
/// It is about the conversation, not about output: actions specific to one kind of channel, such as transferring a
/// call, are capabilities the channel's adapter adds with <see cref="AgentChannel.AddCapability{T}"/>.
/// </remarks>
public interface IChannelContext
{
    /// <summary>The channel's key.</summary>
    ChannelKey Key { get; }

    /// <summary>Where the channel's conversation lives: its session, or the thread it is attached to.</summary>
    ChannelScope Scope { get; }

    /// <summary>
    /// Who sent the input the run answers. Null for output without an input, such as <see cref="SayAsync"/> or a
    /// greeting. Its <see cref="ChannelParticipant.Claims"/> are known only while the channel is open.
    /// </summary>
    ChannelParticipant? Sender { get; }

    /// <summary>The capability of type <typeparamref name="T"/> the channel's adapter added, or null when it has none.</summary>
    T? GetCapability<T>() where T : class;

    /// <summary>
    /// Adds <paramref name="text"/> as an assistant message to the conversation, without a model call. Inside a run
    /// it is staged in the running execution, as <c>SayAsync</c> on the context is.
    /// </summary>
    ValueTask SayAsync(string text, CancellationToken cancellationToken = default);
}

/// <summary>The channel a run answers and who sent its input; carried on the run's scope.</summary>
/// <param name="Key">The key of the channel that started the run.</param>
/// <param name="Sender">Who sent the input; null for output without an input.</param>
internal sealed record AgentRunChannel(ChannelKey Key, ChannelParticipant? Sender);

/// <summary>A channel as one run sees it: its sender, and saying inside the run's execution.</summary>
internal sealed class RunChannelContext(AgentChannel channel, ChannelParticipant? sender, ExecutionSaidOutput? said)
    : IChannelContext
{
    public ChannelKey Key => channel.Key;

    public ChannelScope Scope => channel.Scope;

    public ChannelParticipant? Sender => sender;

    public T? GetCapability<T>() where T : class => channel.GetCapability<T>();

    public ValueTask SayAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (said ?? ExecutionSaidOutput.CreateClosed()).Stage(text);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// The channel of the execution's run, or null when no channel started it or the channel has closed since.
    /// </summary>
    internal static IChannelContext? Of(
        AgentRuntimeOptions? runtimeOptions,
        IEventCoordinator coordinator,
        string? threadExecutionId,
        ExecutionSaidOutput? said) =>
        AgentEventRoutes.ScopeOf(coordinator, threadExecutionId)?.Channel is { } run &&
        runtimeOptions?.Channels is { } channels &&
        channels.TryGet(run.Key, out var channel)
            ? new RunChannelContext(channel, run.Sender, said)
            : null;
}
