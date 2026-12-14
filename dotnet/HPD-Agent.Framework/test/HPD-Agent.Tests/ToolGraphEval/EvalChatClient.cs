using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>
/// Wraps the model of one task run and measures it: how many requests, the size of the tool definitions it was offered, the usage
/// the provider reported, and (for recording) what it answered, turn by turn. Works over any <see cref="IChatClient"/>, so a live
/// provider plugs in here the same way the scripted one does.
/// </summary>
internal sealed class EvalChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    private readonly List<ScriptTurn> _turns = [];

    /// <summary>The model requests made.</summary>
    public int Requests { get; private set; }

    /// <summary>The approximate tokens (characters divided by four) of the <c>execute_tool_graph</c> definition (name, description,
    /// input schema) in the first request; 0 when it was not offered.</summary>
    public int GraphToolTokens { get; private set; }

    /// <summary>The approximate tokens of every tool definition in the first request.</summary>
    public int AllToolTokens { get; private set; }

    /// <summary>Input tokens: what the provider reported, and for a request it reported none for, an estimate (characters divided by four).</summary>
    public long InputTokens { get; private set; }

    public long OutputTokens { get; private set; }

    /// <summary>Whether any of the token counts is an estimate (the provider reported no usage for some request).</summary>
    public bool TokensEstimated { get; private set; }

    private long _pendingInputEstimate;
    private readonly Dictionary<string, string> _callNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _resultsSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _resultChars = new(StringComparer.Ordinal);

    /// <summary>The characters of each tool's results that reached the model (by tool name), each result counted once however many
    /// requests carried it in the history. The same measure in every configuration: with a plan, a step's result stays out of it.</summary>
    public IReadOnlyDictionary<string, long> ToolResultChars => _resultChars;

    /// <summary>What the model answered, per request: the recorded form of the run.</summary>
    public IReadOnlyList<ScriptTurn> Turns => _turns;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Observe(messages, options);
        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        Record(response.Messages.SelectMany(static message => message.Contents), response.Usage);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Observe(messages, options);
        var contents = new List<AIContent>();
        UsageDetails? usage = null;
        var text = new System.Text.StringBuilder();
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case TextContent t: text.Append(t.Text); break;
                    case UsageContent u: usage = u.Details; break;
                    case FunctionCallContent: contents.Add(content); break;
                }
            }
            yield return update;
        }
        if (text.Length != 0)
            contents.Insert(0, new TextContent(text.ToString()));
        Record(contents, usage);
    }

    private void Observe(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        Requests++;
        var toolChars = 0;
        if (options?.Tools is { } tools)
        {
            foreach (var tool in tools.OfType<AIFunctionDeclaration>())
            {
                var chars = tool.Name.Length + tool.Description.Length + tool.JsonSchema.GetRawText().Length;
                toolChars += chars;
                if (Requests != 1) continue;
                AllToolTokens += chars / 4;
                if (tool.Name == HPD.Agent.ToolGraph.ToolGraphTool.Name)
                    GraphToolTokens = chars / 4;
            }
        }
        foreach (var content in messages.SelectMany(static message => message.Contents))
        {
            if (content is FunctionCallContent call)
                _callNames[call.CallId] = call.Name;
            else if (content is FunctionResultContent result && _resultsSeen.Add(result.CallId))
            {
                var name = _callNames.TryGetValue(result.CallId, out var known) ? known : "(unknown)";
                _resultChars[name] = _resultChars.GetValueOrDefault(name) + Characters(result);
            }
        }
        _pendingInputEstimate = (toolChars + messages.Sum(static message => message.Contents.Sum(Characters))) / 4;
    }

    private static int Characters(AIContent content) => content switch
    {
        TextContent text => text.Text?.Length ?? 0,
        FunctionCallContent call => call.Name.Length + JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>()).Length,
        FunctionResultContent result => result.Result?.ToString()?.Length ?? 0,
        _ => 0
    };

    private void Record(IEnumerable<AIContent> contents, UsageDetails? usage)
    {
        if (usage?.InputTokenCount is { } input)
            InputTokens += input;
        else
        {
            InputTokens += _pendingInputEstimate;
            TokensEstimated = true;
        }
        var materialized = contents.ToList();
        if (usage?.OutputTokenCount is { } output)
            OutputTokens += output;
        else
        {
            OutputTokens += materialized.Sum(Characters) / 4;
            TokensEstimated = true;
        }
        contents = materialized;
        var calls = contents.OfType<FunctionCallContent>()
            .Select(call => new ScriptCall(call.Name, JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object?>())))
            .ToList();
        var text = string.Concat(contents.OfType<TextContent>().Select(static t => t.Text));
        _turns.Add(calls.Count != 0 ? new ScriptTurn(calls) : ScriptTurn.Say(text));
    }
}

/// <summary>Plays recorded model turns back, so a run needs no provider (the harness's own tests, and replays of recorded runs).</summary>
internal static class ReplayModel
{
    public static IChatClient Create(IReadOnlyList<ScriptTurn> turns)
    {
        var client = new HPD.Agent.Tests.Infrastructure.FakeChatClient();
        var index = 0;
        foreach (var turn in turns)
        {
            if (turn.Calls.Count == 0)
            {
                client.EnqueueTextResponse(turn.Text ?? "");
                continue;
            }
            client.EnqueueToolCalls([.. turn.Calls.Select(call => (call.Name, "call_" + index++, (Dictionary<string, object?>?)Arguments(call)))]);
        }
        return client;
    }

    private static Dictionary<string, object?> Arguments(ScriptCall call) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(call.ArgumentsJson)!
            .ToDictionary(pair => pair.Key, pair => (object?)pair.Value);
}
