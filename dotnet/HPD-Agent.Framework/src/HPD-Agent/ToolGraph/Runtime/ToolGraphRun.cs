using System.Text.Json;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Journal;
using HPD.Graph.Core.Orchestration;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Runs a checked plan (048 sections 5 to 7): compiles it, runs the compiled graph with Graph's own runner and the plan's
/// ready-set executor and handlers, and returns the result. Progress is Graph's in-memory journal for now; resuming a plan is 6.7.
/// </summary>
internal static class ToolGraphRun
{
    /// <summary>Runs a plan that has passed plan checking, through the invocation scope of the call that runs it.</summary>
    public static async Task<ToolGraphRunResult> RunAsync(
        JsonElement plan, IToolGraphCatalog catalog, IPlanInvocationScope scope, ToolGraphRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new ToolGraphRunOptions();
        var compilation = ToolGraphCompiler.Compile(plan, catalog, options.Compile);
        var runtime = new ToolGraphRuntime(compilation, catalog, scope, options, options.PlanId ?? Guid.NewGuid().ToString("N"));
        var graph = new GraphConfigCompiler().Compile(compilation.Graph);

        var handlers = new[] { ToolGraphKinds.Call, ToolGraphKinds.Data, ToolGraphKinds.Value, ToolGraphKinds.Choose, ToolGraphKinds.Branch, ToolGraphKinds.Join, ToolGraphKinds.Fallback }
            .Select(name => (IGraphNodeHandler<GraphContext>)new ToolGraphHandler(name, runtime)).ToArray();
        var executor = new ToolGraphReadySetExecutor(runtime);
        // Nested graphs (groups, items, loops) run in orchestrators that find the executor through the services.
        var services = new RunServices(handlers, executor);
        var skips = new ToolGraphSkips();
        var store = new InMemoryGraphJournalStore();
        var executionId = runtime.PlanId;
        var cancelled = false;
        try
        {
            var context = new GraphContext(executionId, graph, services) { EventCoordinator = skips.Coordinator };
            await new GraphOrchestrator<GraphContext>(services, journalStore: store, readySetExecutor: executor)
                .ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception)
        {
            // A step stopped the plan (onError stop) or Graph gave up on it: the journal and the records say how far it got.
        }
        await skips.DisposeAsync().ConfigureAwait(false);
        var journal = await store.ReadAsync(executionId, 0, CancellationToken.None).ConfigureAwait(false);
        return new ToolGraphResultBuilder(runtime, journal, skips, cancelled).Build();
    }

    // The orchestrator finds its handlers through its services; a run supplies its own.
    private sealed class RunServices(IGraphNodeHandler<GraphContext>[] handlers, IGraphReadySetExecutor executor) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IEnumerable<IGraphNodeHandler<GraphContext>>) ? handlers
            : serviceType == typeof(IGraphReadySetExecutor) ? executor
            : null;
    }
}
