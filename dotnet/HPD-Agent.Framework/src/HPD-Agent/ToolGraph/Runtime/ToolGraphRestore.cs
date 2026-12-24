using System.Globalization;
using System.Text.Json;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Journal;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Rebuilds what a plan's handlers knew from its journals when a run is resumed (048 9.10): the result and record of every step that
/// settled, the lists the <c>each</c> steps ran over, why steps were skipped, and whether a call interrupted the plan. Graph restores
/// its own channels from the journal; this restores the state the references of later steps and the result read, which the handlers
/// keep beside the channels. A node that was running when the process died has no settle entry and is not restored: it runs again,
/// or settles <c>effect_unknown</c>, as the executor decides.
/// </summary>
internal static class ToolGraphRestore
{
    /// <summary>Reads the journal of the plan's graph and those of the graphs its groups and fallbacks ran, and restores the run state from them.</summary>
    public static async Task RestoreAsync(ToolGraphRuntime runtime, IGraphJournalStore store, string executionId, ToolGraphPlanLedger ledger, CancellationToken cancellationToken)
    {
        Apply(runtime, await store.ReadAsync(executionId, 0, cancellationToken).ConfigureAwait(false), outerKey: "");
        foreach (var (id, items) in ledger.Inner)
        {
            var entries = await store.ReadAsync(id, 0, cancellationToken).ConfigureAwait(false);
            Apply(runtime, entries, items);
            runtime.RestoredJournals[id] = entries;
        }
    }

    /// <param name="outerKey">The items around the step that held the graph the journal belongs to (<see cref="ToolGraphItems.Key"/>); empty for the plan's graph.</param>
    internal static void Apply(ToolGraphRuntime runtime, IReadOnlyList<GraphJournalEntry> entries, string outerKey)
    {
        var steps = runtime.Compilation.Steps;
        foreach (var settled in entries.OfType<NodeSettledEntry>().OrderBy(static entry => entry.Sequence))
        {
            var (nodeId, indexes, mapLevel) = Parse(settled.NodePath, steps);
            var key = Join(outerKey, indexes);
            var result = ResultOf(settled);

            if (result is NodeExecutionResult.Skipped skipped)
                runtime.Skips.Restore(nodeId, skipped.Reason, skipped.Dependency);
            var outputs = (result as NodeExecutionResult.Success)?.PortOutputs.GetValueOrDefault(0);

            if (!runtime.Nodes.TryGetValue(nodeId, out var node))
                continue;
            switch (node.HandlerName)
            {
                case ToolGraphKinds.Fallback:
                    RestoreFallback(runtime, settled, node, key, outputs);
                    continue;
                case ToolGraphKinds.Call or ToolGraphKinds.Data or ToolGraphKinds.Value or ToolGraphKinds.Group:
                    break;
                default:
                    // A map is the each step itself: its list, its items' steps below. Choose, branch, join and the repeat wrapper hold no result.
                    if (node.Type == NodeKindConfig.Map && mapLevel)
                        RestoreEach(runtime, settled, node, outerKey, outputs);
                    continue;
            }

            var items = new RestoredItems(key);
            switch (settled.Outcome)
            {
                case GraphNodeOutcome.Succeeded when outputs is not null:
                    RestoreSuccess(runtime, nodeId, key, node.HandlerName == ToolGraphKinds.Group, outputs);
                    break;
                case GraphNodeOutcome.Failed:
                    var code = settled.Error?.Code ?? "error";
                    runtime.State.Record(nodeId, items.Items, null, new ToolGraphStepRecord(
                        code == "effect_unknown" ? ToolGraphStatus.EffectUnknown : ToolGraphStatus.Failed, code, settled.Error?.Message ?? "The step failed."));
                    // A plan that was interrupted on purpose and is resumed on purpose goes on; one a crash caught after the interruption stays ended.
                    if (code == "interrupted" && !runtime.Ledger!.Interrupted)
                        runtime.State.Terminate();
                    break;
            }
        }
    }

