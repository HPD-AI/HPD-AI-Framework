namespace HPD.Agent.Channels;

public sealed partial class AgentChannel
{
    /// <summary>
    /// Starts the reply to <paramref name="input"/> before the input is sent, such as a call's reply to words the caller
    /// may not have finished (decision D20 (b)). The model's first response is generated now and held: nothing is
    /// written to the conversation, no event is published, no tool runs and no approval is asked. A later
    /// <see cref="SendAsync"/> of the same input (same <see cref="ChannelInput.MessageId"/>) adopts it at the turn's first
    /// model call when the turn would send the model the same request: the input's text equal ignoring case, punctuation
    /// and spacing, and the history, instructions, tools and options unchanged. The turn then reads the held response
    /// (what was generated so far arrives at once) and goes on as any turn. Otherwise the turn drops it and calls the
    /// model.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The request is prepared as a turn prepares its first one, without the middleware's turn and iteration hooks, which
    /// run only in the turn: a hook that changes the first request (instructions, messages or tools) makes every
    /// prepared reply be dropped. A thread holds one prepared reply; preparing another withdraws the first. A dropped
    /// reply costs its model call and leaves only a debug log line.
    /// </para>
    /// <para>Only an agent binding on the chat transport can prepare a reply; otherwise this returns null.</para>
    /// </remarks>
    /// <param name="input">The input the reply answers. It needs a <see cref="ChannelInput.MessageId"/>.</param>
    /// <param name="withdrawAfter">
    /// How long the reply is held for a turn to take it; then it is withdrawn. <see cref="Timeout.InfiniteTimeSpan"/>
    /// holds it until it is taken or disposed.
    /// </param>
    /// <param name="cancellationToken">Cancels preparing the request; once started, dispose the result to withdraw it.</param>
    /// <returns>The held reply; dispose it to withdraw it if no turn took it. Null when the binding cannot prepare one.</returns>
    /// <exception cref="ArgumentException"><paramref name="input"/> has no message id.</exception>
    /// <exception cref="ObjectDisposedException">The channel is closed.</exception>
    public async ValueTask<ChannelReplyPreparation?> PrepareReplyAsync(
        ChannelInput input,
        TimeSpan withdrawAfter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(input.Sender);
        if (string.IsNullOrWhiteSpace(input.MessageId))
            throw new ArgumentException(
                "A prepared reply is matched to its turn by the input's message id. Set ChannelInput.MessageId.",
                nameof(input));
        if (input.Text is null && input.Contents.Count == 0)
            throw new ArgumentException("A channel input needs Text or Contents.", nameof(input));
        var resolution = await ResolveAsync(input, cancellationToken).ConfigureAwait(false);
        if (resolution.Binding is not ChannelBinding.Agent { AgentId: { Length: > 0 } agentId })
            return null;
        var agent = await _runtime.GetAgentAsync(agentId, cancellationToken).ConfigureAwait(false);
        var speculation = await agent.SpeculateReplyAsync(
            resolution.Thread,
            new UserMessagesInputEvent
            {
                Messages = [input.ToUserMessage()],
                SessionId = resolution.Thread.SessionId,
                ThreadId = resolution.Thread.ThreadId,
                AgentId = agentId
            },
            withdrawAfter,
            cancellationToken).ConfigureAwait(false);
        return speculation is null ? null : new ChannelReplyPreparation(speculation, _runtime.ReplySpeculations);
    }
}

/// <summary>
/// A reply started before its input was sent (<see cref="AgentChannel.PrepareReplyAsync"/>): held until the input's
/// turn adopts or drops it, it is withdrawn, or it is disposed.
/// </summary>
public sealed class ChannelReplyPreparation : IAsyncDisposable
{
    private readonly ReplySpeculation _speculation;
    private readonly ReplySpeculations _owner;

    internal ChannelReplyPreparation(ReplySpeculation speculation, ReplySpeculations owner)
    {
        _speculation = speculation;
        _owner = owner;
    }

    /// <summary>The input's message id: the turn that sends it can adopt the reply.</summary>
    public string MessageId => _speculation.MessageId;

    /// <summary>The input's text the reply answers.</summary>
    public string Text => _speculation.Input.Text;

    /// <summary>When it started.</summary>
    public DateTimeOffset StartedAt => _speculation.StartedAt;

    /// <summary>Completes with what became of it.</summary>
    public Task<ChannelReplyPreparationOutcome> Outcome => _speculation.Outcome;

    /// <summary>Withdraws the reply if no turn took it; a reply a turn adopted goes on.</summary>
    public ValueTask DisposeAsync()
    {
        _owner.Withdraw(_speculation);
        return ValueTask.CompletedTask;
    }
}

/// <summary>What became of a <see cref="ChannelReplyPreparation"/>.</summary>
public enum ChannelReplyPreparationOutcome
{
    /// <summary>Its input's turn used it: the turn's first model response is the prepared one.</summary>
    Adopted,

    /// <summary>Its input's turn would have sent another request, so the turn called the model itself.</summary>
    Discarded,

    /// <summary>It was disposed, replaced, or held past its time, before a turn took it.</summary>
    Withdrawn,

    /// <summary>Its model call failed before a turn took it; the turn calls the model itself.</summary>
    Failed
}
