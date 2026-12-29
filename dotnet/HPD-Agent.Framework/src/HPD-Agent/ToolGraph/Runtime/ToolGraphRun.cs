using System.Text.Json;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Journal;
using HPD.Graph.Core.Orchestration;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Runs a checked plan (048 sections 5 to 7): compiles it, runs the compiled graph with Graph's own runner and the plan's
/// ready-set executor and handlers, and returns the result. A run is in memory unless <see cref="ToolGraphRunOptions.Durable"/> is
/// set; a durable run journals through the agent's store and <see cref="ResumeAsync"/> carries it on after the process stopped.
/// </summary>
internal static class ToolGraphRun
{
    /// <summary>Runs a plan that has passed plan checking, through the invocation scope of the call that runs it.</summary>
    public static Task<ToolGraphRunResult> RunAsync(
        JsonElement plan, IToolGraphCatalog catalog, IPlanInvocationScope scope, ToolGraphRunOptions? options = null, CancellationToken cancellationToken = default) =>
        RunCoreAsync(plan, catalog, scope, options ?? new ToolGraphRunOptions(), resume: false, cancellationToken);

    /// <summary>
    /// Carries on a durable plan its process stopped (a crash, a restart): the plan is read from its record and recompiled (the
    /// compiler is deterministic, and Graph refuses a graph that differs from the one that ran), the steps that settled are not run again
    /// (their results come from the journals), a step that was running runs again if its tool is idempotent and settles
    /// <c>effect_unknown</c> if it is not, and the deadline has the active time the plan had left.
    /// </summary>
    public static Task<ToolGraphRunResult> ResumeAsync(
        IToolGraphCatalog catalog, IPlanInvocationScope scope, ToolGraphRunOptions options, CancellationToken cancellationToken = default)
    {
        var durable = options.Durable ?? throw new ArgumentException("Only a durable run can be resumed.", nameof(options));
        using var document = JsonDocument.Parse(durable.Ledger.Record.Plan);
        return RunCoreAsync(document.RootElement.Clone(), catalog, scope, options, resume: true, cancellationToken);
    }

