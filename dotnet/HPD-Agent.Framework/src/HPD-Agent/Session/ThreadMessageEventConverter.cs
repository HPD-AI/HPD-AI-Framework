using System.Text.Json;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

internal static class ThreadMessageEventConverter
{
    public static IReadOnlyList<AgentEvent> ToThreadEvents(
        string sessionId,
        string threadId,
        ChatMessage message,
        string? messageTurnId = null,
        int iteration = 0,
        string? clientInputId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentNullException.ThrowIfNull(message);

        message.MessageId ??= Guid.NewGuid().ToString();
        message.CreatedAt ??= DateTimeOffset.UtcNow;

        var messageId = message.MessageId;
        var role = message.Role.Value;
        var source = message.GetSource();
        var visibility = message.GetVisibility();
        var persistence = message.GetPersistence();
        var events = new List<AgentEvent>();

        foreach (var content in CoalesceTextContents(message.Contents.ToList()))
        {
            switch (content)
            {
                case TextReasoningContent reasoning:
                    events.Add(ThreadEventFactory.ReasoningStarted(
                        sessionId,
                        threadId,
                        messageTurnId,
                        messageId,
                        role,
                        iteration));
                    if (!string.IsNullOrEmpty(reasoning.Text) || reasoning.ProtectedData != null)
                    {
                        events.Add(ThreadEventFactory.ReasoningDelta(
                            sessionId,
                            threadId,
                            messageTurnId,
                            messageId,
                            reasoning.Text,
                            reasoning.ProtectedData,
                            iteration));
                    }
                    events.Add(ThreadEventFactory.ReasoningCompleted(
                        sessionId,
                        threadId,
                        messageTurnId,
                        messageId,
                        iteration));
                    break;

                case TextContent text:
                    if (string.Equals(role, ChatRole.User.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        // A user message with no content at all is still recorded, in its place, so a transcript can
                        // fill it later: the turn of a realtime call, whose content is the caller's audio.
                        if (!string.IsNullOrEmpty(text.Text) || IsEmptyMessage(message))
                        {
                            events.Add(ThreadEventFactory.UserMessage(
                                sessionId,
                                threadId,
                                messageTurnId,
                                messageId,
                                text.Text,
                                iteration,
                                message.AuthorName,
                                message.GetAuthorId()));
                        }
                        break;
                    }

                    events.Add(ThreadEventFactory.TextMessageStarted(
                        sessionId,
                        threadId,
                        messageTurnId,
                        messageId,
                        role,
                        source,
                        visibility,
                        iteration,
                        persistence,
                        message.AuthorName,
                        message.CreatedAt,
                        clientInputId,
                        message.AdditionalProperties));
                    if (!string.IsNullOrEmpty(text.Text))
                    {
                        events.Add(ThreadEventFactory.TextDelta(
                            sessionId,
                            threadId,
                            messageTurnId,
                            messageId,
                            text.Text,
                            iteration));
                    }
                    events.Add(ThreadEventFactory.TextMessageCompleted(
                        sessionId,
                        threadId,
                        messageTurnId,
                        messageId,
                        iteration));
                    break;

                case FunctionCallContent call:
                    var argsJson = call.Arguments is { Count: > 0 }
                        ? JsonSerializer.Serialize(
                            call.Arguments.ToDictionary(
                                static pair => pair.Key,
                                static pair => (object?)pair.Value,
                                StringComparer.Ordinal),
                            AgentEventJsonContext.Default.DictionaryStringObject)
                        : "{}";
                    events.Add(ThreadEventFactory.ToolCallStarted(
                        sessionId,
                        threadId,
                        messageTurnId,
                        call.CallId,
                        call.Name,
                        messageId,
                        null,
                        null,
                        iteration));
                    events.Add(ThreadEventFactory.ToolCallArgs(
                        sessionId,
                        threadId,
                        messageTurnId,
                        call.CallId,
                        argsJson,
                        iteration));
                    events.Add(ThreadEventFactory.ToolCallCompleted(
                        sessionId,
                        threadId,
                        messageTurnId,
                        call.CallId,
                        iteration,
                        messageId,
                        call.Name,
                        argsJson));
                    break;

                case FunctionResultContent result:
                    events.Add(ThreadEventFactory.ToolCallResult(
                        sessionId,
                        threadId,
                        messageTurnId,
                        result.CallId,
                        messageId,
                        ToolResultPayload.FromResult(result.Result),
                        null,
                        null,
                        iteration,
                        isError: result.Exception is not null));
                    break;

                default:
                    events.Add(ThreadEventFactory.ContentAdded(
                        sessionId,
                        threadId,
                        message,
                        content,
                        clientInputId));
                    break;
            }
        }

        return events;
    }

    private static bool IsEmptyMessage(ChatMessage message) =>
        message.Contents.All(static content => content is TextContent { Text: null or "" });

    public static List<AIContent> CoalesceTextContents(List<AIContent> contents)
    {
        if (contents.Count <= 1)
            return contents;

        var result = new List<AIContent>();
        var textBuilder = new System.Text.StringBuilder();
        var reasoningBuilder = new System.Text.StringBuilder();
        string? reasoningProtectedData = null;

        void FlushReasoning()
        {
            if (reasoningBuilder.Length > 0 || reasoningProtectedData != null)
            {
                result.Add(new TextReasoningContent(reasoningBuilder.ToString())
                {
                    ProtectedData = reasoningProtectedData
                });
                reasoningBuilder.Clear();
                reasoningProtectedData = null;
            }
        }

        void FlushText()
        {
            if (textBuilder.Length > 0)
            {
                result.Add(new TextContent(textBuilder.ToString()));
                textBuilder.Clear();
            }
        }

        foreach (var content in contents)
        {
            if (content is TextReasoningContent reasoningContent)
            {
                FlushText();

                if (reasoningProtectedData != null)
                    FlushReasoning();

                reasoningBuilder.Append(reasoningContent.Text);

                if (!string.IsNullOrEmpty(reasoningContent.ProtectedData))
                {
                    reasoningProtectedData = reasoningContent.ProtectedData;
                    FlushReasoning();
                }
            }
            else if (content is TextContent textContent)
            {
                FlushReasoning();
                textBuilder.Append(textContent.Text);
            }
            else
            {
                FlushText();
                FlushReasoning();
                result.Add(content);
            }
        }

        FlushText();
        FlushReasoning();

        return result;
    }
}
