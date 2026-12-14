using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Journal;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Builds the result of a run (048 section 7): the one flat <c>steps</c> list, in plan order, from what the handlers recorded and
/// what Graph's journal says about the nodes that never ran (skipped, or not started). A result never exposes another step's output
/// except through <c>show</c>.
/// </summary>
internal sealed class ToolGraphResultBuilder(ToolGraphRuntime runtime, IReadOnlyList<GraphJournalEntry> journal, bool cancelled, bool timedOut, bool suspended)
{
    private readonly ToolGraphStepMap _steps = runtime.Compilation.Steps;
    private readonly ToolGraphRunState _state = runtime.State;
    private readonly ToolGraphSkips skips = runtime.Skips;

    // The plan's own journal first, then those of the graphs groups and fallbacks ran, in the order they finished: the last settle wins.
    private readonly List<NodeSettledEntry> _settled =
        [.. journal.OfType<NodeSettledEntry>().OrderBy(static entry => entry.Sequence),
         .. runtime.RestoredJournals.Values.SelectMany(static sub => sub.OfType<NodeSettledEntry>().OrderBy(static entry => entry.Sequence)),
         .. runtime.SubJournals.SelectMany(static sub => sub.OfType<NodeSettledEntry>().OrderBy(static entry => entry.Sequence))];

    public ToolGraphRunResult Build()
    {
        var results = _steps.Entries.Select(Result).ToList();
        var reason = cancelled ? ToolGraphRunReason.Cancelled
            : timedOut ? ToolGraphRunReason.Timeout
            : suspended ? ToolGraphRunReason.Suspended
            : runtime.State.Terminated ? ToolGraphRunReason.Interrupted
            : runtime.Stopped ? ToolGraphRunReason.Stopped
            : null;
        return new ToolGraphRunResult(Overall(results), results, runtime.Compilation.Schedule, [])
        {
            Reason = reason,
            LayerTimings = [.. runtime.LayerTimings]
        };
    }

    // completed: nothing failed and nothing was left unrun; partial: some succeeded; failed: nothing did. A cancelled run is cancelled.
    private string Overall(List<ToolGraphStepResult> results)
    {
        if (cancelled || runtime.State.Terminated)
            return ToolGraphRunStatus.Cancelled;
        var problems = results.Any(static r => r.Status is ToolGraphStatus.Failed or ToolGraphStatus.NotRun or ToolGraphStatus.EffectUnknown ||
            r is { Status: ToolGraphStatus.Skipped, Reason: "dependency_failed" or "dependency_skipped" });
        if (!problems)
            return ToolGraphRunStatus.Completed;
        return results.Any(static r => r.Status == ToolGraphStatus.Succeeded) ? ToolGraphRunStatus.Partial : ToolGraphRunStatus.Failed;
    }

    // The settle of a node of the plan's own graphs (not one of an item): the last path segment is the node id.
    private NodeSettledEntry? SettleOf(string nodeId) => _settled.LastOrDefault(entry => Last(entry.NodePath) == nodeId && !IsItem(entry.NodePath));

