using HPD.Agent.Channels;
using TelegramMessage = Telegram.Bot.Types.Message;

namespace HPD.Agent.Bots.Telegram;

/// <summary>
/// A Telegram chat, or a forum topic of one, as a runtime channel. Its key is <c>telegram</c> /
/// <c>{chat_id}:{message_thread_id}</c>, with an empty topic for a chat without topics.
/// </summary>
/// <param name="ChatId">The chat; negative for groups and channels.</param>
/// <param name="Topic">The forum topic's <c>message_thread_id</c>; empty when there is none.</param>
internal sealed record TelegramConversation(string ChatId, string Topic)
{
    public const string Kind = "telegram";

    public ChannelKey Key => new(Kind, $"{ChatId}:{Topic}");

    /// <summary>The conversation's <see cref="TelegramThreadId"/>, as <see cref="TelegramBot.PostMessageAsync"/> takes it.</summary>
    public string ThreadId => TelegramThreadId.FormatThread(ChatId, Topic.Length == 0 ? null : Topic);

    /// <summary>The conversation a message belongs to.</summary>
    public static TelegramConversation Of(TelegramMessage message) =>
        new(message.Chat.Id.ToString(), message.MessageThreadId?.ToString() ?? "");

    /// <summary>The conversation of <paramref name="key"/>; null when it is not a Telegram key.</summary>
    public static TelegramConversation? TryParse(ChannelKey key)
    {
        if (key.Kind != Kind)
            return null;
        var parts = key.Value.Split(':');
        return parts.Length == 2 && parts[0].Length > 0
            ? new TelegramConversation(parts[0], parts[1])
            : null;
    }

    public static TelegramConversation Parse(ChannelKey key) =>
        TryParse(key) ?? throw new ArgumentException($"'{key}' is not a Telegram conversation.", nameof(key));
}

/// <summary>
/// The <c>ClientInputId</c> of a Telegram message, <c>telegram:{chat_id}:{message_id}</c>: message IDs are unique
/// within a chat, so an update delivered again is admitted once.
/// </summary>
internal static class TelegramInputId
{
    private const string Prefix = "telegram:";

    public static string ForMessage(long chatId, int messageId) => $"{Prefix}{chatId}:{messageId}";

    /// <summary>The chat and message of a message's ID; false for another input.</summary>
    public static bool TryParse(string? clientInputId, out long chatId, out int messageId)
    {
        chatId = 0;
        messageId = 0;
        if (clientInputId is null || !clientInputId.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var parts = clientInputId[Prefix.Length..].Split(':');
        return parts.Length == 2 &&
               long.TryParse(parts[0], out chatId) &&
               int.TryParse(parts[1], out messageId);
    }
}
