using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The message property that ties a message to the message turn that created it. The agent loop stamps it when it
/// creates a message; the thread projector writes it on journal projection. Both use this one key.
/// </summary>
internal static class MessageTurnIdProperty
{
    public const string Key = "hpd.messageTurnId";

    /// <summary>Sets the turn id unless the message already carries one.</summary>
    public static void StampIfAbsent(ChatMessage message, string? messageTurnId)
    {
        if (string.IsNullOrWhiteSpace(messageTurnId))
            return;
        message.AdditionalProperties ??= [];
        message.AdditionalProperties.TryAdd(Key, messageTurnId);
    }
}
