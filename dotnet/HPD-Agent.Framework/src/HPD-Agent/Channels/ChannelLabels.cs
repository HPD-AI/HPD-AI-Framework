namespace HPD.Agent.Channels;

/// <summary>
/// The labels a channel stamps on every run it starts (<see cref="AgentRunOptions.Labels"/>), so each event of the
/// run, and of its child agents, says which channel started it.
/// </summary>
public static class ChannelLabels
{
    /// <summary>The label holding the channel key's <see cref="ChannelKey.Kind"/>, such as <c>slack</c>.</summary>
    public const string Kind = "channel.kind";

    /// <summary>The label holding the whole channel key, as <see cref="ChannelKey.ToString"/> writes it.</summary>
    public const string Key = "channel.key";
}
