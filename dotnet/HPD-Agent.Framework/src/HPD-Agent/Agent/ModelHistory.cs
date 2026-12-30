using System.Text.Json;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The model's view of a thread's messages: where a notification goes and which of the model's own thinking goes back to it.
/// The messages themselves never change, and the same messages always give the same view, so each request of a turn starts
/// with the one before it.
/// </summary>
internal static class ModelHistory
{
    /// <param name="messages">The messages, oldest first.</param>
    /// <param name="messageTurnId">The running turn, whose thinking is always kept.</param>
    /// <param name="includeEarlierReasoning">Whether earlier turns keep their thinking too.</param>
    /// <param name="origin">Whom the request goes to (<see cref="OriginOf(ProviderClientExecutionIdentity)"/>).</param>
    internal static List<ChatMessage> Project(
        IEnumerable<ChatMessage> messages, string? messageTurnId, bool includeEarlierReasoning, string? origin)
    {
        var view = new List<ChatMessage>();
        foreach (var message in messages)
        {
            if (message.GetSource() == AgentMessageSource.BackgroundNotification &&
                view.Count > 0 && view[^1] is var last && last.Role == ChatRole.Tool &&
                TurnOf(last) == TurnOf(message) &&
                AddedToLastResult(last, message) is { } withNote)
            {
                view[^1] = withNote;
                continue;
            }

            if (KeepsThinking(message) ||
                !message.Contents.Any(static content => content is TextReasoningContent))
            {
                view.Add(message);
                continue;
            }

            var contents = message.Contents.Where(static content => content is not TextReasoningContent).ToList();
            if (contents.Count > 0)
                view.Add(With(message, ThreadMessageEventConverter.CoalesceTextContents(contents)));
        }

        Validate(view);
        return view;

        // Another provider's thinking is refused, signed or not. Of an earlier turn it must also be known whose it is.
        bool KeepsThinking(ChatMessage message) =>
            messageTurnId is not null && TurnOf(message) == messageTurnId
                ? OriginOf(message) is not { } running || origin is null || running == origin
                : includeEarlierReasoning && OriginOf(message) is { } made && made == origin;
    }

    internal const string OriginKey = "hpd.reasoning.origin";

    /// <summary>The provider and backend that make thinking and take it back. Between its own models the provider decides.</summary>
    internal static string? OriginOf(ProviderClientExecutionIdentity? identity) =>
        identity is null ? null : identity.ProviderKey + "/" + identity.BackendKey;

    /// <summary>Who made the message's thinking, when known.</summary>
    internal static string? OriginOf(ChatMessage message) =>
        message.AdditionalProperties?.TryGetValue<string>(OriginKey, out var origin) == true ? origin : null;

    /// <summary>Records who made the message's thinking, when it has any.</summary>
    internal static void StampOrigin(ChatMessage message, string? origin)
    {
        if (origin is not null && message.Contents.Any(static content => content is TextReasoningContent))
            (message.AdditionalProperties ??= [])[OriginKey] = origin;
    }

    /// <summary>Whether a piece of thinking holds anything: a signature comes as a piece of its own, with no text.</summary>
    internal static bool HasThinking(TextReasoningContent thinking) =>
        !string.IsNullOrEmpty(thinking.Text) || !string.IsNullOrEmpty(thinking.ProtectedData);

    /// <summary>The tool message with the note after its last result, or null when the note or the result is not text.</summary>
    private static ChatMessage? AddedToLastResult(ChatMessage tool, ChatMessage note)
    {
        if (note.Contents is not [TextContent { Text: var words }] ||
            tool.Contents is not [.., FunctionResultContent result])
            return null;

        object added;
        if (TextOf(result.Result) is { } text)
            added = text.Length == 0 ? words : text + "\n\n" + words;
        else if (PartsOf(result.Result) is { Count: > 0 } parts)
            added = parts.Append(new TextContent(words)).ToArray();
        else
            return null;

        return With(tool, [.. tool.Contents.Take(tool.Contents.Count - 1), new FunctionResultContent(result.CallId, added)
        {
            Exception = result.Exception,
            AdditionalProperties = result.AdditionalProperties
        }]);
    }

    /// <summary>A result as text: text as it is, JSON as JSON text. Null when it holds an image or another binary part.</summary>
    internal static string? TextOf(object? result) => result switch
    {
        null => string.Empty,
        string text => text,
        _ when ImageToolResultChatClient.ReadImageParts(result) is not null => null,
        JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
        JsonElement json => json.GetRawText(),
        TextContent { Text: var text } => text,
        IEnumerable<AIContent> parts when parts.All(static part => part is TextContent) =>
            string.Join("\n", parts.Cast<TextContent>().Select(static part => part.Text)),
        _ => null
    };

    /// <summary>A result's content parts, or none when it has no such form.</summary>
    internal static IReadOnlyList<AIContent> PartsOf(object? result) =>
        ImageToolResultChatClient.ReadImageParts(result) ?? result switch
        {
            AIContent part => [part],
            IEnumerable<AIContent> parts => parts.ToArray(),
            _ => []
        };

    private static string? TurnOf(ChatMessage message) =>
        message.AdditionalProperties?.TryGetValue<string>(MessageTurnIdProperty.Key, out var id) == true ? id : null;

    private static ChatMessage With(ChatMessage message, IList<AIContent> contents)
    {
        var copy = message.Clone();
        copy.Contents = contents;
        return copy;
    }

    private static void Validate(IReadOnlyList<ChatMessage> messages)
    {
        var seenCallIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var content in messages.SelectMany(static message => message.Contents))
        {
            if (content is FunctionCallContent call)
                seenCallIds.Add(call.CallId);
            else if (content is FunctionResultContent result && !seenCallIds.Contains(result.CallId))
                throw new InvalidOperationException(
                    $"Model history contains tool result '{result.CallId}' without an earlier matching function call.");
        }
    }
}
