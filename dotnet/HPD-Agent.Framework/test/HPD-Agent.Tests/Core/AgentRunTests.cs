using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;

namespace HPD.Agent.Tests.Core;

public sealed class AgentRunTests
{
    [Fact]
    public async Task Started_ReportsTheExecutionTheResultCompletes()
    {
        var client = new GatedChatClient();
        client.Release.TrySetResult();
        await using var agent = await BuildAsync(client);
        var key = (await agent.CreateSessionAsync()).Key;

        var run = agent.RunAsync(Message(key, "hello"));

        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        var completed = Assert.IsType<AgentInputResult.Completed>(await run.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(started.ThreadExecutionId, completed.ThreadExecutionId);
    }

    [Fact]
    public async Task Reject_ReportsBusyInsteadOfWaiting()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var key = (await agent.CreateSessionAsync()).Key;
        var first = agent.RunAsync(Message(key, "first"));
        var firstStart = Assert.IsType<AgentAdmission.Started>(await first.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = agent.RunAsync(
            Compaction(key),
            new AgentRunOptions { WhenBusy = AgentBusyBehavior.Reject });

        var busy = Assert.IsType<AgentAdmission.Rejected>(await second.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(firstStart.ThreadExecutionId, busy.ActiveThreadExecutionId);
        var notRun = Assert.IsType<AgentInputResult.NotRun>(await second.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Same(busy, notRun.Admission);

        client.Release.TrySetResult();
        Assert.IsType<AgentInputResult.Completed>(await first.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task BusyWork_IsQueuedAndRunsAfterTheActiveExecutionFinishes()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var key = (await agent.CreateSessionAsync()).Key;
        var first = agent.RunAsync(Message(key, "first"));
        var firstStart = Assert.IsType<AgentAdmission.Started>(await first.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = agent.RunAsync(Compaction(key));
        var queued = Assert.IsType<AgentAdmission.Queued>(await second.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(firstStart.ThreadExecutionId, queued.ActiveThreadExecutionId);
        await Task.Delay(100);
        Assert.False(second.Completion.IsCompleted);

        client.Release.TrySetResult();
        await Task.WhenAll(first.Completion, second.Completion).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ControlInput_StartsNoExecution()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);

        var run = agent.RunAsync(new RespondInputEvent
        {
            Response = new PermissionResponseEvent("missing-request", "Permissions", "allow_once")
        });

        Assert.IsType<AgentAdmission.NoExecution>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsType<AgentInputResult.Responded>(await run);
    }

    [Fact]
    public async Task RepeatedClientInputId_IsADuplicateAndDoesNotRun()
    {
        var client = new GatedChatClient();
        client.Release.TrySetResult();
        await using var agent = await BuildAsync(client);
        var key = (await agent.CreateSessionAsync()).Key;
        Assert.IsType<AgentInputResult.Completed>(await agent.RunAsync(Message(key, "hello", "input-1")));

        // A retry on another thread of the same session is the same input.
        var retry = agent.RunAsync(Message(key, "hello", "input-1", threadId: "side"));

        var duplicate = Assert.IsType<AgentAdmission.Duplicate>(await retry.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("input-1", duplicate.ClientInputId);
        var notRun = Assert.IsType<AgentInputResult.NotRun>(await retry.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Same(duplicate, notRun.Admission);
        Assert.IsType<AgentAdmission.Started>(await agent.RunAsync(Message(key, "hello", "input-2")).Started);
    }

    [Fact]
    public async Task RepeatedClientInputId_IsNotJoinedIntoTheRunningTurn()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var key = (await agent.CreateSessionAsync()).Key;
        var first = agent.RunAsync(Message(key, "first", "input-1"));
        Assert.IsType<AgentAdmission.Started>(await first.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var retry = agent.RunAsync(Message(key, "first", "input-1"));

        Assert.IsType<AgentAdmission.Duplicate>(await retry.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        client.Release.TrySetResult();
        Assert.IsType<AgentInputResult.Completed>(await first.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task RepeatedClientInputId_IsADuplicateAfterARestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-agent-receipts-{Guid.NewGuid():N}");
        try
        {
            var client = new GatedChatClient();
            client.Release.TrySetResult();
            ThreadKey key;
            await using (var agent = await BuildAsync(client, new FileSessionStore(directory, TestEventApplication.Codec)))
            {
                key = (await agent.CreateSessionAsync()).Key;
                Assert.IsType<AgentInputResult.Completed>(await agent.RunAsync(Message(key, "hello", "input-1")));
            }

            await using var restarted = await BuildAsync(client, new FileSessionStore(directory, TestEventApplication.Codec));
            Assert.IsType<AgentAdmission.Duplicate>(
                await restarted.RunAsync(Message(key, "hello", "input-1")).Started.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task RepeatedCancel_AnswersWithTheFirstDisposition()
    {
        var client = new GatedChatClient();
        await using var agent = await BuildAsync(client);
        var key = (await agent.CreateSessionAsync()).Key;
        var run = agent.RunAsync(Message(key, "long"));
        var started = Assert.IsType<AgentAdmission.Started>(await run.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        await client.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        CancelInputEvent Cancel(string? clientInputId) => new()
        {
            SessionId = key.SessionId,
            ThreadId = key.ThreadId,
            ThreadExecutionId = started.ThreadExecutionId,
            ClientInputId = clientInputId
        };

        var first = Assert.IsType<AgentInputResult.Control>(await agent.RunAsync(Cancel("stop-1")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        var repeat = Assert.IsType<AgentInputResult.Control>(await agent.RunAsync(Cancel("stop-1")));
        var fresh = Assert.IsType<AgentInputResult.Control>(await agent.RunAsync(Cancel("stop-2")));

        Assert.Equal(AgentInputDisposition.Accepted, first.Disposition);
        Assert.Equal(AgentInputDisposition.Accepted, repeat.Disposition);
        Assert.Equal(AgentInputDisposition.NoActiveExecution, fresh.Disposition);
    }

    // A message joins the running turn; compaction is work that waits for it or is rejected.
    private static CompactThreadInputEvent Compaction(ThreadKey key) => new()
    {
        SessionId = key.SessionId,
        ThreadId = key.ThreadId,
        Request = new ThreadCompactionRequest
        {
            Compaction = new CompactionSpecification
            {
                Point = new CompactAtCurrentHead(),
                Strategy = new SummarizingCompaction()
            }
        }
    };

    private static UserMessagesInputEvent Message(
        ThreadKey key,
        string text,
        string? clientInputId = null,
        string? threadId = null) => new()
    {
        SessionId = key.SessionId,
        ThreadId = threadId ?? key.ThreadId,
        ClientInputId = clientInputId,
        Messages = [new ChatMessage(ChatRole.User, text)]
    };

    private static Task<AgentRuntime> BuildAsync(IChatClient client, ISessionStore? store = null) =>
        (store is null ? new AgentRuntimeBuilder() : new AgentRuntimeBuilder().WithSessionStore(store))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("agent-run-test", new AgentConfig { Name = "agent-run-test", Compaction = new CompactionSettings() }
                .WithChatClient(client))
            .BuildAsync();

    /// <summary>Holds every model call until <see cref="Release"/> completes.</summary>
    private sealed class GatedChatClient : IChatClient
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ProviderClientExecutionIdentity)
                ? new ProviderClientExecutionIdentity
                {
                    ProviderKey = "test",
                    BackendKey = "local",
                    Family = ProviderClientFamily.Chat,
                    ModelName = "gated",
                    OperationAdapterKey = "test/chat",
                    UsageSemanticsKey = "test",
                    SafeConfigurationFingerprint = "test-fixture"
                }
                : serviceType == typeof(ChatClientMetadata)
                    ? new ChatClientMetadata("gated", null, "gated")
                    : null;

        public void Dispose() { }
    }
}