    private static string Last(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static bool IsItem(string path)
    {
        var segments = path.Split('/');
        return segments.Length >= 3 && int.TryParse(segments[^2], out _);
    }

    private ToolGraphStepResult Result(ToolGraphStepEntry entry)
    {
        var settle = SettleOf(entry.NodeId);
        if (entry.Kind == ToolGraphStepKind.Choose)
            return ChooseResult(entry, settle);

        string status;
        string? reason = null;
        ToolGraphErrorInfo? error = null;
        ToolGraphIterations? iterations = null;
        var slots = _state.SlotsOf(entry.NodeId);

        if (entry.Each)
            (status, reason, error, iterations) = EachOutcome(entry, settle, slots);
        else if (slots.Count != 0)
            (status, reason, error, iterations) = RunOutcome(entry, slots);
        else if (settle is { Outcome: GraphNodeOutcome.Succeeded })
            status = ToolGraphStatus.Succeeded;
        else
            (status, reason, error) = Unsettled(entry, settle);

        JsonElement? output = null;
        if (status == ToolGraphStatus.Succeeded && runtime.Compilation.Show.TryGetValue(entry.NodeId, out var show) && Select(entry, show) is { } selected)
            output = selected;
        return new ToolGraphStepResult(entry.ReportId, entry.Id, entry.Index, entry.Id is null && entry.Index is null ? entry.Path : null,
            status, reason, error, null, iterations, output);
    }

    // A step that has no record of a run: Graph skipped it, or it never started (the execution ended, stopped or timed out).
    private (string Status, string? Reason, ToolGraphErrorInfo? Error) Unsettled(ToolGraphStepEntry entry, NodeSettledEntry? settle)
    {
        if (settle is null)
            return (ToolGraphStatus.NotRun, "not_run", null);
        switch (settle.Outcome)
        {
            case GraphNodeOutcome.Skipped:
                var reason = ReasonOf(settle);
                if (reason == "dependency_skipped" && entry.Place == ToolGraphStepPlace.Branch && GateSettle(entry) is { } gate && gate.Outcome == GraphNodeOutcome.Skipped)
                    reason = ReasonOf(gate);
                if (reason == "not_run" || runtime.State.Terminated && reason.StartsWith("dependency_", StringComparison.Ordinal))
                    return (ToolGraphStatus.NotRun, "not_run", null);
                return (ToolGraphStatus.Skipped, reason, null);
            case GraphNodeOutcome.Cancelled:
                var cut = timedOut ? "timeout" : "cancelled";
                return (ToolGraphStatus.Failed, cut, new ToolGraphErrorInfo(cut, timedOut ? "The plan's time limit passed while the step ran." : "The step was cancelled."));
            default:
                var code = settle.Error?.Code ?? (settle.Error?.Type?.Contains("Timeout", StringComparison.Ordinal) == true ? "timeout" : "error");
                return (ToolGraphStatus.Failed, code, new ToolGraphErrorInfo(code, settle.Error?.Message ?? "The step failed."));
        }
    }

    private NodeSettledEntry? GateSettle(ToolGraphStepEntry entry) =>
        entry.ParentPath is { } parent && entry.Branch is { } branch && _steps.ByPath(parent) is { BranchNodeIds: { } gates } ? SettleOf(gates[branch]) : null;

    // Graph's skip reasons as stable result reasons; a node the executor blocked is a step that did not start.
    private string ReasonOf(NodeSettledEntry settle) => settle.Error?.Code == "not_run" ? "not_run" : skips.Of(Last(settle.NodePath))?.Reason switch
    {
        SkipReason.ConditionNotMet => "condition_false",
        SkipReason.DependencyFailed => "dependency_failed",
        SkipReason.DependencySkipped => "dependency_skipped",
        SkipReason.ManualSkip => "not_run",
        null => "skipped",
        var other => other.ToString()!
    };

    private ToolGraphStepResult ChooseResult(ToolGraphStepEntry entry, NodeSettledEntry? settle)
    {
        string status;
        string? reason = null;
        ToolGraphErrorInfo? error = null;
        int? branch = null;
        if (settle is { Outcome: GraphNodeOutcome.Succeeded })
        {
            status = ToolGraphStatus.Succeeded;
            var gates = entry.BranchNodeIds!;
            for (var index = 0; index < gates.Count; index++)
            {
                if (SettleOf(gates[index]) is { Outcome: GraphNodeOutcome.Succeeded })
                {
                    branch = index;
                    break;
                }
            }
        }
        else
        {
            (status, reason, error) = Unsettled(entry, settle);
        }
        return new ToolGraphStepResult(entry.ReportId, entry.Id, entry.Index, entry.Id is null && entry.Index is null ? entry.Path : null,
            status, reason, error, branch);
    }

    // A call cut short by the plan's deadline is a timeout.
    private string CodeOf(ToolGraphStepRecord record) => timedOut && record.Code == "cancelled" ? "timeout" : record.Code ?? "error";

    // The runs of a step that is not an each: one slot, or one per item of the eaches around it (a group's step, a fallback's).
    private (string Status, string? Reason, ToolGraphErrorInfo? Error, ToolGraphIterations? Iterations) RunOutcome(
        ToolGraphStepEntry entry, IReadOnlyList<(string Key, ToolGraphRunState.Slot Slot)> slots)
    {
        var records = slots.Select(static pair => pair.Slot.Record).OfType<ToolGraphStepRecord>().ToList();
        var bad = records.FirstOrDefault(static record => record.Status is ToolGraphStatus.Failed or ToolGraphStatus.EffectUnknown);
        var recovered = records.FirstOrDefault(static record => record.Recovered is not null);
        var last = records.LastOrDefault();
        ToolGraphIterations? iterations = null;
        if (entry.Repeat && slots.Count == 1 && slots[0].Slot.Runs is > 0 and var runs)
        {
            var failedRun = bad is not null;
            iterations = new ToolGraphIterations(runs, failedRun ? runs - 1 : runs, failedRun ? [runs - 1] : []);
        }
        if (bad is not null)
            return (bad.Status, CodeOf(bad), new ToolGraphErrorInfo(CodeOf(bad), bad.Message ?? "The step failed."), iterations);
        if (recovered?.Recovered is { } was)
            return (ToolGraphStatus.Succeeded, "fallback", was, iterations);
        if (iterations is not null && last is not null)
        {
            var reason = last.UntilHeld == true ? "until_held" : iterations.Count >= entry.RepeatMax ? "max_reached" : suspended ? "suspended" : "loop_ended";
            return (ToolGraphStatus.Succeeded, reason, null, iterations);
        }
        return (ToolGraphStatus.Succeeded, null, null, null);
    }

    // Each item that ran has a slot (its index is the last number of its key); an item that never ran, or failed, is listed in failed.
    private (string Status, string? Reason, ToolGraphErrorInfo? Error, ToolGraphIterations? Iterations) EachOutcome(
        ToolGraphStepEntry entry, NodeSettledEntry? settle, IReadOnlyList<(string Key, ToolGraphRunState.Slot Slot)> slots)
    {
        if (settle is not { Outcome: GraphNodeOutcome.Succeeded } && slots.Count == 0)
        {
            var (status, reason, error) = Unsettled(entry, settle);
            return (status, reason, error, null);
        }
        static int IndexOf(string key) => int.Parse(key[(key.LastIndexOf('.') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        var listed = _state.Eaches.Where(pair => Last(pair.Key) == entry.NodeId).Select(static pair => pair.Value.List.GetArrayLength()).DefaultIfEmpty(0).Max();
        var count = Math.Max(listed, slots.Select(pair => IndexOf(pair.Key) + 1).DefaultIfEmpty(0).Max());
        var byIndex = slots.GroupBy(pair => IndexOf(pair.Key)).ToDictionary(static group => group.Key, static group => group.Select(static pair => pair.Slot.Record).OfType<ToolGraphStepRecord>().ToList());
        var failed = new List<int>();
        ToolGraphStepRecord? firstBad = null;
        ToolGraphStepRecord? firstRecovered = null;
        for (var index = 0; index < count; index++)
        {
            var records = byIndex.GetValueOrDefault(index) ?? [];
            if (records.Count != 0 && records.All(static record => record.Status == ToolGraphStatus.Succeeded && record.Recovered is null))
                continue;
            failed.Add(index);
            if (records.FirstOrDefault(static record => record.Status != ToolGraphStatus.Succeeded) is { } bad)
                firstBad ??= bad;
            else if (records.FirstOrDefault(static record => record.Recovered is not null) is { } recovered)
                firstRecovered ??= recovered;
        }
        var iterations = new ToolGraphIterations(count, count - failed.Count, failed);
        if (failed.Count == 0)
            return (ToolGraphStatus.Succeeded, null, null, iterations);
        if (firstBad is null && firstRecovered?.Recovered is { } was)
            return (ToolGraphStatus.Succeeded, "fallback", was, iterations);
        var code = firstBad is null ? "item_failed" : CodeOf(firstBad);
        return (ToolGraphStatus.Failed, code, new ToolGraphErrorInfo(code, firstBad?.Message ?? $"{failed.Count} of {count} items did not succeed."), iterations);
    }

    // show: the whole result, or the listed paths; on a list the paths select fields of each item, like pick.
    private JsonElement? Select(ToolGraphStepEntry entry, ToolGraphShow show)
    {
        if (!_state.TryGetResult(entry, ToolGraphItems.None, out var value))
            return null;
        return show.All || show.Paths.Count == 0 ? value : Pick(value, show.Paths);
    }

    private static JsonElement Pick(JsonElement value, IReadOnlyList<string> paths)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return ToolGraphJson.ToElement(new JsonArray([.. value.EnumerateArray().Select(item => (JsonNode?)JsonNode.Parse(Pick(item, paths).GetRawText()))]));
        var result = new JsonObject();
        foreach (var path in paths)
        {
            if (!ToolGraphPath.TryParseRelative(path, out var parsed, out _) || parsed!.Segments.Count == 0 || !TryRead(value, parsed.Segments, out var found))
                continue;
            // Every segment keeps its nesting, like pick: a.b is {a: {b}}, and an index is a key under its list (items.0.id is
            // {items: {"0": {id}}}), so a selected item keeps its position.
            var target = result;
            for (var index = 0; index < parsed.Segments.Count - 1; index++)
            {
                var name = KeyOf(parsed.Segments[index]);
                if (target[name] is not JsonObject next)
                    target[name] = next = [];
                target = next;
            }
            target[KeyOf(parsed.Segments[^1])] = JsonNode.Parse(found.GetRawText());
        }
        return ToolGraphJson.ToElement(result);
    }

    private static string KeyOf(ToolGraphPathSegment segment) => segment.Name ?? segment.Index!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static bool TryRead(JsonElement value, IReadOnlyList<ToolGraphPathSegment> segments, out JsonElement found)
    {
        found = value;
        foreach (var segment in segments)
        {
            if (found.ValueKind == JsonValueKind.Object && segment.Name is { } name && found.TryGetProperty(name, out var property))
                found = property;
            else if (found.ValueKind == JsonValueKind.Array && segment.Index is { } position && position < found.GetArrayLength())
                found = found[position];
            else
                return false;
        }
        return true;
    }
}
