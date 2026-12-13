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
        var services = new RunServices(handlers);
        var store = new InMemoryGraphJournalStore();
        var executionId = runtime.PlanId;
        var cancelled = false;
        try
        {
            var context = new GraphContext(executionId, graph, services);
            await new GraphOrchestrator<GraphContext>(services, journalStore: store, readySetExecutor: new ToolGraphReadySetExecutor(runtime))
                .ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception) when (runtime.State.Terminated)
        {
            // A step ended the execution: what ran is reported.
        }
        var journal = await store.ReadAsync(executionId, 0, CancellationToken.None).ConfigureAwait(false);
        return new ToolGraphResultBuilder(runtime, journal, cancelled).Build();
    }

    // The orchestrator finds its handlers through its services; a run supplies its own.
    private sealed class RunServices(IGraphNodeHandler<GraphContext>[] handlers) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IEnumerable<IGraphNodeHandler<GraphContext>>) ? handlers : null;
    }
}
