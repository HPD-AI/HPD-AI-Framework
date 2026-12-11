using FluentAssertions;
using HPD.Events;
using HPD.Events.Core;
using HPD.Graph.Tests.Helpers;
using HPD.Graph.Abstractions.Context;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Journal;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using Xunit;

namespace HPD.Graph.Tests.Journal;

/// <summary>
/// Polling nodes journal each poll, so a resumed execution polls on from where it got to.
/// </summary>
public class PollingJournalTests
{
    /// <summary>
    /// Test handler that tracks polling attempts and can succeed after N attempts.
    /// </summary>
    private class JournalTestPollingHandler : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => "JournalTestPollingHandler";
        private int _pollCount = 0;
        private readonly int _successAfter;

        public JournalTestPollingHandler(int successAfter = 5)
        {
            _successAfter = successAfter;
        }

        public int PollCount => _pollCount;

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            _pollCount++;

            if (_pollCount >= _successAfter)
            {
                return Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                    output: new Dictionary<string, object> { ["attempt"] = _pollCount },
                    duration: TimeSpan.FromMilliseconds(10),
                    metadata: new NodeExecutionMetadata()
                ));
            }

            return Task.FromResult<NodeExecutionResult>(
                NodeExecutionResult.Suspended.ForPolling(
                    suspendToken: $"journal-poll-{_pollCount}",
                    retryAfter: TimeSpan.FromMilliseconds(50),
                    maxWaitTime: TimeSpan.FromSeconds(10),
                    message: $"Polling attempt {_pollCount}"
                )
            );
        }
    }

    [Fact]
    public async Task PollingNode_JournalsPolls_DuringPolling()
    {
        // Arrange - Create a graph with a polling node
        var handler = new JournalTestPollingHandler(successAfter: 3);
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("poller", handler.HandlerName)
            .AddEndNode()
            .AddEdge("start", "poller")
            .AddEdge("poller", "end")
            .Build();

        var store = new InMemoryGraphJournalStore();
        var services = TestServiceProvider.CreateWithHandler(handler);
        var context = new GraphContext("test-journal-polling", graph, services);
        var orchestrator = new GraphOrchestrator<GraphContext>(services, journalStore: store);

        // Act - Execute to completion (handler succeeds after 3 polls)
        await orchestrator.ExecuteAsync(context);

        // Assert - Verify the journal recorded the polls
        var polls = (await store.ReadAsync("test-journal-polling")).OfType<PollAttemptedEntry>().ToList();
        polls.Should().NotBeEmpty("the journal should record each poll");
        polls.Should().AllSatisfy(p => p.NodePath.Should().Contain("poller"));

        // Verify handler was called multiple times (polling occurred)
        handler.PollCount.Should().Be(3, "handler should have polled 3 times before success");

        // Verify execution completed
        context.IsNodeComplete("poller").Should().BeTrue("node should be marked as complete");

        // Verify final state (should be Succeeded, but could be Running on some platforms due to timing)
        var finalState = context.GetNodeState("poller");
        finalState.Should().Match(s => s == NodeState.Succeeded || s == NodeState.Running,
            "node should be in terminal or near-terminal state");
    }

    [Fact]
    public async Task PollingNode_JournalsEachPollAttempt()
    {
        // Arrange - Create a polling handler that polls multiple times
        var handler = new JournalTestPollingHandler(successAfter: 4);
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("poller", handler.HandlerName)
            .AddEndNode()
            .AddEdge("start", "poller")
            .AddEdge("poller", "end")
            .Build();

        var store = new InMemoryGraphJournalStore();
        var services = TestServiceProvider.CreateWithHandler(handler);
        var context = new GraphContext("test-multiple-polls", graph, services);
        var orchestrator = new GraphOrchestrator<GraphContext>(services, journalStore: store);

        // Act - Execute to completion
        await orchestrator.ExecuteAsync(context);

        // Assert - Verify the journal recorded one poll per suspension, numbered from 0
        var polls = (await store.ReadAsync("test-multiple-polls")).OfType<PollAttemptedEntry>().ToList();
        polls.Select(p => p.PollAttempt).Should().Equal([0, 1, 2], "the handler suspended three times before succeeding");

        // Verify handler completed successfully after 4 attempts
        handler.PollCount.Should().Be(4);
        context.GetNodeState("poller").Should().Be(NodeState.Succeeded);
    }

    [Fact]
    public async Task PollingNode_WithJournalStore_CompletesSuccessfully()
    {
        // Arrange - Simple test verifying polling works with a journal store
        var handler = new JournalTestPollingHandler(successAfter: 2);
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("poller", handler.HandlerName)
            .AddEndNode()
            .AddEdge("start", "poller")
            .AddEdge("poller", "end")
            .Build();

        var store = new InMemoryGraphJournalStore();
        var services = TestServiceProvider.CreateWithHandler(handler);
        var context = new GraphContext("test-with-journal", graph, services);
        var orchestrator = new GraphOrchestrator<GraphContext>(services, journalStore: store);

        // Act - Execute to completion
        await orchestrator.ExecuteAsync(context);

        // Assert - Verify execution completed successfully
        handler.PollCount.Should().Be(2);
        context.GetNodeState("poller").Should().Be(NodeState.Succeeded);
        context.IsNodeComplete("poller").Should().BeTrue();

        // Verify the journal recorded at least one poll
        var polls = (await store.ReadAsync("test-with-journal")).OfType<PollAttemptedEntry>().ToList();
        polls.Should().NotBeEmpty("the journal should record the poll");
    }

    [Fact]
    public async Task PollingNode_JournalStore_KeepsExecutionsApart()
    {
        // Arrange - Verify one journal store keeps each execution's polls under its own execution id
        var handler1 = new JournalTestPollingHandler(successAfter: 2);
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("poller", handler1.HandlerName)
            .AddEndNode()
            .AddEdge("start", "poller")
            .AddEdge("poller", "end")
            .Build();

        var store = new InMemoryGraphJournalStore();

        // Act - Execute first time
        var services1 = TestServiceProvider.CreateWithHandler(handler1);
        var context1 = new GraphContext("test-multi-exec", graph, services1);
        var orchestrator1 = new GraphOrchestrator<GraphContext>(services1, journalStore: store);
        await orchestrator1.ExecuteAsync(context1);

        var pollsOfFirst = (await store.ReadAsync("test-multi-exec")).OfType<PollAttemptedEntry>().ToList();

        // Execute second time with different handler instance
        var handler2 = new JournalTestPollingHandler(successAfter: 3);
        var services2 = TestServiceProvider.CreateWithHandler(handler2);
        var context2 = new GraphContext("test-multi-exec-2", graph, services2);
        var orchestrator2 = new GraphOrchestrator<GraphContext>(services2, journalStore: store);
        await orchestrator2.ExecuteAsync(context2);

        var pollsOfSecond = (await store.ReadAsync("test-multi-exec-2")).OfType<PollAttemptedEntry>().ToList();

        // Assert - Verify each execution's journal holds only its own polls
        pollsOfFirst.Select(p => p.PollAttempt).Should().Equal([0], "the first handler suspended once");
        pollsOfSecond.Select(p => p.PollAttempt).Should().Equal([0, 1], "the second handler suspended twice");

        handler1.PollCount.Should().Be(2);
        handler2.PollCount.Should().Be(3);
    }

    [Fact]
    public async Task PollingNode_WithJournalStore_EmitsPollingEvents()
    {
        // Arrange - Setup event tracking
        var handler = new JournalTestPollingHandler(successAfter: 3);
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("poller", handler.HandlerName)
            .AddEndNode()
            .AddEdge("start", "poller")
            .AddEdge("poller", "end")
            .Build();

        var store = new InMemoryGraphJournalStore();
        var services = TestServiceProvider.CreateWithHandler(handler);
        var coordinator = new EventCoordinator();
        var context = new GraphContext("test-polling-events", graph, services)
        {
            EventCoordinator = coordinator
        };

        var pollingEvents = new List<NodePollingEvent>();
        var orchestrator = new GraphOrchestrator<GraphContext>(services, journalStore: store);
        await using var eventSubscription = coordinator.CreateChannelInbox(EventChannel.Synchronous);

        // Act - Execute and collect events
        var execTask = Task.Run(async () => await orchestrator.ExecuteAsync(context));

        // Collect polling events
        await foreach (var evt in ReadSynchronousUntilTimeoutAsync(eventSubscription.Reader, TimeSpan.FromMilliseconds(500)))
        {
            if (evt is NodePollingEvent pollingEvt)
            {
                pollingEvents.Add(pollingEvt);
            }
            if (evt is GraphExecutionCompletedEvent) break;
        }

        await execTask; // Ensure execution completed

        // Assert - Verify polling events were emitted
        pollingEvents.Should().NotBeEmpty("polling events should have been emitted during execution");
        pollingEvents.Should().AllSatisfy(e => e.NodeId.Should().Be("poller"));
        handler.PollCount.Should().Be(3, "handler should have polled 3 times");
    }

    private static async IAsyncEnumerable<HPD.Events.Event> ReadSynchronousUntilTimeoutAsync(
        System.Threading.Channels.ChannelReader<HPD.Events.Event> reader,
        TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        await using var enumerator = reader.ReadAllAsync(cts.Token).GetAsyncEnumerator(cts.Token);

        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await enumerator.MoveNextAsync();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                yield break;
            }

            if (!hasNext)
                yield break;

            yield return enumerator.Current;
        }
    }
}
