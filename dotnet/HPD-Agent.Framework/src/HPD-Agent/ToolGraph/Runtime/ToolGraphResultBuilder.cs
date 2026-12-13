using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Journal;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Builds the result of a run (048 section 7): the one flat <c>steps</c> list, in plan order, from what the handlers recorded and
/// what Graph's journal says about the nodes that never ran (skipped, or not started). A result never exposes another step's output
/// except through <c>show</c>.
/// </summary>
internal sealed class ToolGraphResultBuilder(ToolGraphRuntime runtime, IReadOnlyList<GraphJournalEntry> journal, ToolGraphSkips skips, bool cancelled)
{
    private readonly ToolGraphStepMap _steps = runtime.Compilation.Steps;
    private readonly ToolGraphRunState _state = runtime.State;
    private readonly List<NodeSettledEntry> _settled = [.. journal.OfType<NodeSettledEntry>()];

    public ToolGraphRunResult Build()
    {
        var results = _steps.Entries.Select(Result).ToList();
        return new ToolGraphRunResult(Overall(results), results, runtime.Compilation.Schedule, []);
    }

    // completed: nothing failed and nothing was left unrun; partial: some succeeded; failed: nothing did.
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
    private NodeSettledEntry? SettleOf(string nodeId) => _settled
        .Where(entry => Last(entry.NodePath) == nodeId && !IsItem(entry.NodePath))
        .OrderByDescending(static entry => entry.Sequence).FirstOrDefault();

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
        var record = _state.RecordOf(entry.NodeId);

        if (entry.Each)
        {
            (status, reason, error, iterations) = EachOutcome(entry, settle);
        }
        else if (record is { Status: ToolGraphStatus.Failed or ToolGraphStatus.EffectUnknown })
        {
            status = record.Status;
            reason = record.Code;
            error = new ToolGraphErrorInfo(record.Code ?? "error", record.Message ?? "The step failed.");
        }
        else if (record is { Status: ToolGraphStatus.Succeeded } || settle is { Outcome: GraphNodeOutcome.Succeeded })
        {
            status = ToolGraphStatus.Succeeded;
        }
        else
        {
            (status, reason, error) = Unsettled(entry, settle);
        }

        if (entry.Repeat && _state.RunsOf(entry.NodeId) is > 0 and var runs)
            iterations = new ToolGraphIterations(runs, status == ToolGraphStatus.Succeeded ? runs : runs - 1, status == ToolGraphStatus.Succeeded ? [] : [runs - 1]);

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
                return (ToolGraphStatus.Failed, "cancelled", new ToolGraphErrorInfo("cancelled", "The step was cancelled."));
            default:
                var code = settle.Error?.Code ?? (settle.Error?.Type?.Contains("Timeout", StringComparison.Ordinal) == true ? "timeout" : "error");
                return (ToolGraphStatus.Failed, code, new ToolGraphErrorInfo(code, settle.Error?.Message ?? "The step failed."));
        }
    }

    private NodeSettledEntry? GateSettle(ToolGraphStepEntry entry) =>
        entry.ParentPath is { } parent && entry.Branch is { } branch && _steps.ByPath(parent) is { BranchNodeIds: { } gates } ? SettleOf(gates[branch]) : null;

    // Graph's skip reasons as stable result reasons; a node the executor blocked is a step that did not start.
    private string ReasonOf(NodeSettledEntry settle) => skips.Of(Last(settle.NodePath))?.Reason switch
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

    private (string Status, string? Reason, ToolGraphErrorInfo? Error, ToolGraphIterations? Iterations) EachOutcome(ToolGraphStepEntry entry, NodeSettledEntry? settle)
    {
        var items = _state.ItemRecordsOf(entry.NodeId);
        if (settle is not { Outcome: GraphNodeOutcome.Succeeded } && items.Count == 0)
        {
            var (status, reason, error) = Unsettled(entry, settle);
            return (status, reason, error, null);
        }
        var count = _state.Eaches.Where(pair => Last(pair.Key) == entry.NodeId).Select(static pair => pair.Value.List.GetArrayLength()).DefaultIfEmpty(0).Max();
        count = Math.Max(count, items.Keys.DefaultIfEmpty(-1).Max() + 1);
        var failed = Enumerable.Range(0, count).Where(index => items.GetValueOrDefault(index) is not { Status: ToolGraphStatus.Succeeded }).ToList();
        var iterations = new ToolGraphIterations(count, count - failed.Count, failed);
        if (failed.Count == 0)
            return (ToolGraphStatus.Succeeded, null, null, iterations);
        var first = items.GetValueOrDefault(failed[0]);
        return (ToolGraphStatus.Failed, first?.Code ?? "item_failed",
            new ToolGraphErrorInfo(first?.Code ?? "item_failed", first?.Message ?? $"{failed.Count} of {count} items did not succeed."), iterations);
    }

    // show: the whole result, or the listed paths; on a list the paths select fields of each item, like pick.
    private JsonElement? Select(ToolGraphStepEntry entry, ToolGraphShow show)
    {
        if (!_state.TryGetResult(entry.Id ?? entry.NodeId, out var value))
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
            // Plain names keep their nesting (a.b is {a: {b}}); a path with an index or a quoted name is kept under its text.
            if (parsed.Segments.Any(static segment => segment.Name is null || segment.Index is not null && !segment.Quoted || segment.Quoted))
            {
                result[path] = JsonNode.Parse(found.GetRawText());
                continue;
            }
            var target = result;
            for (var index = 0; index < parsed.Segments.Count - 1; index++)
            {
                var name = parsed.Segments[index].Name!;
                if (target[name] is not JsonObject next)
                    target[name] = next = [];
                target = next;
            }
            target[parsed.Segments[^1].Name!] = JsonNode.Parse(found.GetRawText());
        }
        return ToolGraphJson.ToElement(result);
    }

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
