using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Middleware;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Journal;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Starts the bodies of each ready set of a plan (048 section 5, 9.1). The tool steps of one ready set are bound, checked against
/// their tools' contracts and submitted as <b>one group</b> to the invocation coordinator, so permission, middleware, the lane and
/// the body budget treat them as they treat the calls of one model response; the steps then run as Graph nodes that wait for their
/// call. Every node of the set is run, or blocked: a plan that has ended is not admitted further (048 9.10).
/// </summary>
/// <remarks>
/// <para>
/// The join rule (a step runs only when everything it waits for succeeded) is Graph's (<see cref="NodeJoin.AllSucceeded"/>, set by
/// the compiler); this executor does not decide it.
/// </para>
/// <para>
/// The items of an <c>each</c> run as nested graphs of their own, so each reaches this executor as a ready set of its own: it
/// is a group of one with kind <see cref="InvocationGroupKind.EachItems"/> and an item id, not one group of all the items.
/// </para>
/// </remarks>
internal sealed class ToolGraphReadySetExecutor(ToolGraphRuntime runtime, ToolGraphItems outer, int attemptBase) : IGraphReadySetExecutor
{
    public ToolGraphReadySetExecutor(ToolGraphRuntime runtime) : this(runtime, ToolGraphItems.None, 0)
    {
    }

    public async Task ExecuteAsync(GraphReadySet readySet, CancellationToken cancellationToken)
    {
        var running = new List<Task>();
        var calls = new List<ToolGraphNodeRun>();
        var ended = runtime.Ended;
        var toRun = new List<(GraphReadyNode Node, ToolGraphNodeRun? Run)>();

        foreach (var node in readySet.Nodes)
        {
            var step = runtime.Compilation.Steps.ByNodeId(node.NodeId);
            if (ended)
            {
                node.Block(GraphNodeOutcome.Skipped, "not_run", "The execution ended before this step started.");
                continue;
            }
            if (step is null || node.Node.HandlerName is ToolGraphKinds.Choose or ToolGraphKinds.Branch or ToolGraphKinds.Join or ToolGraphKinds.Fallback)
            {
                toRun.Add((node, null));
                continue;
            }

            // A node the journal already holds a start for ran before the process stopped: this is a new attempt (one more for every resume, so
            // a step that was replayed and stopped again does not repeat the call id of its first replay).
            var run = new ToolGraphNodeRun(node.Path, node.Node, step, runtime.ItemsOf(node.Path, outer))
            {
                Attempt = attemptBase + node.Iteration + (node.Resumed && node.Node.HandlerName == ToolGraphKinds.Call ? runtime.Ledger?.Resumes ?? 1 : 0),
                Iteration = node.Iteration
            };
            if (node.Node.Type == NodeType.Map)
            {
                if (!TryStartEach(node, run))
                    continue;
            }
            else if (node.Node.HandlerName == ToolGraphKinds.Call)
            {
                Prepare(run);
                if (run.Content is not null)
                    runtime.Calls[run.Content.CallId] = run;
                if (runtime.Ledger is not null)
                {
                    run.EffectKey = ToolGraphPlanLedger.EffectKey(readySet.ExecutionId, node.Path, node.Iteration);
                    if (node.Resumed)
                        Replay(run, node);
                }
                calls.Add(run);
            }
            toRun.Add((node, run));
        }

        // A call is submitted by its handler once the body runs: Graph may still skip a node of the set when it starts.
        var batch = new ToolGraphBatch(runtime, calls.Count, cancellationToken);
        foreach (var call in calls)
            call.Batch = batch;

        foreach (var (node, run) in toRun)
        {
            runtime.Current = run;
            Task started = node.RunAsync();
            if (run is not null && calls.Contains(run))
                started = started.ContinueWith(_ => batch.Ended(run), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            running.Add(started);
        }
        runtime.Current = null;
        await Task.WhenAll(running).ConfigureAwait(false);
        await runtime.CheckpointAsync().ConfigureAwait(false);
    }

    // A call that was running when the process stopped. Its node's replay policy decides (Graph is told every node is idempotent: it cannot
    // tell a call that started its body from one that never got that far). If the body never started there is no effect to be unknown, and
    // the call runs as if it were new; if it did, an idempotent step runs again and any other settles effect_unknown, and is not called.
    private void Replay(ToolGraphNodeRun run, GraphReadyNode node)
    {
        if (run.Failure is not null || runtime.Replays.GetValueOrDefault(node.NodeId) != NodeReplayPolicy.Never)
            return;
        if (runtime.Ledger!.EffectStarted.Contains(run.EffectKey!))
            run.Failure = new ToolGraphStepException("effect_unknown",
                "The step was running when the plan stopped, and it may have taken effect. It is not run again because its tool is not safe to repeat.");
    }

    // The list an each step runs over: its items are bound by their journal paths.
    private bool TryStartEach(GraphReadyNode node, ToolGraphNodeRun run)
    {
        try
        {
            var config = node.Node.Config!.Value;
            var each = config.GetProperty("each");
            // A list written in the plan is data: nothing in it is evaluated.
            var list = each.ValueKind == JsonValueKind.Array ? each.Clone() : runtime.Binder.Evaluate(JsonNode.Parse(each.GetRawText())!, run.Items);
            if (list.ValueKind != JsonValueKind.Array)
                throw new ToolGraphStepException("type_mismatch", $"'{each.GetString()}' is not a list.");
            runtime.State.Eaches[ToolGraphRuntime.EachKey(outer, node.Path)] = new EachRun(list, config.GetProperty("as").GetString()!);
            return true;
        }
        catch (ToolGraphStepException error)
        {
            runtime.State.Record(run.Step.NodeId, run.Items, null, new ToolGraphStepRecord(ToolGraphStatus.Failed, error.Code, error.Message));
            node.Block(GraphNodeOutcome.Failed, error.Code, error.Message);
            return false;
        }
    }

    // Binds the arguments and checks them against the tool; a step that cannot be called fails with a clear error before any call.
    private void Prepare(ToolGraphNodeRun run)
    {
        var config = run.Node.Config!.Value;
        try
        {
            var name = config.GetProperty("tool").GetString()!;
            var tool = runtime.Catalog.Find(name) ?? throw new ToolGraphStepException("unknown_tool", $"'{name}' is not an available tool.");
            var args = config.TryGetProperty("args", out var written) ? JsonNode.Parse(written.GetRawText()) : null;
            var bound = runtime.Binder.Bind(args, run.Items);
            if (ToolGraphArguments.Check(tool, bound) is { Count: > 0 } problems)
                throw new ToolGraphStepException("invalid_arguments", $"{name}: {string.Join("; ", problems)}");

            var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (bound.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in bound.EnumerateObject())
                    arguments[property.Name] = property.Value.Clone();
            }
            var item = run.Items.Bound.Count == 0 ? null : run.Items.Key;
            run.Content = new FunctionCallContent($"{runtime.PlanId}:{run.Path}:{run.Items.Key}:{run.Attempt}", name, arguments);
            run.Link = new PlanLink(runtime.PlanId, run.Step.ReportId, item, run.Attempt);
        }
        catch (ToolGraphStepException error)
        {
            run.Failure = error;
        }
    }
}
