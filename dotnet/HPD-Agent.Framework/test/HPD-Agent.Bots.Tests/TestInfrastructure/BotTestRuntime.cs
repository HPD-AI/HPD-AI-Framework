using HPD.Agent.Permissions;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Bots.Cards;
using HPD.Agent.Channels;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Bots.Tests.TestInfrastructure;

/// <summary>A real runtime with a scripted chat client, for bot tests that run turns.</summary>
internal static class BotTestRuntime
{
    public const string AgentId = "bot-agent";

    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    public static async Task<AgentRuntime> BuildAsync(ScriptedChatClient client, RequestFeature? feature = null)
    {
        // The test assembly's generated event composition, which has the bot events (CardContentEvent) too.
        var builder = new AgentRuntimeBuilder()
            .AddAgent(AgentId, new AgentConfig { Name = AgentId }.WithChatClient(client), isDefault: true);
        if (feature is not null)
            builder.GetOrAddFeature(() => feature);
        return await builder.BuildAsync();
    }

    /// <summary>The conversation's main thread, where its agent runs and requests are raised.</summary>
    public static ThreadKey Main(AgentChannel channel) => new(channel.Scope.SessionId, "main");

    /// <summary>Asks for permission on the conversation's main thread, with Allow and Deny.</summary>
    public static Task<PermissionResponseEvent> AskPermissionAsync(RequestFeature feature, AgentChannel channel, string id = "p1") =>
        feature.Context.RequestAsync<PermissionRequestEvent, PermissionResponseEvent>(
            Main(channel),
            new PermissionRequestEvent(id, "call-1", "source", "ToolExecution", "Erase", null, null, "It deletes files.", null,
            [
                new PermissionChoice("allow", "Allow", PermissionDecisionKind.Allow),
                new PermissionChoice("deny", "Deny", PermissionDecisionKind.Deny)
            ]));

    public static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        using var timeout = new CancellationTokenSource(Wait);
        try
        {
            while (!condition())
                await Task.Delay(10, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Timed out waiting until {because}.");
        }
    }
}

/// <summary>Gives tests the runtime's feature context, to raise requests and publish events on a thread.</summary>
internal sealed class RequestFeature : IAgentRuntimeFeature
{
    public AgentRuntimeFeatureContext Context { get; private set; } = null!;

    public ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken)
    {
        Context = context;
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Streams <see cref="Chunks"/> as the assistant's reply. When <see cref="Held"/>, it stops after the first chunk until
/// <see cref="Release"/>, so a turn stays running; when <see cref="HeldBeforeText"/>, it stops before the first chunk.
/// </summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;

    public bool Held { get; init; }

    public bool HeldBeforeText { get; init; }

    public string[] Chunks { get; init; } = ["Hel", "lo"];

    public int Calls => Volatile.Read(ref _calls);

    public ConcurrentQueue<IReadOnlyList<ChatMessage>> Requests { get; } = new();

    public void Release() => _release.TrySetResult();

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Requests.Enqueue([.. messages]);
        Interlocked.Increment(ref _calls);
        if (Held || HeldBeforeText)
            await _release.Task.WaitAsync(cancellationToken);
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Concat(Chunks)));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Requests.Enqueue([.. messages]);
        Interlocked.Increment(ref _calls);
        if (HeldBeforeText)
            await _release.Task.WaitAsync(cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, Chunks[0]);
        if (Held)
            await _release.Task.WaitAsync(cancellationToken);
        foreach (var chunk in Chunks.Skip(1))
            yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("scripted", null, "scripted") : null;

    public void Dispose() { }
}

/// <summary>An <see cref="IBotChannelRenderer"/> that records each call as a line, for order checks.</summary>
internal sealed class RecordingRenderer : IBotChannelRenderer
{
    private readonly object _lock = new();
    private readonly List<string> _log = [];
    private readonly List<BotTurn> _turns = [];
    private readonly List<BotRequest> _requests = [];
    private readonly List<(BotTurn Turn, BotText Text)> _completed = [];
    private int _messages;
    private int _placeholders;

    public IReadOnlyList<string> Log
    {
        get { lock (_lock) return [.. _log]; }
    }

    public IReadOnlyList<BotTurn> Turns
    {
        get { lock (_lock) return [.. _turns]; }
    }

    public IReadOnlyList<BotRequest> Requests
    {
        get { lock (_lock) return [.. _requests]; }
    }

    /// <summary>Each completed message with its turn, in order.</summary>
    public IReadOnlyList<(BotTurn Turn, BotText Text)> Completed
    {
        get { lock (_lock) return [.. _completed]; }
    }

    public Task WaitForAsync(string line) =>
        BotTestRuntime.WaitUntilAsync(() => Log.Contains(line), $"the renderer logged '{line}' (log: {string.Join(" | ", Log)})");

    public ValueTask StartTurnAsync(BotTurn turn, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _turns.Add(turn);
            if (turn.IsLive)
                turn.Placeholder = $"ph-{++_placeholders}";
            Add($"start {turn.ReplyTarget ?? "-"} {(turn.IsLive ? "live" : "history")}");
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask UpdateTextAsync(BotTurn turn, BotText text, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            text.Handle ??= turn.TakePlaceholder() ?? $"msg-{++_messages}";
            Add($"update {text.Text}");
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask CompleteTextAsync(BotTurn turn, BotText text, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            text.Handle ??= turn.TakePlaceholder() ?? $"msg-{++_messages}";
            _completed.Add((turn, text));
            Add($"complete {text.Text}");
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask FinishTurnAsync(BotTurn turn, BotTurnEnd end, CancellationToken cancellationToken)
    {
        lock (_lock)
            Add($"finish {end.Outcome}");
        return ValueTask.CompletedTask;
    }

    public ValueTask PostCardAsync(ChannelKey key, BotTurn? turn, CardElement card, CancellationToken cancellationToken)
    {
        lock (_lock)
            Add($"card {card.Title}");
        return ValueTask.CompletedTask;
    }

    public ValueTask<string?> RenderRequestAsync(BotRequest request, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _requests.Add(request);
            Add($"request {request.RequestId}");
        }
        return new($"req-{request.RequestId}");
    }

    public ValueTask CloseRequestAsync(BotRequestClosed closed, CancellationToken cancellationToken)
    {
        lock (_lock)
            Add($"closed {closed.RequestId} {closed.Handle} {closed.Reason} {closed.ResponderId}");
        return ValueTask.CompletedTask;
    }

    public ValueTask AcknowledgeAsync(BotInbound inbound, AgentAdmission admission, CancellationToken cancellationToken)
    {
        lock (_lock)
            Add($"ack {inbound.Input.ClientInputId} {admission.GetType().Name}");
        return ValueTask.CompletedTask;
    }

    public ValueTask RenderRejectedAsync(BotInbound inbound, AgentAdmission.Rejected rejected, CancellationToken cancellationToken)
    {
        lock (_lock)
            Add($"rejected {inbound.Input.ClientInputId}");
        return ValueTask.CompletedTask;
    }

    private void Add(string line) => _log.Add(line);
}
