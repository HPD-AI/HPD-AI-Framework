using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>A model that opens the coding harness, calls the given functions one after the other, and keeps what each answered.</summary>
internal sealed class ScriptedCoder(params ScriptedCoder.Call[] calls) : IChatClient
{
    private int _opened;

    internal sealed record Call(string Tool, object Args);

    internal List<string> Results { get; } = [];

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        if (messages.Last().Contents.OfType<FunctionResultContent>().LastOrDefault() is { } last && last.CallId == $"call-{Results.Count}")
            Results.Add(last.Result?.ToString() ?? "");
        if (Results.Count == calls.Length)
            yield return new() { Contents = [new TextContent("done")], FinishReason = ChatFinishReason.Stop };
        else if (options?.Tools?.Any(tool => tool.Name == calls[Results.Count].Tool) == true)
            yield return Update($"call-{Results.Count}", calls[Results.Count].Tool, calls[Results.Count].Args);
        else if (_opened++ < 3)
            yield return Update($"open-{_opened}", nameof(CodingToolHarness), new { });
        else
            throw new InvalidOperationException("The agent does not have the function " + calls[Results.Count].Tool);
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
