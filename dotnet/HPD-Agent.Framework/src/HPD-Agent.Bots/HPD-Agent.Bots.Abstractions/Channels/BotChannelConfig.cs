using HPD.Agent.Channels;

namespace HPD.Agent.Bots;

/// <summary>
/// What every bot's configuration says about its conversations: who answers them, which session a new one continues,
/// and what a message does while the agent is busy. Each platform's configuration derives from it, and
/// <see cref="BotChannels"/> opens each conversation's channel with <see cref="ToChannelOptions"/>.
/// </summary>
/// <remarks>
/// With nothing set, the runtime's default agent answers on thread <c>main</c>, each conversation gets a new session,
/// and a message sent while the agent is busy joins the running turn (the agent's <see cref="AgentConfig.WhenBusy"/>,
/// <see cref="AgentBusyBehavior.Join"/> by default). See the channels guide for the options.
/// </remarks>
public abstract class BotChannelConfig
{
    /// <summary>
    /// Who answers. Null: the runtime's default agent on thread <c>main</c>. A changed binding answers an existing
    /// conversation from the next time its channel opens.
    /// </summary>
    public ChannelBinding? Binding { get; set; }

    /// <summary>Chooses who answers on every message, instead of <see cref="Binding"/>; for example from a lookup.</summary>
    public Func<ChannelRouteContext, ValueTask<ChannelBinding>>? Route { get; set; }

    /// <summary>
    /// The session a new conversation continues, read on its first message only; null returned or unset starts a new
    /// session.
    /// </summary>
    public Func<ChannelKey, ValueTask<string?>>? Session { get; set; }

    /// <summary>
    /// What a message does while the agent is busy with the conversation. Null: the answering agent's
    /// <see cref="AgentConfig.WhenBusy"/>, which is <see cref="AgentBusyBehavior.Join"/> unless the agent sets another.
    /// </summary>
    public AgentBusyBehavior? WhenBusy { get; set; }

    /// <summary>
    /// How long a conversation's channel stays open with nothing running, no pending request and no new message. It
    /// then closes, and the conversation's next message opens it again where it left off. Default: 15 minutes.
    /// </summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The channel options for a conversation: <see cref="Binding"/>, <see cref="Route"/>, <see cref="Session"/> and <see cref="WhenBusy"/>.</summary>
    public ChannelOptions ToChannelOptions() => new()
    {
        Binding = Binding,
        Route = Route,
        Session = Session,
        WhenBusy = WhenBusy
    };
}