    // A step that succeeded: its result, or for a continue step the error it settled with; a repeated step's verdict on until.
    private static void RestoreSuccess(ToolGraphRuntime runtime, string nodeId, string key, bool group, IReadOnlyDictionary<string, object> outputs)
    {
        var items = new RestoredItems(key).Items;
        var hasOutput = outputs.TryGetValue(ToolGraphKinds.OutputKey, out var output);
        if (!hasOutput && outputs.TryGetValue(ToolGraphHandler.ErrorKey, out var failure))
        {
            var error = ToolGraphJson.ToElement(failure);
            var code = error.TryGetProperty("code", out var c) ? c.GetString() ?? "error" : "error";
            var message = error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            var written = ToolGraphJson.ToElement(new Dictionary<string, object?> { [ToolGraphHandler.ErrorKey] = error.Clone() });
            runtime.State.Record(nodeId, items, written,
                new ToolGraphStepRecord(code == "effect_unknown" ? ToolGraphStatus.EffectUnknown : ToolGraphStatus.Failed, code, message));
            return;
        }
        JsonElement? value = !group && hasOutput ? ToolGraphJson.ToElement(output) : null;
        runtime.State.Record(nodeId, items, value, new ToolGraphStepRecord(ToolGraphStatus.Succeeded));
        if (outputs.GetValueOrDefault(ToolGraphKinds.DoneKey) is bool done)
            runtime.State.MarkUntil(nodeId, items, done);
    }

    // The recovery node settled: its result is the step's, and the failure it recovered from stays in the record.
    private static void RestoreFallback(ToolGraphRuntime runtime, NodeSettledEntry settled, NodeConfig node, string key, IReadOnlyDictionary<string, object>? outputs)
    {
        if (settled.Outcome != GraphNodeOutcome.Succeeded || outputs is null || node.Config is not { } config ||
            !config.TryGetProperty("step", out var step) || step.GetString() is not { } primary)
            return;
        var items = new RestoredItems(key).Items;
        var failed = runtime.State.RecordOf(primary, items);
        var original = new ToolGraphErrorInfo(failed?.Code ?? "error", failed?.Message ?? "The step failed.");
        if (!outputs.TryGetValue(ToolGraphKinds.OutputKey, out var value))
            return;
        runtime.State.Amend(primary, items, ToolGraphJson.ToElement(value), new ToolGraphStepRecord(ToolGraphStatus.Succeeded, Recovered: original));
        if (outputs.GetValueOrDefault(ToolGraphKinds.DoneKey) is bool done)
            runtime.State.MarkUntil(primary, items, done);
    }

    // An each that settled: only how many items it ran over matters from here on (what later steps read is each item's slot).
    private static void RestoreEach(ToolGraphRuntime runtime, NodeSettledEntry settled, NodeConfig node, string outerKey, IReadOnlyDictionary<string, object>? outputs)
    {
        if (settled.Outcome != GraphNodeOutcome.Succeeded ||
            outputs?.GetValueOrDefault(ToolGraphKinds.ResultsKey) is not System.Collections.ICollection results ||
            node.Config is not { } config || !config.TryGetProperty("as", out var name))
            return;
        var list = ToolGraphJson.ToElement(new List<object?>(Enumerable.Repeat<object?>(null, results.Count)));
        runtime.State.Eaches[outerKey + "|" + settled.NodePath] = new EachRun(list, name.GetString()!);
    }

    // The node's result as the settle's commit holds it, read by the journal: how a value is written is its own affair.
    private static NodeExecutionResult? ResultOf(NodeSettledEntry settled)
    {
        foreach (var write in settled.Commit.Writes)
        {
            if (write.Kind == GraphChannelWriteKind.Set && write.Channel.StartsWith("node_result:", StringComparison.Ordinal) &&
                write.Value?.ToObject() is NodeExecutionResult result)
                return result;
        }
        return null;
    }

    // `a/1/b/2/c` is node c in item 2 of b in item 1 of a. A path ending in the same node as its last container is the
    // inner node of that each (`many/3/many`); a path that only ends in an each node is the map itself.
    private static (string NodeId, List<int> Indexes, bool MapLevel) Parse(string path, ToolGraphStepMap steps)
    {
        var segments = path.Split('/');
        var indexes = new List<int>();
        string? container = null;
        var at = 0;
        while (at + 2 < segments.Length && int.TryParse(segments[at + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            indexes.Add(index);
            container = segments[at];
            at += 2;
        }
        var nodeId = segments[^1];
        var mapLevel = steps.ByNodeId(nodeId) is { Each: true } && container != nodeId;
        return (nodeId, indexes, mapLevel);
    }

    private static string Join(string outerKey, List<int> indexes)
    {
        var own = string.Join('.', indexes);
        return outerKey.Length == 0 ? own : own.Length == 0 ? outerKey : outerKey + "." + own;
    }

    // The slot key of a restored step: the items are only a key for the state, no values are read.
    private sealed class RestoredItems
    {
        public RestoredItems(string key) => Items = key.Length == 0 ? ToolGraphItems.None : new ToolGraphItems(
            [.. key.Split('.').Select(static index => ("", default(JsonElement), int.Parse(index, CultureInfo.InvariantCulture), ""))]);

        public ToolGraphItems Items { get; }
    }
}
