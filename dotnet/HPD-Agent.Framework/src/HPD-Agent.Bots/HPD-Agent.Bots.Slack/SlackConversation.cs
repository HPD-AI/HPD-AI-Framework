using HPD.Agent.Channels;

namespace HPD.Agent.Bots.Slack;

/// <summary>
/// A Slack conversation as a runtime channel: a thread, or a direct message's top level when
/// <see cref="ThreadTs"/> is empty. Its key is <c>slack</c> / <c>{team}:{channel}:{thread_ts}</c>.
/// </summary>
/// <param name="TeamId">The workspace; empty when Slack did not say.</param>
/// <param name="Channel">The channel ID; one starting with <c>D</c> is a direct message.</param>
/// <param name="ThreadTs">The thread's parent <c>ts</c>; empty for a direct message's top level and for slash commands.</param>
internal sealed record SlackConversation(string TeamId, string Channel, string ThreadTs)
{
    public const string Kind = "slack";

    public ChannelKey Key => new(Kind, $"{TeamId}:{Channel}:{ThreadTs}");

    /// <summary>True for a thread of a direct message with the app, where Slack's native streaming works.</summary>
    public bool IsAssistantThread => Channel.StartsWith('D') && ThreadTs.Length > 0;

    /// <summary>The conversation of <paramref name="key"/>; null when it is not a Slack key.</summary>
    public static SlackConversation? TryParse(ChannelKey key) =>
        key.Kind == Kind ? TryParse(key.Value) : null;

    /// <summary>The conversation of a key's value; null when it is not one.</summary>
    public static SlackConversation? TryParse(string value)
    {
        var parts = value.Split(':');
        return parts.Length == 3 && parts[1].Length > 0
            ? new SlackConversation(parts[0], parts[1], parts[2])
            : null;
    }

    public static SlackConversation Parse(ChannelKey key) =>
        TryParse(key) ?? throw new ArgumentException($"'{key}' is not a Slack conversation.", nameof(key));
}

/// <summary>
/// The <c>ClientInputId</c> of a Slack input. A message's ID is the same whether Slack delivers it as
/// <c>message</c> or <c>app_mention</c> (or delivers it again), so the runtime admits it once.
/// </summary>
internal static class SlackInputId
{
    private const string MessagePrefix = "slack:";
    private const string CommandPrefix = "slack:cmd:";

    /// <summary><c>slack:{channel}:{ts}</c>.</summary>
    public static string ForMessage(string channel, string ts) => $"{MessagePrefix}{channel}:{ts}";

    /// <summary><c>slack:cmd:{trigger_id}</c>.</summary>
    public static string ForCommand(string triggerId) => $"{CommandPrefix}{triggerId}";

    /// <summary>The channel and <c>ts</c> of a message's ID; false for a slash command or another input.</summary>
    public static bool TryParseMessage(string? clientInputId, out string channel, out string ts)
    {
        channel = ts = "";
        if (clientInputId is null ||
            !clientInputId.StartsWith(MessagePrefix, StringComparison.Ordinal) ||
            clientInputId.StartsWith(CommandPrefix, StringComparison.Ordinal))
            return false;

        var parts = clientInputId[MessagePrefix.Length..].Split(':');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            return false;

        channel = parts[0];
        ts = parts[1];
        return true;
    }
}
