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

    public long InputTokens { get; private set; }

    public long OutputTokens { get; private set; }

    /// <summary>What the model answered, per request: the recorded form of the run.</summary>
    public IReadOnlyList<ScriptTurn> Turns => _turns;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Observe(options);
        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        Record(response.Messages.SelectMany(static message => message.Contents), response.Usage);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Observe(options);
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

    private void Observe(ChatOptions? options)
    {
        Requests++;
        if (Requests != 1 || options?.Tools is not { } tools)
            return;
        foreach (var tool in tools.OfType<AIFunctionDeclaration>())
        {
            var size = (tool.Name.Length + tool.Description.Length + tool.JsonSchema.GetRawText().Length) / 4;
            AllToolTokens += size;
            if (tool.Name == HPD.Agent.ToolGraph.ToolGraphTool.Name)
                GraphToolTokens = size;
        }
    }

    private void Record(IEnumerable<AIContent> contents, UsageDetails? usage)
    {
        InputTokens += usage?.InputTokenCount ?? 0;
        OutputTokens += usage?.OutputTokenCount ?? 0;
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
