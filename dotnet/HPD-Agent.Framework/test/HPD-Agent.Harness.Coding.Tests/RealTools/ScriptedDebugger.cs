using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>
/// A model that starts a debugger, waits until it stops, looks, continues, and waits until the program has ended. With a breakpoint it sets
/// it at the first stop, continues to it, and looks there too.
/// </summary>
internal sealed class ScriptedDebugger(object launch, object? breakpoint = null) : IChatClient
{
    private int _calls;
    private string? _tree;
    private bool _continued, _setting;

    internal List<string> Results { get; } = [];
    internal string? Start { get; private set; }
    internal string? Stop { get; private set; }
    internal bool Finished { get; private set; }
    /// <summary>Whether it was told once more that the program ended, after it had read of it.</summary>
    internal bool ToldAgain { get; private set; }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ToldAgain |= Finished && messages.Any(static message => message.Text.Contains("Debug session terminated.", StringComparison.Ordinal));
        var last = messages.Last().Contents.OfType<FunctionResultContent>().LastOrDefault();
        if (last is { CallId: var id } && id.StartsWith("debug", StringComparison.Ordinal))
            Results.Add(last.Result?.ToString() ?? "");
        if (options?.Tools?.Any(static tool => tool.Name == "Debug") != true)
        {
            yield return Update($"open-{_calls++}", nameof(CodingToolHarness), new { });
            yield break;
        }

        if (await NextAsync(cancellationToken) is { } request)
            yield return Update($"debug-{_calls++}", "Debug", new { request });
        else
            yield return new() { Contents = [new TextContent("done")], FinishReason = ChatFinishReason.Stop };
    }

    private async Task<object?> NextAsync(CancellationToken cancellationToken)
    {
        if (Results.Count == 0) return launch;
        var result = Results[^1];
        if (_tree is null)
        {
            _tree = Regex.Match(result, "debug_tree_id=\"([^\"]+)\"") is { Success: true } tree ? tree.Groups[1].Value : null;
            return _tree is null ? null : new { action = "inspectStop", debugTreeId = _tree };
        }

        if (_continued)
        {
            Finished = Regex.IsMatch(result, "terminated|exited|terminal", RegexOptions.IgnoreCase);
            // As long as a model takes for its answer: if the end were announced too, it would be by then.
            if (Finished) await Task.Delay(1500, cancellationToken);
            if (Finished || Results.Count > 40) return null;
            await Task.Delay(250, cancellationToken);
            return new { action = "getStatus", debugTreeId = _tree };
        }

        if (_setting)
        {
            _setting = false;
            return new { action = "continue", debugTreeId = _tree };
        }

        if (breakpoint is not null && Start is null && result.Contains("success=\"true\"", StringComparison.Ordinal))
        {
            Start = result;
            _setting = true;
            return new { action = "setSourceBreakpoints", debugTreeId = _tree, breakpoints = new[] { breakpoint } };
        }

        if (Start is not null && result.Contains("action=\"continue\"", StringComparison.Ordinal))
            return new { action = "inspectStop", debugTreeId = _tree };

        if (result.Contains("success=\"true\"", StringComparison.Ordinal))
        {
            Stop = result;
            _continued = true;
            return new { action = "continue", debugTreeId = _tree, threadId = int.Parse(Regex.Match(result, "thread_id=\"(\\d+)\"").Groups[1].Value) };
        }

        if (Results.Count > 40) return null;
        await Task.Delay(250, cancellationToken);
        return new { action = "inspectStop", debugTreeId = _tree };
    }

    private static ChatResponseUpdate Update(string id, string name, object args) => new()
    {
        Contents = [new FunctionCallContent(id, name, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)))],
        FinishReason = ChatFinishReason.ToolCalls
    };

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
