#pragma warning disable MEAI001 // HPD pins Microsoft.Extensions.AI 10.11 while adopting its experimental realtime and media contracts.
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Asks the provider to remove the item <see cref="ItemId"/> from the model's conversation (OpenAI
/// <c>conversation.item.delete</c>). A call sends it for a caller's spoken answer to a permission request, so the model's
/// conversation holds the tool call and its result and not the answer, as the thread does.
/// </summary>
/// <remarks>
/// Microsoft.Extensions.AI 10.11 has no message for it. A provider package maps it to its own command (the OpenAI audio
/// provider sends <c>{"type":"conversation.item.delete","item_id":"..."}</c>); a provider that does not understand it
/// ignores it, and the item stays in the model's conversation.
/// </remarks>
public sealed class DeleteConversationItemRealtimeClientMessage : RealtimeClientMessage
{
    /// <summary>Creates the message for the item <paramref name="itemId"/>.</summary>
    public DeleteConversationItemRealtimeClientMessage(string itemId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ItemId = itemId;
    }

    /// <summary>The provider's ID of the item to remove.</summary>
    public string ItemId { get; }
}

/// <summary>
/// The provider removed the item <see cref="ItemId"/> from the model's conversation (OpenAI
/// <c>conversation.item.deleted</c>): the acknowledgement of a <see cref="DeleteConversationItemRealtimeClientMessage"/>.
/// A provider package maps its own event to it; a call's session reads it and no turn sees it.
/// </summary>
public sealed class ConversationItemDeletedRealtimeServerMessage : RealtimeServerMessage
{
    /// <summary>The message's <see cref="RealtimeServerMessage.Type"/>: <c>ConversationItemDeleted</c>.</summary>
    public static RealtimeServerMessageType MessageType { get; } = new("ConversationItemDeleted");

    /// <summary>Creates the acknowledgement for the item <paramref name="itemId"/>.</summary>
    public ConversationItemDeletedRealtimeServerMessage(string? itemId)
    {
        Type = MessageType;
        ItemId = itemId;
    }

    /// <summary>The provider's ID of the removed item.</summary>
    public string? ItemId { get; }
}
