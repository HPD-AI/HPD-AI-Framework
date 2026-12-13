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
internal sealed class ToolGraphReadySetExecutor(ToolGraphRuntime runtime) : IGraphReadySetExecutor
{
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

            var run = new ToolGraphNodeRun(node.Path, node.Node, step, runtime.ItemsOf(node.Path));
            if (node.Node.Type == NodeType.Map)
            {
                if (!TryStartEach(node, run))
                    continue;
            }
            else if (node.Node.HandlerName == ToolGraphKinds.Call)
            {
                Prepare(run, node.Iteration);
                calls.Add(run);
            }
            toRun.Add((node, run));
        }

        var submitted = calls.Where(static call => call.Failure is null).ToList();
        Task? pump = null;
        if (submitted.Count != 0)
            pump = SubmitAsync(submitted, cancellationToken);

        foreach (var (node, run) in toRun)
        {
            runtime.Current = run;
            running.Add(node.RunAsync());
        }
        runtime.Current = null;

        try
        {
            await Task.WhenAll(running).ConfigureAwait(false);
        }
        finally
        {
            if (pump is not null)
                await pump.ConfigureAwait(false);
        }
    }

    // The list an each step runs over: its items are bound by their journal paths.
    private bool TryStartEach(GraphReadyNode node, ToolGraphNodeRun run)
    {
        try
        {
            var config = node.Node.Config!.Value;
            var list = runtime.Binder.Evaluate(JsonNode.Parse(config.GetProperty("each").GetRawText())!, run.Items);
            if (list.ValueKind != JsonValueKind.Array)
                throw new ToolGraphStepException("type_mismatch", $"'{config.GetProperty("each").GetString()}' is not a list.");
            runtime.State.Eaches[node.Path] = new EachRun(list, config.GetProperty("as").GetString()!);
            return true;
        }
        catch (ToolGraphStepException error)
        {
            runtime.State.RecordFailure(run.Step.NodeId, null, new ToolGraphStepRecord(ToolGraphStatus.Failed, error.Code, error.Message));
            node.Block(GraphNodeOutcome.Failed, error.Code, error.Message);
            return false;
        }
    }

    // Binds the arguments and checks them against the tool; a step that cannot be called fails with a clear error before any call.
    private void Prepare(ToolGraphNodeRun run, int attempt)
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
            var item = run.Step.Each ? run.Items.Index : null;
            run.Content = new FunctionCallContent($"{runtime.PlanId}:{run.Path}:{attempt}", name, arguments);
            run.Link = new PlanLink(runtime.PlanId, run.Step.ReportId, item?.ToString(System.Globalization.CultureInfo.InvariantCulture), attempt);
        }
        catch (ToolGraphStepException error)
        {
            run.Failure = error;
        }
    }

    // One group for the calls of the ready set, in node order, as the plan layer or the items of an each; at most the plan's
    // concurrency at a time. A call's task completes when its group has finished.
    private async Task SubmitAsync(List<ToolGraphNodeRun> calls, CancellationToken cancellationToken)
    {
        var sources = calls.Select(static _ => new TaskCompletionSource<ToolInvocationResult>(TaskCreationOptions.RunContinuationsAsynchronously)).ToList();
        for (var index = 0; index < calls.Count; index++)
            calls[index].Call = sources[index].Task;

        var kind = calls.All(static call => call.Step.Each) ? InvocationGroupKind.EachItems : InvocationGroupKind.PlanLayer;
        var size = Math.Max(1, runtime.Compilation.Graph.MaxParallelExecutions ?? calls.Count);
        for (var start = 0; start < calls.Count; start += size)
        {
            var chunk = calls.Skip(start).Take(size).ToList();
            try
            {
                if (runtime.Ended)
                    throw new ToolGraphStepException("not_run", "The execution ended before this step started.");
                var results = await runtime.Scope.SubmitGroupAsync(
                    kind, [.. chunk.Select(static call => call.Content!)], [.. chunk.Select(static call => call.Link)],
                    runtime.Options.RunConfig, cancellationToken).ConfigureAwait(false);
                for (var index = 0; index < chunk.Count; index++)
                {
                    if (index < results.Count)
                        sources[start + index].TrySetResult(results[index]);
                    else
                        sources[start + index].TrySetException(new ToolGraphStepException("not_run", "The call returned no result."));
                }
            }
            catch (Exception error)
            {
                foreach (var source in sources.Skip(start).Take(chunk.Count))
                    source.TrySetException(error);
            }
        }
    }
}
