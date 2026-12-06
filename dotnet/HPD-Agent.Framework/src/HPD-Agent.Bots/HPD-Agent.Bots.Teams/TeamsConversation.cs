using HPD.Agent.Channels;

namespace HPD.Agent.Bots.Teams;

/// <summary>
/// A Teams conversation as a runtime channel: a personal chat, a group chat, or a channel thread. Its key is
/// <c>teams</c> / <c>{conversation id}</c>.
/// </summary>
/// <param name="ConversationId">The Teams conversation ID, such as <c>19:abc@thread.tacv2;messageid=123</c>.</param>
internal sealed record TeamsConversation(string ConversationId)
{
    public const string Kind = "teams";

    public ChannelKey Key => new(Kind, ConversationId);
}

/// <summary>
/// The <c>ClientInputId</c> of a Teams message: <c>teams:{conversation id}:{activity id}</c>, so a redelivered activity
/// is admitted once.
/// </summary>
internal static class TeamsInputId
{
    public static string ForMessage(string conversationId, string activityId) => $"teams:{conversationId}:{activityId}";
}
