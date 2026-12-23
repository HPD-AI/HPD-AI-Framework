using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

public enum AgentMessageSource
{
    Unspecified = 0,
    UserInput,
    AssistantOutput,
    SystemInstruction,
    RuntimeContext,
    BackgroundNotification,
    ToolResult,
    PermissionResponse,
    Steering,
    Internal
}

public enum AgentMessageVisibility
{
    Transcript = 0,
    Hidden,
    Diagnostic
}

public enum AgentMessagePersistence
{
    ThreadHistory = 0,
    ModelContextOnly,
    None
}

public static class AgentMessagePolicy
{
    public const string SourcePropertyName = "hpd.message.source";
    public const string VisibilityPropertyName = "hpd.message.visibility";
    public const string PersistencePropertyName = "hpd.message.persistence";

    public static ChatMessage WithPolicy(
        this ChatMessage message,
        AgentMessageSource source,
        AgentMessageVisibility visibility,
        AgentMessagePersistence persistence)
    {
        ArgumentNullException.ThrowIfNull(message);

        message.AdditionalProperties ??= [];
        message.AdditionalProperties[SourcePropertyName] = source.ToString();
        message.AdditionalProperties[VisibilityPropertyName] = visibility.ToString();
        message.AdditionalProperties[PersistencePropertyName] = persistence.ToString();
        return message;
    }

    public static AgentMessageSource GetSource(this ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (TryGetEnum(message.AdditionalProperties, SourcePropertyName, out AgentMessageSource source))
            return source;

        return message.Role == ChatRole.User ? AgentMessageSource.UserInput :
            message.Role == ChatRole.Assistant ? AgentMessageSource.AssistantOutput :
            message.Role == ChatRole.System ? AgentMessageSource.SystemInstruction :
            message.Role == ChatRole.Tool ? AgentMessageSource.ToolResult :
            AgentMessageSource.Unspecified;
    }

    /// <summary>Whether the user said it. A notification has the user role too, but its words are an app's.</summary>
    internal static bool IsFromUser(this ChatMessage message) =>
        message.Role == ChatRole.User && message.GetSource() != AgentMessageSource.BackgroundNotification;

    public static AgentMessageVisibility GetVisibility(this ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (TryGetEnum(message.AdditionalProperties, VisibilityPropertyName, out AgentMessageVisibility visibility))
            return visibility;

        return message.Role == ChatRole.System || message.Role == ChatRole.Tool
            ? AgentMessageVisibility.Hidden
            : AgentMessageVisibility.Transcript;
    }

    public static AgentMessagePersistence GetPersistence(this ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (TryGetEnum(message.AdditionalProperties, PersistencePropertyName, out AgentMessagePersistence persistence))
            return persistence;

        return message.Role == ChatRole.User ||
               message.Role == ChatRole.Assistant ||
               message.Role == ChatRole.System ||
               message.Role == ChatRole.Tool
            ? AgentMessagePersistence.ThreadHistory
            : AgentMessagePersistence.None;
    }

    internal static void StampDefaults(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        message.WithPolicy(
            message.GetSource(),
            message.GetVisibility(),
            message.GetPersistence());
    }

    private static bool TryGetEnum<TEnum>(
        AdditionalPropertiesDictionary? properties,
        string key,
        out TEnum value)
        where TEnum : struct, Enum
    {
        value = default;

        if (properties?.TryGetValue(key, out var raw) != true || raw is null)
            return false;

        if (raw is TEnum enumValue)
        {
            value = enumValue;
            return true;
        }

        if (raw is string text && Enum.TryParse(text, ignoreCase: true, out value))
            return true;

        if (raw is JsonElement json)
        {
            if (json.ValueKind == JsonValueKind.String &&
                Enum.TryParse(json.GetString(), ignoreCase: true, out value))
            {
                return true;
            }

            if (json.ValueKind == JsonValueKind.Number &&
                json.TryGetInt32(out var intValue) &&
                Enum.IsDefined(typeof(TEnum), intValue))
            {
                value = (TEnum)Enum.ToObject(typeof(TEnum), intValue);
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// The stable ID of a message's author, beside <see cref="ChatMessage.AuthorName"/>. It is kept in the message's
/// <see cref="ChatMessage.AdditionalProperties"/> and stored with the message.
/// </summary>
public static class AgentMessageAuthor
{
    /// <summary>The <see cref="ChatMessage.AdditionalProperties"/> key that holds the author ID.</summary>
    public const string AuthorIdPropertyName = "hpd.message.authorId";

    /// <summary>Sets the message's author ID; null removes it.</summary>
    public static ChatMessage WithAuthorId(this ChatMessage message, string? authorId)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (string.IsNullOrEmpty(authorId))
        {
            message.AdditionalProperties?.Remove(AuthorIdPropertyName);
            return message;
        }

        message.AdditionalProperties ??= [];
        message.AdditionalProperties[AuthorIdPropertyName] = authorId;
        return message;
    }

    /// <summary>Gets the message's author ID, or null when it has none.</summary>
    public static string? GetAuthorId(this ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (message.AdditionalProperties?.TryGetValue(AuthorIdPropertyName, out var raw) != true)
            return null;

        return raw switch
        {
            string text when text.Length > 0 => text,
            JsonElement { ValueKind: JsonValueKind.String } json when json.GetString() is { Length: > 0 } text => text,
            _ => null
        };
    }
}
