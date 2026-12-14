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

            if (result is { kind: "skipped" } skipped && Enum.TryParse<SkipReason>(skipped.reason, out var reason))
                runtime.Skips.Restore(nodeId, reason, skipped.upstream);

            if (!runtime.Nodes.TryGetValue(nodeId, out var node))
                continue;
            switch (node.HandlerName)
            {
                case ToolGraphKinds.Fallback:
                    RestoreFallback(runtime, settled, node, key, result);
                    continue;
                case ToolGraphKinds.Call or ToolGraphKinds.Data or ToolGraphKinds.Value or ToolGraphKinds.Group:
                    break;
                default:
                    // A map is the each step itself: its list, its items' steps below. Choose, branch, join and the repeat wrapper hold no result.
                    if (node.Type == NodeKindConfig.Map && mapLevel)
                        RestoreEach(runtime, settled, node, outerKey, result);
                    continue;
            }

            var items = new RestoredItems(key);
            switch (settled.Outcome)
            {
                case GraphNodeOutcome.Succeeded when result?.outputs is { } outputs:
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
    private static void RestoreSuccess(ToolGraphRuntime runtime, string nodeId, string key, bool group, JsonElement outputs)
    {
        var items = new RestoredItems(key).Items;
        var hasOutput = outputs.ValueKind == JsonValueKind.Object && outputs.TryGetProperty(ToolGraphKinds.OutputKey, out _);
        if (outputs.ValueKind == JsonValueKind.Object && !hasOutput && outputs.TryGetProperty(ToolGraphHandler.ErrorKey, out var error))
        {
            var code = error.TryGetProperty("code", out var c) ? c.GetString() ?? "error" : "error";
            var message = error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            var written = ToolGraphJson.ToElement(new Dictionary<string, object?> { [ToolGraphHandler.ErrorKey] = error.Clone() });
            runtime.State.Record(nodeId, items, written,
                new ToolGraphStepRecord(code == "effect_unknown" ? ToolGraphStatus.EffectUnknown : ToolGraphStatus.Failed, code, message));
            return;
        }
        JsonElement? value = !group && hasOutput ? outputs.GetProperty(ToolGraphKinds.OutputKey).Clone() : null;
        runtime.State.Record(nodeId, items, value, new ToolGraphStepRecord(ToolGraphStatus.Succeeded));
        if (outputs.ValueKind == JsonValueKind.Object && outputs.TryGetProperty(ToolGraphKinds.DoneKey, out var done) && done.ValueKind is JsonValueKind.True or JsonValueKind.False)
            runtime.State.MarkUntil(nodeId, items, done.GetBoolean());
    }

    // The recovery node settled: its result is the step's, and the failure it recovered from stays in the record.
    private static void RestoreFallback(ToolGraphRuntime runtime, NodeSettledEntry settled, NodeConfig node, string key, ParsedResult? result)
    {
        if (settled.Outcome != GraphNodeOutcome.Succeeded || result?.outputs is not { } outputs || node.Config is not { } config ||
            !config.TryGetProperty("step", out var step) || step.GetString() is not { } primary)
            return;
        var items = new RestoredItems(key).Items;
        var failed = runtime.State.RecordOf(primary, items);
        var original = new ToolGraphErrorInfo(failed?.Code ?? "error", failed?.Message ?? "The step failed.");
        if (!outputs.TryGetProperty(ToolGraphKinds.OutputKey, out var value))
            return;
        runtime.State.Amend(primary, items, value.Clone(), new ToolGraphStepRecord(ToolGraphStatus.Succeeded, Recovered: original));
        if (outputs.TryGetProperty(ToolGraphKinds.DoneKey, out var done) && done.ValueKind is JsonValueKind.True or JsonValueKind.False)
            runtime.State.MarkUntil(primary, items, done.GetBoolean());
    }

    // An each that settled: only how many items it ran over matters from here on (what later steps read is each item's slot).
    private static void RestoreEach(ToolGraphRuntime runtime, NodeSettledEntry settled, NodeConfig node, string outerKey, ParsedResult? result)
    {
        if (settled.Outcome != GraphNodeOutcome.Succeeded || result?.outputs is not { } outputs ||
            !outputs.TryGetProperty(ToolGraphKinds.ResultsKey, out var results) || results.ValueKind != JsonValueKind.Array ||
            node.Config is not { } config || !config.TryGetProperty("as", out var name))
            return;
        var list = ToolGraphJson.ToElement(new List<object?>(Enumerable.Repeat<object?>(null, results.GetArrayLength())));
        runtime.State.Eaches[outerKey + "|" + settled.NodePath] = new EachRun(list, name.GetString()!);
    }

    private sealed record ParsedResult(string kind, JsonElement? outputs, string? reason, string? upstream);

    // The node's result as the settle's commit wrote it: success outputs (port 0), or why it was skipped.
    private static ParsedResult? ResultOf(NodeSettledEntry settled)
    {
        foreach (var write in settled.Commit.Writes)
        {
            if (write.Kind != GraphChannelWriteKind.Set || write.Value is null || !write.Channel.StartsWith("node_result:", StringComparison.Ordinal))
                continue;
            JsonElement json;
            try
            {
                json = write.Value.ToJson();
            }
            catch (InvalidOperationException)
            {
                continue;
            }
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("$nodeResult", out var result) || !result.TryGetProperty("kind", out var kind))
                continue;
            JsonElement? outputs = result.TryGetProperty("ports", out var ports) && ports.TryGetProperty("0", out var zero) ? zero.Clone() : null;
            return new ParsedResult(kind.GetString() ?? "",
                outputs,
                result.TryGetProperty("reason", out var reason) ? reason.GetString() : null,
                result.TryGetProperty("upstream", out var upstream) ? upstream.GetString() : null);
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
