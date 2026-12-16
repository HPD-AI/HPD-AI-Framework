using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Middleware;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Middleware;

public sealed class HostedRuntimeExecutionIntegrationTests
{
    [Fact]
    public async Task ConcurrentHostedInputs_DoNotShareMiddlewareInstancesOrRegistries()
    {
        HostedIsolationMiddleware.Reset();
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        await using var host = new HPDAgentHost(await BuildAgentAsync("hosted-isolation", store));
        var service = new AgentStreamingService(host);
        var definition = (Id: "hosted-isolation", Name: "hosted-isolation");
        var firstHandle = await host.Runtime.CreateSessionAsync("hosted-first");
        var first = (sessionId: firstHandle.SessionId, threadId: firstHandle.ThreadId);
        var secondHandle = await host.Runtime.CreateSessionAsync("hosted-second");
        var second = (sessionId: secondHandle.SessionId, threadId: secondHandle.ThreadId);

        var submissionsTask = Task.WhenAll(
            service.SubmitInputAsync(first.sessionId, first.threadId, Input("first") with { AgentId = definition.Id }),
            service.SubmitInputAsync(second.sessionId, second.threadId, Input("second") with { AgentId = definition.Id }));

        await HostedIsolationMiddleware.BothActivated.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, HostedIsolationMiddleware.CreatedCount);
        Assert.Equal(2, HostedIsolationMiddleware.ExecutionIds.Count);
        Assert.Equal(2, HostedIsolationMiddleware.InstanceIds.Count);
        Assert.Equal(0, HostedIsolationMiddleware.DisposedCount);
        HostedIsolationMiddleware.ReleaseActivations.TrySetResult();
        var submissions = await submissionsTask;
        Assert.All(submissions, result => Assert.Equal(AgentServiceStatus.Success, result.Status));
        await WaitUntilAsync(() => HostedIsolationMiddleware.DisposedCount == 2);
        Assert.Equal(2, HostedIsolationMiddleware.CreatedCount);
        Assert.Equal(2, HostedIsolationMiddleware.ExecutionIds.Count);
        Assert.Equal(2, HostedIsolationMiddleware.InstanceIds.Count);
    }

    private static UserMessagesInputEvent Input(string text) => new()
    {
        Messages = [new ChatMessage(ChatRole.User, text)]
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }

    private static Task<AgentRuntime> BuildAgentAsync(string agentId, ISessionStore sessions) =>
        new AgentRuntimeBuilder()
            .WithSessionStore(sessions)
            .WithEventComposition(CoreAgentEventComposition.Instance)
            .AddAgent(agentId, CreateConfig(agentId, new HostedHarnessClient())
                .WithToolHarness<HostedIsolationHarness>())
            .BuildAsync();

    private static AgentConfig CreateConfig(string agentId, IChatClient client)
        {
            var config = new AgentConfig
            {
                Name = agentId,
                MaxAgenticIterations = 5
            };
            config = config.WithChatClientConfig(c => c with { Override = HPD.Agent.Providers.ClientOverride<IChatClient>.Borrow(
                client,
                "test",
                "local",
                "test.adapter") });
            return config;
        }

    private sealed class HostedHarnessClient : IChatClient
    {
        private readonly ConcurrentDictionary<string, int> _stages = new(StringComparer.Ordinal);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var key = chatMessages
                .Where(message => message.Role == ChatRole.User)
                .SelectMany(message => message.Contents)
                .OfType<TextContent>()
                .Select(content => content.Text)
                .First();
            var stage = _stages.AddOrUpdate(key, 1, static (_, current) => current + 1);
            return Task.FromResult(stage switch
            {
                1 => ToolCall(nameof(HostedIsolationHarness), "expand-" + key),
                2 => ToolCall(nameof(HostedIsolationHarness.Ping), "ping-" + key),
                _ => new ChatResponse([new ChatMessage(ChatRole.Assistant, "done")])
            });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(chatMessages, options, cancellationToken);
            foreach (var message in response.Messages)
            {
                yield return new ChatResponseUpdate
                {
                    Role = message.Role,
                    Contents = message.Contents,
                    FinishReason = message.Contents.OfType<FunctionCallContent>().Any()
                        ? ChatFinishReason.ToolCalls
                        : ChatFinishReason.Stop
                };
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }

        private static ChatResponse ToolCall(string name, string callId) => new(
            [new ChatMessage(ChatRole.Assistant,
                [(AIContent)new FunctionCallContent(callId, name, new Dictionary<string, object?>())])]);
    }
}

[Collapse(
    "Hosted execution isolation acceptance harness",
    FunctionResult = "expanded",
    Middlewares = [typeof(HostedIsolationMiddleware)])]
public sealed partial class HostedIsolationHarness
{
    [AIFunction]
    public string Ping() => "pong";
}

public sealed class HostedIsolationMiddleware
    : IToolHarnessMiddleware, IAsyncDisposable
{
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private static int _created;
    private static int _disposed;
    internal static TaskCompletionSource BothActivated { get; private set; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static TaskCompletionSource ReleaseActivations { get; private set; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static ConcurrentDictionary<string, byte> ExecutionIds { get; } = new(StringComparer.Ordinal);
    internal static ConcurrentDictionary<string, byte> InstanceIds { get; } = new(StringComparer.Ordinal);
    public HostedIsolationMiddleware() => Interlocked.Increment(ref _created);
    internal static int CreatedCount => Volatile.Read(ref _created);
    internal static int DisposedCount => Volatile.Read(ref _disposed);
    internal static void Reset()
    {
        ExecutionIds.Clear();
        InstanceIds.Clear();
        Volatile.Write(ref _created, 0);
        Volatile.Write(ref _disposed, 0);
        BothActivated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ReleaseActivations = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async ValueTask OnHarnessActivatedAsync(
        ToolHarnessActivationContext context,
        CancellationToken cancellationToken)
    {
        ExecutionIds.TryAdd(context.InputExecutionId, 0);
        InstanceIds.TryAdd(_instanceId, 0);
        if (ExecutionIds.Count == 2)
            BothActivated.TrySetResult();
        await BothActivated.Task.WaitAsync(cancellationToken);
        await ReleaseActivations.Task.WaitAsync(cancellationToken);
    }

    public ValueTask OnHarnessDeactivatingAsync(
        ToolHarnessDeactivationContext context,
        CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposed);
        return ValueTask.CompletedTask;
    }
}
