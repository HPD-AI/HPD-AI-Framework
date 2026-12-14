using System.Collections.Concurrent;
using FluentAssertions;
using HPD.Events;
using HPD.Events.Core;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Graph.Tests.Orchestration;

/// <summary>
/// Loops that repeat on an unchanged output, skip events for dependents of a failure, and the ready-set executor of
/// nested graphs.
/// </summary>
public class RuntimeFixTests
{
    private readonly ConcurrentDictionary<string, int> _runs = new();

    /// <summary>Returns <c>{"state": states[call]}</c>, the last state once they run out; or fails.</summary>
    private sealed class Step(string name, ConcurrentDictionary<string, int> runs, string[]? states = null, bool fails = false)
        : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => name;

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            var call = runs.AddOrUpdate(name, 1, (_, count) => count + 1);
            if (fails)
                return Task.FromResult<NodeExecutionResult>(new NodeExecutionResult.Failure(
                    new InvalidOperationException($"{name} failed"), ErrorSeverity.Fatal, false, TimeSpan.Zero));
            var state = states is null ? name : states[Math.Min(call, states.Length) - 1];
            return Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                new Dictionary<string, object> { ["state"] = state }, TimeSpan.Zero, new NodeExecutionMetadata()));
        }
    }

    private static readonly string[] Polls = ["Running", "Running", "Running", "Done"];

    // wait -> check; check -> wait while the state is not Done (the loop); check -> done when it is.
    internal static Abstractions.Graph.Graph PollLoop(bool followUnchanged, int? maxTraversals = null, TimeSpan? delay = null) =>
        new GraphBuilder().WithName("poll").WithMaxIterations(20)
            .AddHandlerNode("wait", "wait", "wait")
            .AddHandlerNode("check", "check", "check")
            .AddHandlerNode("done", "done", "done")
            .Start("wait")
            .AddEdge("wait", "check")
            .AddEdge("check", "wait", edge =>
            {
                edge.When(Expression.Operator("notEquals", Expression.Path("state"), Expression.Constant("Done")));
                if (followUnchanged)
                    edge.FollowUnchangedOutput();
                if (maxTraversals is { } limit)
                    edge.WithMaxTraversals(limit);
                if (delay is { } wait)
                    edge.WithDelay(wait);
            })
            .AddEdge("check", "done", edge => edge.When(Expression.Operator("equals", Expression.Path("state"), Expression.Constant("Done"))))
            .Build();

    private IServiceProvider Services(params IGraphNodeHandler<GraphContext>[] handlers)
    {
        var services = new ServiceCollection();
        foreach (var handler in handlers)
            services.AddSingleton(handler);
        return services.BuildServiceProvider();
    }

    private IServiceProvider PollServices(string[] states) =>
        Services(new Step("wait", _runs), new Step("check", _runs, states), new Step("done", _runs));

    private static async Task<GraphContext> RunAsync(Abstractions.Graph.Graph graph, IServiceProvider services,
        IEventCoordinator? coordinator = null, IGraphReadySetExecutor? executor = null)
    {
        var context = new GraphContext(Guid.NewGuid().ToString(), graph, services) { EventCoordinator = coordinator };
        await new GraphOrchestrator<GraphContext>(services, readySetExecutor: executor).ExecuteAsync(context);
        return context;
    }

    // ===== 1. A loop on an unchanged output =====

    [Fact]
    public async Task ByDefault_ALoopEdgeIsNotFollowedWhenItsSourcesOutputIsUnchanged()
    {
        await RunAsync(PollLoop(followUnchanged: false), PollServices(Polls));

        _runs["check"].Should().Be(2, "the second Running is the same output as the first, so the loop stops");
        _runs.Should().NotContainKey("done");
    }

    [Fact]
    public async Task FollowingUnchangedOutput_RepeatsUntilDone()
    {
        await RunAsync(PollLoop(followUnchanged: true), PollServices(Polls));

        _runs["check"].Should().Be(4);
        _runs["wait"].Should().Be(4);
        _runs["done"].Should().Be(1);
    }

    [Fact]
    public async Task FollowingUnchangedOutput_IsStillBoundedByMaxTraversals()
    {
        await RunAsync(PollLoop(followUnchanged: true, maxTraversals: 2), PollServices(["Running"]));

        _runs["check"].Should().Be(3, "the first pass and two traversals");
        _runs.Should().NotContainKey("done");
    }

    [Fact]
    public async Task FollowingUnchangedOutput_RespectsTheEdgesDelay()
    {
        var started = DateTimeOffset.UtcNow;

        await RunAsync(PollLoop(followUnchanged: true, delay: TimeSpan.FromMilliseconds(100)), PollServices(Polls));

        _runs["done"].Should().Be(1);
        (DateTimeOffset.UtcNow - started).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(300), "three traversals wait 100 ms each");
    }

    [Fact]
    public void FollowUnchangedOutputRoundTripsThroughConfig()
    {
        var graph = PollLoop(followUnchanged: true);
        var json = System.Text.Json.JsonSerializer.Serialize(new Core.Config.GraphConfigExporter().Export(graph),
            Abstractions.Serialization.GraphJsonUtilities.DefaultOptions);

        json.Should().Contain("\"followUnchangedOutput\":true");
        var reloaded = new Core.Config.GraphConfigCompiler().Compile(
            System.Text.Json.JsonSerializer.Deserialize<Abstractions.Config.GraphConfig>(json, Abstractions.Serialization.GraphJsonUtilities.DefaultOptions)!);
        reloaded.Edges.Single(edge => edge.From == "check" && edge.To == "wait").FollowUnchangedOutput.Should().BeTrue();
        reloaded.Edges.Single(edge => edge.From == "wait").FollowUnchangedOutput.Should().BeFalse();
        graph.ComputeStructureHash().Should().NotBe(PollLoop(followUnchanged: false).ComputeStructureHash());
    }

    // ===== 2. A skip event for every dependent of a failure =====

    [Fact]
    public async Task ANodeSkippedForAFailedAncestorRaisesASkipEvent()
    {
        using var coordinator = new EventCoordinator();
        var events = new ConcurrentQueue<Event>();
        using var subscription = coordinator.SubscribeAny(evt =>
        {
            events.Enqueue(evt);
            return ValueTask.CompletedTask;
        });
        var graph = new GraphBuilder().WithName("failing")
            .AddHandlerNode("bad", "bad", "bad", node => node.WithErrorPolicy(ErrorPropagationPolicy.SkipDependents()))
            .AddHandlerNode("next", "next", "next")
            .AddHandlerNode("last", "last", "last")
            .Start("bad")
            .From("bad").To("next").Done()
            .From("next").To("last").Done()
            .Build();

        await RunAsync(graph, Services(new Step("bad", _runs, fails: true), new Step("next", _runs), new Step("last", _runs)), coordinator);
        await Task.Delay(50);

        foreach (var node in new[] { "next", "last" })
        {
            var skipped = events.OfType<NodeSkippedEvent>().Should().ContainSingle(evt => evt.NodeId == node).Which;
            skipped.Code.Should().Be(SkipReason.DependencyFailed);
            skipped.Dependency.Should().Be("bad");
        }
    }

    /// <summary>Blocks one node as skipped and runs the rest.</summary>
    private sealed class Blocking(string blocked) : IGraphReadySetExecutor
    {
        public Task ExecuteAsync(GraphReadySet readySet, CancellationToken cancellationToken) =>
            Task.WhenAll(readySet.Nodes.Select(node =>
            {
                if (node.NodeId != blocked)
                    return node.RunAsync();
                node.Block(Abstractions.Journal.GraphNodeOutcome.Skipped, "held", "held by the executor");
                return Task.CompletedTask;
            }));
    }

    [Fact]
    public async Task EverySkipRaisesASkipEvent_AManualOneToo()
    {
        using var coordinator = new EventCoordinator();
        var events = new ConcurrentQueue<Event>();
        using var subscription = coordinator.SubscribeAny(evt =>
        {
            events.Enqueue(evt);
            return ValueTask.CompletedTask;
        });
        var graph = new GraphBuilder().WithName("manual")
            .AddHandlerNode("first", "first", "first")
            .AddHandlerNode("held", "held", "held")
            .AddHandlerNode("never", "never", "never")
            .Start("first")
            .From("first").To("held").Done()
            .From("first").To("never").When(Expression.Constant(false)).Done()
            .Build();

        await RunAsync(graph, Services(new Step("first", _runs), new Step("held", _runs), new Step("never", _runs)),
            coordinator, new Blocking("held"));
        await Task.Delay(50);

        var skips = events.OfType<NodeSkippedEvent>().ToDictionary(evt => evt.NodeId);
        skips.Keys.Should().BeEquivalentTo(["held", "never"]);
        skips["held"].Code.Should().Be(SkipReason.ManualSkip);
        skips["held"].Dependency.Should().BeNull();
        skips["never"].Code.Should().Be(SkipReason.ConditionNotMet);
        skips["never"].PotentialSourceNodes.Should().Equal("first");
        events.OfType<NodeExecutionCompletedEvent>().Where(evt => evt.Result is NodeExecutionResult.Skipped)
            .Select(evt => evt.NodeId).Should().BeEquivalentTo(["held", "never"], "each skip is reported once by each event");
    }

    private sealed class Denies : HPD.Graph.Abstractions.Execution.INodeApprover
    {
        public Task<NodeApprovalDecision> RequestAsync(NodeApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new NodeApprovalDecision(false, "not today"));
    }

    private sealed class SkipsItself(string name) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => name;

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default) =>
            Task.FromResult<NodeExecutionResult>(new NodeExecutionResult.Skipped(SkipReason.OptionalAndTimedOut, "gave up"));
    }

    [Fact]
    public async Task ADeniedApprovalAndASkipAHandlerReturns_EachRaiseOneSkipEvent()
    {
        using var coordinator = new EventCoordinator();
        var events = new ConcurrentQueue<Event>();
        using var subscription = coordinator.SubscribeAny(evt =>
        {
            events.Enqueue(evt);
            return ValueTask.CompletedTask;
        });
        var graph = new GraphBuilder().WithName("both")
            .AddHandlerNode("first", "first", "first")
            .AddHandlerNode("asked", "asked", "asked", node => node.RequiresApproval("Go?"))
            .AddHandlerNode("optional", "optional", "optional")
            .Start("first")
            .From("first").To("asked", "optional").Done()
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("first", _runs));
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("asked", _runs));
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(new SkipsItself("optional"));
        services.AddSingleton<HPD.Graph.Abstractions.Execution.INodeApprover>(new Denies());

        await RunAsync(graph, services.BuildServiceProvider(), coordinator);
        await Task.Delay(50);

        var asked = events.OfType<NodeSkippedEvent>().Should().ContainSingle(evt => evt.NodeId == "asked").Which;
        (asked.Code, asked.Reason, asked.Dependency).Should().Be((SkipReason.ManualSkip, "not today", (string?)null));
        var optional = events.OfType<NodeSkippedEvent>().Should().ContainSingle(evt => evt.NodeId == "optional").Which;
        (optional.Code, optional.Reason).Should().Be((SkipReason.OptionalAndTimedOut, "gave up"));
        events.OfType<NodeExecutionCompletedEvent>().Where(evt => evt.Result is NodeExecutionResult.Skipped)
            .Select(evt => evt.NodeId).Should().BeEquivalentTo(["asked", "optional"]);
    }

    // ===== 3. Nested graphs use the outer executor =====

    /// <summary>Runs every body directly, noting the graph path of each ready set.</summary>
    private sealed class Recording : IGraphReadySetExecutor
    {
        public ConcurrentQueue<string> Paths { get; } = new();

        public Task ExecuteAsync(GraphReadySet readySet, CancellationToken cancellationToken)
        {
            Paths.Enqueue(readySet.GraphPath);
            return DefaultGraphReadySetExecutor.Instance.ExecuteAsync(readySet, cancellationToken);
        }
    }

    [Fact]
    public async Task ANestedGraphUsesTheExecutorGivenToTheOuterOrchestrator()
    {
        var inner = new GraphBuilder().WithName("inner").AddHandlerNode("inside", "inside", "inside").Start("inside").Build();
        var graph = new GraphBuilder().WithName("outer")
            .AddHandlerNode("first", "first", "first")
            .AddSubGraphNode("sub", "sub", inner)
            .Start("first")
            .From("first").To("sub").Done()
            .Build();
        var executor = new Recording();

        await RunAsync(graph, Services(new Step("first", _runs), new Step("inside", _runs)), executor: executor);

        _runs["inside"].Should().Be(1);
        executor.Paths.Should().Contain(path => path.Contains("sub"), "the sub-graph's ready sets go to the outer executor");
    }

    [Fact]
    public async Task AnExecutorGivenToTheConstructorComesBeforeOneTheServiceProviderHas()
    {
        var registered = new Recording();
        var given = new Recording();
        var inner = new GraphBuilder().WithName("inner").AddHandlerNode("inside", "inside", "inside").Start("inside").Build();
        var graph = new GraphBuilder().WithName("outer").AddSubGraphNode("sub", "sub", inner).Start("sub").Build();
        var services = new ServiceCollection();
        services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("inside", _runs));
        services.AddSingleton<IGraphReadySetExecutor>(registered);
        var provider = services.BuildServiceProvider();

        await RunAsync(graph, provider, executor: given);

        given.Paths.Should().Contain(path => path.Contains("sub"));
        registered.Paths.Should().BeEmpty();

        // Without one given, the registered executor runs the outer graph and the nested one.
        await RunAsync(graph, provider);
        registered.Paths.Should().Contain(path => path.Contains("sub"));
    }
}
