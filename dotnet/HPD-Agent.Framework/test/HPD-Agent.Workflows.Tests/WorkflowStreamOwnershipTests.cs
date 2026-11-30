using System.Runtime.CompilerServices;
using HPD.Agent;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Workflows;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Workflows.Tests;

public sealed class WorkflowStreamOwnershipTests
{
    [Fact]
    public async Task CompletedGraph_DrainsNodeAndWorkflowTerminalEvents()
    {
        using var client = new StreamingClient(false);
        await using var workflow = await AgentWorkflow.Create().AddAgent("reviewer", Definition(client)).BuildAsync();
        var events = new List<HPD.Events.Event>();
        await foreach (var evt in workflow.ExecuteStreamingAsync("Review")) events.Add(evt);
        Assert.Single(events.OfType<WorkflowAgentCompletedEvent>(), e => e.AgentId == "reviewer" && e.Success);
        Assert.Single(events.OfType<WorkflowCompletedEvent>(), e => e.Success);
        Assert.Contains(events.OfType<TextDeltaEvent>(), e => e.Text.Contains("Started"));
    }

    [Fact]
    public async Task DisposingStream_CancelsAndDrainsOwnedNodeWork()
    {
        using var client = new StreamingClient(true);
        await using var workflow = await AgentWorkflow.Create().AddAgent("reviewer", Definition(client)).BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stream = workflow.ExecuteStreamingAsync("Review", timeout.Token).GetAsyncEnumerator(timeout.Token);
        try
        {
            while (await stream.MoveNextAsync())
                if (stream.Current is TextDeltaEvent) break;
        }
        finally { await stream.DisposeAsync(); }
        await client.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task NodesSharingATransferredChatOverride_AreEachBuilt_OnTheWorkflowRuntime()
    {
        // Two nodes share one definition whose chat client is transferred to the runtime. Both node agents are built
        // through the workflow's one runtime, which installs the transferred client once and disposes it once.
        var client = new StreamingClient(false);
        var owner = new DisposalProbe();
        var shared = new AgentConfig
        {
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Override = ClientOverride<IChatClient>.Transfer(
                        client, owner, RuntimeOverrideLifetime.Agent, "test", "local", "test.adapter")
                }
            }
        };
        await using (var workflow = await AgentWorkflow.Create()
            .AddAgent("draft", shared)
            .AddAgent("review", shared)
            .From("draft").To("review")
            .BuildAsync())
        {
            var events = new List<HPD.Events.Event>();
            await foreach (var evt in workflow.ExecuteStreamingAsync("Write")) events.Add(evt);

            Assert.Single(events.OfType<WorkflowAgentCompletedEvent>(), e => e.AgentId == "draft" && e.Success);
            Assert.Single(events.OfType<WorkflowAgentCompletedEvent>(), e => e.AgentId == "review" && e.Success);
            Assert.Equal(0, owner.Disposals);
        }

        Assert.Equal(1, owner.Disposals);
    }

    private static AgentConfig Definition(IChatClient client) => new()
    {
        Clients = new AgentClientsConfig
        {
            Chat = new ChatClientConfig
            { Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.adapter") }
        }
    };

    private sealed class DisposalProbe : IAsyncDisposable
    {
        public int Disposals;
        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StreamingClient(bool block) : IChatClient
    {
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "Started") { MessageId = "review" };
                if (block) await Task.Delay(Timeout.Infinite, cancellationToken);
                yield return new ChatResponseUpdate(ChatRole.Assistant, " done")
                    { MessageId = "review", FinishReason = ChatFinishReason.Stop };
            }
            finally { Stopped.TrySetResult(); }
        }
    }
}
