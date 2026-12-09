using HPD.Agent.Channels;

namespace HPD.Agent.Bots.Discord;

/// <summary>
/// A Discord conversation as a runtime channel: a thread, a direct message, or a channel's top level (for slash
/// commands). Its key is <c>discord</c> / <c>{guild}:{channel}:{thread}</c>.
/// </summary>
/// <param name="GuildId">The server; <see cref="DirectMessages"/> for a direct message.</param>
/// <param name="ChannelId">The channel, or a thread's parent channel.</param>
/// <param name="ThreadId">The thread; empty outside threads.</param>
internal sealed record DiscordConversation(string GuildId, string ChannelId, string ThreadId)
{
    public const string Kind = "discord";

    /// <summary>The guild of direct messages.</summary>
    public const string DirectMessages = "@me";

    public ChannelKey Key => new(Kind, $"{GuildId}:{ChannelId}:{ThreadId}");

    /// <summary>Where the bot posts: the thread, or the channel outside threads.</summary>
    public string PostChannelId => ThreadId.Length > 0 ? ThreadId : ChannelId;

    /// <summary>The conversation of <paramref name="key"/>; null when it is not a Discord key.</summary>
    public static DiscordConversation? TryParse(ChannelKey key)
    {
        if (key.Kind != Kind)
            return null;
        var parts = key.Value.Split(':');
        return parts.Length == 3 && parts[0].Length > 0 && parts[1].Length > 0
            ? new DiscordConversation(parts[0], parts[1], parts[2])
            : null;
    }

    public static DiscordConversation Parse(ChannelKey key) =>
        TryParse(key) ?? throw new ArgumentException($"'{key}' is not a Discord conversation.", nameof(key));
}

/// <summary>
/// The <c>ClientInputId</c> of a Discord input: <c>discord:{message id}</c> for a message, and
/// <c>discord:i:{interaction id}</c> for a slash command, so a redelivered event is admitted once.
/// </summary>
internal static class DiscordInputId
{
    private const string Prefix = "discord:";
    private const string InteractionPrefix = "discord:i:";

    public static string ForMessage(string messageId) => Prefix + messageId;

    public static string ForInteraction(string interactionId) => InteractionPrefix + interactionId;

    /// <summary>The message ID of a message's input ID; false for an interaction or another input.</summary>
    public static bool TryParseMessage(string? clientInputId, out string messageId)
    {
        messageId = "";
        if (clientInputId is null ||
            !clientInputId.StartsWith(Prefix, StringComparison.Ordinal) ||
            clientInputId.StartsWith(InteractionPrefix, StringComparison.Ordinal) ||
            clientInputId.Length == Prefix.Length)
            return false;
        messageId = clientInputId[Prefix.Length..];
        return true;
    }
}

/// <summary>
/// Where a Discord turn replies, as <see cref="BotChannels.SendAsync"/> keeps it: <c>i:{token}</c> for a slash command,
/// whose deferred response the turn edits; <c>t:{message id}</c> for a top-level mention, from which the turn starts the
/// conversation's thread; null for the conversation itself.
/// </summary>
internal readonly record struct DiscordReplyTarget(string? InteractionToken, string? ThreadFromMessageId)
{
    private const string InteractionPrefix = "i:";
    private const string ThreadPrefix = "t:";

    public static string Interaction(string token) => InteractionPrefix + token;

    public static string ThreadFromMessage(string messageId) => ThreadPrefix + messageId;

    public static DiscordReplyTarget Parse(string? target) => target switch
    {
        null => default,
        _ when target.StartsWith(InteractionPrefix, StringComparison.Ordinal) => new(target[InteractionPrefix.Length..], null),
        _ when target.StartsWith(ThreadPrefix, StringComparison.Ordinal) => new(null, target[ThreadPrefix.Length..]),
        _ => default,
    };
}
