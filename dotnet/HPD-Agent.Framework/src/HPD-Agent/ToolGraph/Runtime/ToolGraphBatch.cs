using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// The tool calls of one ready set, submitted as one group. A node of a ready set may still be skipped by Graph (a condition, a
/// dependency) when its body starts, so a call is added by its step's handler, once the body is running; the group is submitted when
/// every call node of the set has either added its call or ended without one. A body held back by Graph's concurrency limit does not
/// hold the others: the group goes after a short window, and the late call forms a group of its own.
/// </summary>
internal sealed class ToolGraphBatch(ToolGraphRuntime runtime, int expected, CancellationToken cancellationToken)
{
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(50);

    private readonly object _gate = new();
    private List<(ToolGraphNodeRun Run, TaskCompletionSource<ToolInvocationResult> Source)> _open = [];
    private HashSet<ToolGraphNodeRun> _added = [];
    private int _accounted;
    private int _generation;

    /// <summary>Adds a prepared call; the task completes with its result when its group has finished.</summary>
    public Task<ToolInvocationResult> Add(ToolGraphNodeRun run)
    {
        var source = new TaskCompletionSource<ToolInvocationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        List<(ToolGraphNodeRun, TaskCompletionSource<ToolInvocationResult>)>? ready = null;
        lock (_gate)
        {
            _open.Add((run, source));
            _added.Add(run);
            _accounted++;
            if (_accounted >= expected)
                ready = Take();
            else if (_open.Count == 1)
                _ = Expire(_generation);
        }
        if (ready is not null)
            _ = SubmitAsync(ready);
        return source.Task;
    }

    /// <summary>A call node of the set ended: if it never added a call (it was skipped, or failed before its call), the others need not wait for it.</summary>
    public void Ended(ToolGraphNodeRun run)
    {
        List<(ToolGraphNodeRun, TaskCompletionSource<ToolInvocationResult>)>? ready = null;
        lock (_gate)
        {
            if (_added.Contains(run))
                return;
            _accounted++;
            if (_accounted >= expected && _open.Count != 0)
                ready = Take();
        }
        if (ready is not null)
            _ = SubmitAsync(ready);
    }

    private List<(ToolGraphNodeRun Run, TaskCompletionSource<ToolInvocationResult> Source)> Take()
    {
        var taken = _open;
        _open = [];
        _generation++;
        return taken;
    }

    private async Task Expire(int generation)
    {
        await Task.Delay(Window, CancellationToken.None).ConfigureAwait(false);
        List<(ToolGraphNodeRun, TaskCompletionSource<ToolInvocationResult>)>? ready = null;
        lock (_gate)
        {
            if (generation == _generation && _open.Count != 0)
                ready = Take();
        }
        if (ready is not null)
            await SubmitAsync(ready).ConfigureAwait(false);
    }

    // One group, as the plan layer or the items of an each; at most the plan's concurrency at a time.
    private async Task SubmitAsync(List<(ToolGraphNodeRun Run, TaskCompletionSource<ToolInvocationResult> Source)> calls)
    {
        var kind = calls.All(static call => call.Run.Items.Bound.Count > 0) ? InvocationGroupKind.EachItems : InvocationGroupKind.PlanLayer;
        var size = Math.Max(1, runtime.Compilation.Graph.MaxParallelExecutions ?? calls.Count);
        for (var start = 0; start < calls.Count; start += size)
        {
            var chunk = calls.Skip(start).Take(size).ToList();
            try
            {
                if (runtime.Ended)
                    throw new ToolGraphStepException("not_run", "The execution ended before this step started.");
                // A step that stops the plan cancels the calls still running.
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runtime.StopToken);
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var results = await runtime.Scope.SubmitGroupAsync(
                    kind, [.. chunk.Select(static call => call.Run.Content!)], [.. chunk.Select(static call => call.Run.Link)],
                    runtime.Options.RunConfig, linked.Token).ConfigureAwait(false);
                runtime.LayerTimings.Enqueue(new ToolGraphLayerTiming(kind, chunk.Count, System.Diagnostics.Stopwatch.GetElapsedTime(started)));
                for (var index = 0; index < chunk.Count; index++)
                {
                    if (index < results.Count)
                        chunk[index].Source.TrySetResult(results[index]);
                    else
                        chunk[index].Source.TrySetException(new ToolGraphStepException("not_run", "The call returned no result."));
                }
            }
            catch (Exception error)
            {
                foreach (var (_, source) in chunk)
                    source.TrySetException(error);
            }
        }
    }
}