    private static async Task<ToolGraphRunResult> RunCoreAsync(
        JsonElement plan, IToolGraphCatalog catalog, IPlanInvocationScope scope, ToolGraphRunOptions options, bool resume, CancellationToken cancellationToken)
    {
        var durable = options.Durable;
        var compilation = ToolGraphCompiler.Compile(plan, catalog, options.Compile);
        var planId = options.PlanId ?? durable?.Ledger.Record.PlanId ?? Guid.NewGuid().ToString("N");
        var runtime = new ToolGraphRuntime(compilation, catalog, scope, options, planId, durable?.Ledger.Record.StartedAt);
        // The deadline is the plan's own (below), not Graph's: Graph's cannot be paused for an approval wait.
        var deadlineLimit = compilation.Graph.ExecutionTimeout ?? options.Compile.Config.Timeout;
        var (compiled, replays, nodes) = ToolGraphReplays.Neutralize(compilation.Graph with { ExecutionTimeout = null });
        runtime.Replays = replays;
        runtime.Nodes = nodes;
        runtime.Resuming = resume;
        var graph = new GraphConfigCompiler().Compile(compiled);

        runtime.Handlers = [.. new[] { ToolGraphKinds.Call, ToolGraphKinds.Data, ToolGraphKinds.Value, ToolGraphKinds.Group, ToolGraphKinds.Wrap, ToolGraphKinds.Choose, ToolGraphKinds.Branch, ToolGraphKinds.Join, ToolGraphKinds.Fallback }
            .Select(name => (IGraphNodeHandler<GraphContext>)new ToolGraphHandler(name, runtime))];
        var executor = new ToolGraphReadySetExecutor(runtime);
        // Host functions registered for the plan's expressions are Graph's functions too (edge conditions, data steps).
        var services = new RunServices(runtime.Handlers, runtime.Registry.Functions);
        var store = runtime.Store;
        var executionId = durable?.Ledger.Record.OperationId ?? planId;
        var abandon = durable?.Abandon ?? CancellationToken.None;
        var cancelled = false;
        var timedOut = false;
        var suspended = false;
        var abandoned = false;
        var finished = false;
        Exception? failure = null;
        GraphResumeException? cannotResume = null;
        // The active time the plan used before this run: downtime and approval waits are not in it.
        using var deadline = new ToolGraphDeadline(deadlineLimit, cancellationToken, durable?.Ledger.Active ?? TimeSpan.Zero, options.Time);
        runtime.Clock = deadline;
        // Graph does not wait for the steps it cancelled, so one can end after this run has.
        await using var closing = durable?.Ledger;
        var waits = new ToolGraphApprovalWaits(options.Compile.Config.CountApprovalWaits ? null : deadline, options.ApprovalWaiting);
        // Cancelled when the plan ends (deadline, caller's token, a stopping step, or the graph simply returning): an approval one of
        // its calls still has pending is cancelled with it, and that call does not run.
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, runtime.StopToken);
        // A durable plan an inner call interrupted stops where it is, its journals unfinished; the process going away stops it the same way.
        using var interrupt = new CancellationTokenSource();
        if (durable is not null)
            runtime.UseInterrupt(interrupt);
        using var graphToken = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, interrupt.Token, abandon);
        using var watch = scope.WatchApprovalWaits(
            runtime.PlanId,
            async started =>
            {
                await waits.ChangedAsync(started).ConfigureAwait(false);
                // The clock stops for an approval wait: what it used so far is what a restart in the wait must remember.
                if (started)
                    await runtime.CheckpointAsync().ConfigureAwait(false);
            },
            ended.Token,
            durable is null ? null : runtime.OnBodyStartingAsync,
            runtime.OnCallWaiting);
        try
        {
            if (durable is not null)
            {
                if (resume)
                {
                    await ToolGraphRestore.RestoreAsync(runtime, store, executionId, durable.Ledger, graphToken.Token).ConfigureAwait(false);
                    await durable.Ledger.ResumedAsync().ConfigureAwait(false);
                }
                await runtime.CheckpointAsync().ConfigureAwait(false);
            }
            // The plan's deadline (its own timeout, else the default, capped by the host's ceiling) cancels the running calls; inner
            // calls keep their own per-call timeout. Approval waits of the plan's calls pause it unless the host counts them.
            while (true)
            {
                var recorded = durable is null ? [] : await store.ReadAsync(executionId, 0, graphToken.Token).ConfigureAwait(false);
                if (recorded.Count > 0 && recorded[^1] is ExecutionEndedEntry)
                {
                    // The graph had ended before the process stopped: nothing is left to run, the result is read from its journals.
                    finished = true;
                    break;
                }
                var context = new GraphContext(executionId, graph, services) { EventCoordinator = runtime.Skips.Coordinator, OwnerKey = durable?.OwnerKey };
                var orchestrator = new GraphOrchestrator<GraphContext>(services, journalStore: store, readySetExecutor: executor);
                try
                {
                    if (recorded.Count > 0)
                        await WithClaimAsync(() => orchestrator.ResumeAsync(context, graphToken.Token), graphToken.Token).ConfigureAwait(false);
                    else
                        await orchestrator.ExecuteAsync(context, graphToken.Token).ConfigureAwait(false);
                    finished = true;
                    break;
                }
                catch (GraphSuspendedException delayed) when (durable is not null && delayed.Reason == GraphSuspensionReasons.EdgeDelay && delayed.Deadline is { } due)
                {
                    // A long delay of a repeat: the journal holds the suspension and the plan waits it out, with its clock stopped (the wait
                    // is not active time), then carries on from the journal like any resume.
                    deadline.Pause();
                    await runtime.CheckpointAsync().ConfigureAwait(false);
                    var wait = due - DateTimeOffset.UtcNow;
                    if (wait > TimeSpan.Zero)
                        await Task.Delay(wait, graphToken.Token).ConfigureAwait(false);
                    deadline.Resume();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The process going away is not a cancellation; the caller's token is; anything else that cancelled the graph is its deadline
            // (or, for a durable plan, an inner call that interrupted it).
            abandoned = abandon.IsCancellationRequested;
            cancelled = !abandoned && cancellationToken.IsCancellationRequested;
            timedOut = !cancelled && !abandoned && !runtime.State.Terminated && !runtime.Stopped;
        }
        catch (GraphSuspendedException)
        {
            // A delay of 30 seconds or more (a repeat's) of a run that is not durable: the plan ends as suspended.
            suspended = true;
        }
        catch (GraphResumeException resumeFailure) when (durable is not null)
        {
            // The journals cannot carry this plan on (the tools it compiled against changed, a node's version differs): it is over, and
            // saying so is better than a result in which the steps after the stop silently did not run.
            await durable.Ledger.EndAsync(GraphExecutionStatus.Failed, resumeFailure.Code).ConfigureAwait(false);
            cannotResume = resumeFailure;
        }
        catch (Exception exception)
        {
            // A step stopped the plan (onError stop) or Graph gave up on it: the journal and the records say how far it got.
            failure = exception;
        }
        await ended.CancelAsync().ConfigureAwait(false);
        await waits.CloseAsync().ConfigureAwait(false);
        await runtime.Skips.DisposeAsync().ConfigureAwait(false);
        if (cannotResume is not null)
            throw cannotResume;
        if (durable is not null)
        {
            await runtime.CheckpointAsync().ConfigureAwait(false);
            await SettleLedgerAsync(durable.Ledger, runtime, abandoned || suspended, cancelled, timedOut, finished, failure).ConfigureAwait(false);
        }
        var journal = await store.ReadAsync(executionId, 0, CancellationToken.None).ConfigureAwait(false);
        return new ToolGraphResultBuilder(runtime, journal, cancelled, timedOut, suspended || abandoned).Build();
    }

    // What the plan's ledger says when the run is over: the plan is over for good unless the process stopped it, or an inner call interrupted it.
    private static async Task SettleLedgerAsync(
        ToolGraphPlanLedger ledger, ToolGraphRuntime runtime, bool stopped, bool cancelled, bool timedOut, bool finished, Exception? failure)
    {
        try
        {
            if (stopped)
                return;
            if (runtime.State.Terminated && !finished)
                await ledger.InterruptedAsync().ConfigureAwait(false);
            else if (cancelled)
                await ledger.EndAsync(GraphExecutionStatus.Cancelled, "cancelled").ConfigureAwait(false);
            else if (timedOut)
                await ledger.EndAsync(GraphExecutionStatus.Failed, "timeout").ConfigureAwait(false);
            else
                await ledger.EndAsync(failure is null ? GraphExecutionStatus.Succeeded : GraphExecutionStatus.Failed, failure is null ? null : "error").ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The ledger is the plan's own record; a failure to write it must not lose the result of the plan.
        }
    }

    /// <summary>
    /// Runs a resume that finds the execution claimed: a process that crashed holds its claim until the lease runs out. The resume waits
    /// for it (a second at a time, a little longer than the lease), so a restart soon after a crash still resumes the plan.
    /// </summary>
    internal static async Task<T> WithClaimAsync<T>(Func<Task<T>> run, CancellationToken cancellationToken)
    {
        var waited = TimeSpan.Zero;
        var limit = new GraphJournalOptions().Lease + TimeSpan.FromSeconds(5);
        while (true)
        {
            try
            {
                return await run().ConfigureAwait(false);
            }
            catch (GraphExecutionClaimedException) when (waited < limit)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                waited += TimeSpan.FromSeconds(1);
            }
        }
    }
}
