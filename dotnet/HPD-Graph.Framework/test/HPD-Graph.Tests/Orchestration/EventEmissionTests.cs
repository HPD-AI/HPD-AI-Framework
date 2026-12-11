using FluentAssertions;
using HPD.Events;
using HPD.Events.Core;
using HPD.Graph.Tests.Helpers;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Journal;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using Xunit;

namespace HPD.Graph.Tests.Orchestration;

/// <summary>
/// Tests for event emission during graph execution (Primitive 2).
/// </summary>
public class EventEmissionTests
{
    [Fact]
    public async Task ExecuteAsync_WithEventCoordinator_EmitsGraphStartedEvent()
    {
        // Arrange
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("handler1", "SuccessHandler")
            .AddEndNode()
            .AddEdge("start", "handler1")
            .AddEdge("handler1", "end")
            .Build();

        var services = TestServiceProvider.Create();
        var coordinator = new EventCoordinator();
        var context = new GraphContext(
            executionId: "test-exec",
            graph: graph,
            services: services)
        {
            EventCoordinator = coordinator
        };

        var orchestrator = new GraphOrchestrator<GraphContext>(services);
        await using var events = coordinator.CreateChannelInbox(EventChannel.Synchronous);

        // Act
        await orchestrator.ExecuteAsync(context);

        // Assert
        var collectedEvents = await CollectSynchronousEventsAsync(events.Reader, maxCount: 10);

        var startedEvent = collectedEvents.OfType<GraphExecutionStartedEvent>().FirstOrDefault();
        startedEvent.Should().NotBeNull();
        startedEvent!.NodeCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task ExecuteAsync_WithEventCoordinator_EmitsGraphCompletedEvent()
    {
        // Arrange
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("handler1", "SuccessHandler")
            .AddEndNode()
            .AddEdge("start", "handler1")
            .AddEdge("handler1", "end")
            .Build();

        var services = TestServiceProvider.Create();
        var coordinator = new EventCoordinator();
        var context = new GraphContext(
            executionId: "test-exec",
            graph: graph,
            services: services)
        {
            EventCoordinator = coordinator
        };

        var orchestrator = new GraphOrchestrator<GraphContext>(services);
        await using var events = coordinator.CreateChannelInbox(EventChannel.Synchronous);

        // Act
        await orchestrator.ExecuteAsync(context);

        // Assert
        var collectedEvents = await CollectSynchronousEventsAsync(events.Reader, evt => evt is GraphExecutionCompletedEvent);

        var completedEvent = collectedEvents.OfType<GraphExecutionCompletedEvent>().FirstOrDefault();
        completedEvent.Should().NotBeNull();
        completedEvent!.SuccessfulNodes.Should().BeGreaterThan(0);
        completedEvent.Duration.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task ExecuteAsync_WithEventCoordinator_EmitsNodeEvents()
    {
        // Arrange
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("handler1", "SuccessHandler")
            .AddEndNode()
            .AddEdge("start", "handler1")
            .AddEdge("handler1", "end")
            .Build();

        var services = TestServiceProvider.Create();
        var coordinator = new EventCoordinator();
        var context = new GraphContext(
            executionId: "test-exec",
            graph: graph,
            services: services)
        {
            EventCoordinator = coordinator
        };

        var orchestrator = new GraphOrchestrator<GraphContext>(services);
        await using var events = coordinator.CreateChannelInbox(EventChannel.Synchronous);

        // Act
        await orchestrator.ExecuteAsync(context);

        // Assert
        var collectedEvents = await CollectSynchronousEventsAsync(events.Reader, evt => evt is GraphExecutionCompletedEvent);

        var nodeStartedEvents = collectedEvents.OfType<NodeExecutionStartedEvent>().ToList();
        var nodeCompletedEvents = collectedEvents.OfType<NodeExecutionCompletedEvent>().ToList();

        nodeStartedEvents.Should().NotBeEmpty();
        nodeCompletedEvents.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_WithoutEventCoordinator_DoesNotCrash()
    {
        // Arrange
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("handler1", "SuccessHandler")
            .AddEndNode()
            .AddEdge("start", "handler1")
            .AddEdge("handler1", "end")
            .Build();

        var services = TestServiceProvider.Create();
        var context = new GraphContext(
            executionId: "test-exec",
            graph: graph,
            services: services);
        // No EventCoordinator set

        var orchestrator = new GraphOrchestrator<GraphContext>(services);

        // Act & Assert - should not crash when EventCoordinator is null
        await orchestrator.ExecuteAsync(context);
        context.IsComplete.Should().BeTrue();
    }

    [Fact]
    public async Task EventsCarryTheSequenceOfTheJournalEntryTheyReport()
    {
        // Arrange
        var graph = new TestGraphBuilder()
            .AddStartNode()
            .AddHandlerNode("handler1", "SuccessHandler")
            .AddHandlerNode("handler2", "SuccessHandler")
            .AddEndNode()
            .AddEdge("start", "handler1")
            .AddEdge("start", "handler2") // Parallel handlers in same layer
            .AddEdge("handler1", "end")
            .AddEdge("handler2", "end")
            .Build();

        var services = TestServiceProvider.Create();
        var coordinator = new EventCoordinator();
        var context = new GraphContext(
            executionId: "test-exec",
            graph: graph,
            services: services)
        {
            EventCoordinator = coordinator
        };

        var store = new InMemoryGraphJournalStore();
        var orchestrator = new GraphOrchestrator<GraphContext>(services, journalStore: store);
        await using var events = coordinator.CreateChannelInbox(EventChannel.Synchronous);

        // Act
        await orchestrator.ExecuteAsync(context);

        // Assert: every node transition the events report is the journal entry with that sequence.
        var collectedEvents = await CollectSynchronousEventsAsync(events.Reader, evt => evt is GraphExecutionCompletedEvent);
        var journal = await store.ReadAsync("test-exec");

        foreach (var started in collectedEvents.OfType<NodeExecutionStartedEvent>())
            journal[(int)started.JournalSequence!.Value].Should().BeOfType<NodeStartedEntry>()
                .Which.NodePath.Should().Be(started.NodeId);
        foreach (var completed in collectedEvents.OfType<NodeExecutionCompletedEvent>())
            journal[(int)completed.JournalSequence!.Value].Should().BeOfType<NodeSettledEntry>()
                .Which.NodePath.Should().Be(completed.NodeId);
        collectedEvents.OfType<NodeExecutionStartedEvent>().Select(e => e.NodeId).Should().BeEquivalentTo("handler1", "handler2");
        collectedEvents.OfType<NodeExecutionCompletedEvent>().Select(e => e.NodeId).Should().BeEquivalentTo("handler1", "handler2");
        collectedEvents.OfType<GraphExecutionStartedEvent>().Single().JournalSequence.Should().Be(0);
        journal[(int)collectedEvents.OfType<GraphExecutionCompletedEvent>().Single().JournalSequence!.Value]
            .Should().BeOfType<ExecutionEndedEntry>();
    }

    private static async Task<List<Event>> CollectSynchronousEventsAsync(
        System.Threading.Channels.ChannelReader<Event> reader,
        Func<Event, bool>? stopWhen = null,
        int maxCount = int.MaxValue)
    {
        var events = new List<Event>();
        using var cts = new CancellationTokenSource(500);

        try
        {
            await foreach (var evt in reader.ReadAllAsync(cts.Token))
            {
                events.Add(evt);
                if (events.Count >= maxCount || stopWhen?.Invoke(evt) == true)
                    break;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }

        return events;
    }
}
