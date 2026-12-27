using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace HPD.Agent.TUI.Tests.Infrastructure;

/// <summary>A chat client that streams queued scripts; with none queued it answers "ok".</summary>
public sealed class ScriptedChatClient : IChatClient
{
    private readonly ConcurrentQueue<Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>> _scripts = new();

    public int Calls;

    /// <summary>When set, a <see cref="Gated"/> reply waits for it before its first chunk.</summary>
    public Task? Start { get; set; }

    public void Text(params string[] chunks) => Script(ct => Stream(ct, chunks.Select(chunk => (AIContent)new TextContent(chunk)).ToArray()));

    public void Reasoning(string reasoning, string text)
        => Script(ct => Stream(ct, new TextReasoningContent(reasoning), new TextContent(text)));

    public void ToolCall(string name, string callId, Dictionary<string, object?>? arguments = null)
        => Script(ct => Stream(ct, new FunctionCallContent(callId, name, arguments ?? new Dictionary<string, object?>())));

    /// <summary>Streams <paramref name="before"/>, waits for <paramref name="gate"/> (or cancellation), then streams <paramref name="after"/>.</summary>
    public void Gated(Task gate, string[] before, string[] after)
        => Script(ct => GatedStream(ct, Start ?? Task.CompletedTask, gate, before, after));

    public void Script(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> script) => _scripts.Enqueue(script);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Calls);
        return _scripts.TryDequeue(out var script)
            ? script(cancellationToken)
            : Stream(cancellationToken, new TextContent("ok"));
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken))
            updates.Add(update);
        return updates.ToChatResponse();
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(
        [EnumeratorCancellation] CancellationToken cancellationToken,
        params AIContent[] contents)
    {
        foreach (var content in contents)
        {
            await Task.Delay(5, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
        }
        yield return new ChatResponseUpdate
        {
            FinishReason = contents.Any(content => content is FunctionCallContent) ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop
        };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> GatedStream(
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Task start,
        Task gate,
        string[] before,
        string[] after)
    {
        await start.WaitAsync(cancellationToken);
        foreach (var chunk in before)
        {
            await Task.Delay(5, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(chunk)]);
        }
        await gate.WaitAsync(cancellationToken);
        foreach (var chunk in after)
        {
            await Task.Delay(5, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(chunk)]);
        }
        yield return new ChatResponseUpdate { FinishReason = ChatFinishReason.Stop };
    }
}
