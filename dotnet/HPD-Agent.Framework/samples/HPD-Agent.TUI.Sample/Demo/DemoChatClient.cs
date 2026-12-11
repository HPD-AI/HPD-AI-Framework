using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent.TUI.Sample.Demo;

/// <summary>
/// A chat model that needs no API key: it plays the same short script every turn so the demo shows streaming
/// Markdown, a tool call that asks for permission, and a question.
/// </summary>
/// <remarks>
/// Each call looks at the last message. After the user speaks it streams a reply and calls <c>save_note</c> (the app
/// asks permission); after that tool's result it asks a question with <c>AskUser</c>; after the answer it wraps up.
/// </remarks>
internal sealed class DemoChatClient : IChatClient
{
    public const string SaveNoteTool = "save_note";
    private const string AskUserTool = "AskUser";
    private static readonly TimeSpan ChunkDelay = TimeSpan.FromMilliseconds(40);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var history = messages.ToList();
        var result = history.LastOrDefault()?.Contents.OfType<FunctionResultContent>().LastOrDefault();
        if (result is null)
            return ReplyToUser(LastUserText(history), cancellationToken);
        if (result.CallId.StartsWith(SaveNoteTool, StringComparison.Ordinal))
            return AskQuestion(cancellationToken);
        return WrapUp(ChosenOption(result.Result?.ToString()), cancellationToken);
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
            updates.Add(update);
        return updates.ToChatResponse();
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private static IAsyncEnumerable<ChatResponseUpdate> ReplyToUser(string text, CancellationToken cancellationToken)
        => Stream(
            [
                "Hello! I'm the **demo agent**. ",
                "I have no model behind me; I play a short script so you can see what the app does.\n\n",
                $"You said: _{Escape(text)}_\n\n",
                "Next I'll call a tool that needs your **permission**:\n\n",
                "- `save_note` stores what you said\n",
                "- the app shows the request above the prompt\n"
            ],
            new FunctionCallContent(
                $"{SaveNoteTool}-{Guid.NewGuid():N}",
                SaveNoteTool,
                new Dictionary<string, object?> { ["text"] = text }),
            cancellationToken);

    private static IAsyncEnumerable<ChatResponseUpdate> AskQuestion(CancellationToken cancellationToken)
        => Stream(
            ["Thanks. One question before I finish."],
            new FunctionCallContent(
                $"ask-{Guid.NewGuid():N}",
                AskUserTool,
                new Dictionary<string, object?>
                {
                    ["questions"] = JsonDocument.Parse("""
                        [{
                          "id": "next",
                          "text": "What would you like to try next?",
                          "options": [
                            { "id": "model", "label": "Pick a real model with /model" },
                            { "id": "sessions", "label": "Browse sessions with /sessions" },
                            { "id": "help", "label": "See every command with /help" }
                          ]
                        }]
                        """).RootElement.Clone()
                }),
            cancellationToken);

    private static IAsyncEnumerable<ChatResponseUpdate> WrapUp(string answer, CancellationToken cancellationToken)
        => Stream(
            [
                "That's the whole demo. ",
                $"You picked **{answer}**, and the answer came back to me as the tool's result.\n\n",
                "Type `/help` for the commands, or run the `direct` mode with an OpenRouter key to talk to a real model."
            ],
            null,
            cancellationToken);

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(
        string[] chunks,
        FunctionCallContent? call,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var chunk in chunks)
        {
            await Task.Delay(ChunkDelay, cancellationToken).ConfigureAwait(false);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(chunk)]);
        }

        if (call is not null)
            yield return new ChatResponseUpdate(ChatRole.Assistant, [call]);
        yield return new ChatResponseUpdate
        {
            FinishReason = call is null ? ChatFinishReason.Stop : ChatFinishReason.ToolCalls
        };
    }

    // The AskUser result carries the answers; take the first chosen option, or the text typed under "Other".
    private static string ChosenOption(string? result)
    {
        try
        {
            using var json = JsonDocument.Parse(result ?? "{}");
            if (json.RootElement.TryGetProperty("answers", out var answers) && answers.GetArrayLength() > 0)
            {
                var answer = answers[0];
                if (answer.TryGetProperty("customText", out var text) && text.ValueKind == JsonValueKind.String)
                    return text.GetString()!;
                if (answer.TryGetProperty("selectedOptionIds", out var ids) && ids.GetArrayLength() > 0)
                    return ids[0].GetString() switch
                    {
                        "model" => "/model",
                        "sessions" => "/sessions",
                        "help" => "/help",
                        var other => other ?? "nothing"
                    };
            }
        }
        catch (JsonException)
        {
        }

        return "nothing";
    }

    private static string LastUserText(List<ChatMessage> history)
        => history.LastOrDefault(message => message.Role == ChatRole.User)?.Text is { Length: > 0 } text ? text : "(nothing)";

    private static string Escape(string text)
        => text.Replace("_", "\\_", StringComparison.Ordinal).Replace("*", "\\*", StringComparison.Ordinal);
}
