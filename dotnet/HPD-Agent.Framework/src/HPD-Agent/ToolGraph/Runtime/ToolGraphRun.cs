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
        // The deadline is the plan's own (below), not Graph's: Graph's cannot be paused for an approval wait.
        var deadlineLimit = compilation.Graph.ExecutionTimeout ?? options.Compile.Config.Timeout;
        var graph = new GraphConfigCompiler().Compile(compilation.Graph with { ExecutionTimeout = null });

        runtime.Handlers = [.. new[] { ToolGraphKinds.Call, ToolGraphKinds.Data, ToolGraphKinds.Value, ToolGraphKinds.Group, ToolGraphKinds.Wrap, ToolGraphKinds.Choose, ToolGraphKinds.Branch, ToolGraphKinds.Join, ToolGraphKinds.Fallback }
            .Select(name => (IGraphNodeHandler<GraphContext>)new ToolGraphHandler(name, runtime))];
        var executor = new ToolGraphReadySetExecutor(runtime);
        // Host functions registered for the plan's expressions are Graph's functions too (edge conditions, data steps).
        var services = new RunServices(runtime.Handlers, runtime.Registry.Functions);
        var store = new InMemoryGraphJournalStore();
        var executionId = runtime.PlanId;
        var cancelled = false;
        var timedOut = false;
        var suspended = false;
        using var deadline = new ToolGraphDeadline(deadlineLimit, cancellationToken);
        var waits = new ToolGraphApprovalWaits(options.Compile.Config.CountApprovalWaits ? null : deadline, options.ApprovalWaiting);
        // Cancelled when the plan ends (deadline, caller's token, a stopping step, or the graph simply returning): an approval one of
        // its calls still has pending is cancelled with it, and that call does not run.
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, runtime.StopToken);
        using var watch = scope.WatchApprovalWaits(runtime.PlanId, waits.ChangedAsync, ended.Token);
        try
        {
            // The plan's deadline (its own timeout, else the default, capped by the host's ceiling) cancels the running calls; inner
            // calls keep their own per-call timeout. Approval waits of the plan's calls pause it unless the host counts them.
            var context = new GraphContext(executionId, graph, services) { EventCoordinator = runtime.Skips.Coordinator };
            await new GraphOrchestrator<GraphContext>(services, journalStore: store, readySetExecutor: executor)
                .ExecuteAsync(context, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The caller's token is a cancellation; anything else that cancelled the graph is its deadline.
            cancelled = cancellationToken.IsCancellationRequested;
            timedOut = !cancelled && !runtime.Stopped;
        }
        catch (GraphSuspendedException)
        {
            // A delay of 30 seconds or more (a repeat's) is journaled and the execution suspends until its deadline; resuming a plan is 6.7.
            suspended = true;
        }
        catch (Exception)
        {
            // A step stopped the plan (onError stop) or Graph gave up on it: the journal and the records say how far it got.
        }
        await ended.CancelAsync().ConfigureAwait(false);
        await waits.CloseAsync().ConfigureAwait(false);
        await runtime.Skips.DisposeAsync().ConfigureAwait(false);
        var journal = await store.ReadAsync(executionId, 0, CancellationToken.None).ConfigureAwait(false);
        return new ToolGraphResultBuilder(runtime, journal, cancelled, timedOut, suspended).Build();
    }
}
