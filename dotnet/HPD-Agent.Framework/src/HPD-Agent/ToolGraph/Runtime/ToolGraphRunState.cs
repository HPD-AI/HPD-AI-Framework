using System.Collections.Concurrent;
using System.Text.Json;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// How one run of a step ended, as the handlers saw it. Steps Graph skipped have no record: the journal says so.
/// </summary>
/// <param name="Status">One of <see cref="ToolGraphStatus"/>.</param>
/// <param name="Code">The stable reason or error code.</param>
/// <param name="Message">What a person reads.</param>
/// <param name="Recovered">The failure an <c>onError</c> fallback recovered from: the step succeeded with the fallback's result.</param>
/// <param name="UntilHeld">For a repeated step, whether <c>until</c> held after this run.</param>
internal sealed record ToolGraphStepRecord(string Status, string? Code = null, string? Message = null, ToolGraphErrorInfo? Recovered = null, bool? UntilHeld = null)
{
    public bool Succeeded() => Status == ToolGraphStatus.Succeeded;
}

/// <summary>The status words of a step in a result (048 section 7).</summary>
internal static class ToolGraphStatus
{
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
    public const string NotRun = "not_run";
    public const string EffectUnknown = "effect_unknown";
}

/// <summary>
/// What a run knows besides Graph's own channels: the result of every step that ran. Graph hides the nodes of an outer graph
/// from a nested one, so the runtime keeps the values the references of arguments read (and the journal keeps the progress).
/// </summary>
/// <remarks>
/// A step inside an <c>each</c> (the each step itself, the steps of a group it runs, of a fallback) runs once per item, so its
/// slots are kept per chain of item indexes (<see cref="ToolGraphItems.Key"/>): <c>""</c> outside an each, <c>3</c> in item 3,
/// <c>1.3</c> in item 3 of an each inside item 1. A repeated step keeps the last run's result in its slot and counts the runs.
/// </remarks>
internal sealed class ToolGraphRunState(ToolGraphStepMap steps)
{
    /// <summary>One run slot of a step: the last run's result (none when it failed) and how it ended.</summary>
    internal sealed class Slot
    {
        public JsonElement? Result { get; set; }
        public ToolGraphStepRecord? Record { get; set; }
        public int Runs { get; set; }
    }

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, Slot>> _slots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<ToolGraphStepEntry>> _ancestors = new(StringComparer.Ordinal);
    private int _terminated;

    /// <summary>The lists the <c>each</c> steps run over, by item scope and the journal path of the map node.</summary>
    public ConcurrentDictionary<string, EachRun> Eaches { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether the execution has ended (an interrupted call): the steps not yet started are not run.</summary>
    public bool Terminated => Volatile.Read(ref _terminated) != 0;

    public void Terminate() => Interlocked.Exchange(ref _terminated, 1);

    /// <summary>Records one run of a step: its result (null when it has none) and how it ended. The last run wins; every run is counted.</summary>
    public void Record(string nodeId, ToolGraphItems items, JsonElement? result, ToolGraphStepRecord record)
    {
        var slot = _slots.GetOrAdd(nodeId, static _ => new(StringComparer.Ordinal)).GetOrAdd(items.Key, static _ => new Slot());
        lock (slot)
        {
            slot.Result = result;
            slot.Record = record;
            slot.Runs++;
        }
    }

    /// <summary>Changes how the last run ended, keeping its result and the count (a fallback that failed too).</summary>
    public void Amend(string nodeId, ToolGraphItems items, JsonElement? result, ToolGraphStepRecord record)
    {
        var slot = _slots.GetOrAdd(nodeId, static _ => new(StringComparer.Ordinal)).GetOrAdd(items.Key, static _ => new Slot());
        lock (slot)
        {
            slot.Result = result;
            slot.Record = record;
            if (slot.Runs == 0)
                slot.Runs = 1;
        }
    }

    /// <summary>Notes whether <c>until</c> held after the last run of a repeated step.</summary>
    public void MarkUntil(string nodeId, ToolGraphItems items, bool held)
    {
        if (SlotOf(nodeId, items.Key) is not { } slot)
            return;
        lock (slot)
            slot.Record = slot.Record is { } record ? record with { UntilHeld = held } : null;
    }

    public ToolGraphStepRecord? RecordOf(string nodeId, ToolGraphItems items) => SlotOf(nodeId, items.Key)?.Record;

    private Slot? SlotOf(string nodeId, string key) =>
        _slots.TryGetValue(nodeId, out var slots) && slots.TryGetValue(key, out var slot) ? slot : null;

    /// <summary>The slots of a step, by item key: one outside an each, one per item inside.</summary>
    public IReadOnlyList<(string Key, Slot Slot)> SlotsOf(string nodeId) =>
        _slots.TryGetValue(nodeId, out var slots) ? [.. slots.Select(static pair => (pair.Key, pair.Value))] : [];

    // ---- references ----

    /// <summary>
    /// What a reference to a step reads from a step with these items around it: the step's result, the list of its items'
    /// results (null at an item that failed or did not run), or a group's last step's result. A step inside an <c>each</c> that
    /// the reader is not inside reads as the list of its per-item results. False while the step has no result (it did not run,
    /// was skipped or failed).
    /// </summary>
    public bool TryGetResult(string stepId, ToolGraphItems reader, out JsonElement result)
    {
        result = default;
        return steps.ById(stepId) is { } entry && TryGetResult(entry, reader, out result);
    }

    /// <summary>The result of a step, by its entry (see <see cref="TryGetResult(string, ToolGraphItems, out JsonElement)"/>).</summary>
    public bool TryGetResult(ToolGraphStepEntry entry, ToolGraphItems reader, out JsonElement result) =>
        TryRead(entry, reader, [], 0, out result);

    // The each steps around the entry (groups with each, steps with each and a fallback), outermost first.
    private IReadOnlyList<ToolGraphStepEntry> Ancestors(ToolGraphStepEntry entry) =>
        _ancestors.GetOrAdd(entry.Path, _ =>
        {
            var list = new List<ToolGraphStepEntry>();
            for (var parent = entry.ParentPath is null ? null : steps.ByPath(entry.ParentPath); parent is not null;
                 parent = parent.ParentPath is null ? null : steps.ByPath(parent.ParentPath))
            {
                if (parent.Each)
                    list.Insert(0, parent);
            }
            return list;
        });

    // The item of each ancestor comes from the reader; an ancestor the reader is not inside gives the list of all its items.
    private bool TryRead(ToolGraphStepEntry entry, ToolGraphItems reader, List<int> prefix, int position, out JsonElement result)
    {
        var ancestors = Ancestors(entry);
        for (; position < ancestors.Count; position++)
        {
            if (reader.IndexOf(ancestors[position].NodeId) is { } index)
            {
                prefix.Add(index);
                continue;
            }
            return TryGather(entry, reader, ancestors[position], prefix, position, out result);
        }
        return TryValue(entry, prefix, out result);
    }

    private bool TryGather(ToolGraphStepEntry entry, ToolGraphItems reader, ToolGraphStepEntry ancestor, List<int> prefix, int position, out JsonElement result)
    {
        var count = ItemCount(ancestor.NodeId, prefix);
        var values = new List<JsonElement?>();
        for (var index = 0; index < count; index++)
            values.Add(TryRead(entry, reader, [.. prefix, index], position + 1, out var value) ? value : null);
        result = ToList(values);
        return true;
    }

    // The value of the step for the items in prefix (one index per each ancestor): its list of item results when it is an each.
    private bool TryValue(ToolGraphStepEntry entry, List<int> prefix, out JsonElement result)
    {
        result = default;
        if (entry.Each)
        {
            var count = ItemCount(entry.NodeId, prefix);
            if (count == 0 && !_slots.ContainsKey(entry.NodeId))
                return false;
            var values = new List<JsonElement?>();
            for (var index = 0; index < count; index++)
                values.Add(ElementOf(entry, [.. prefix, index]));
            result = ToList(values);
            return true;
        }
        if (ElementOf(entry, prefix) is not { } value)
            return false;
        result = value;
        return true;
    }

    // One run's result: the slot of the step at these items, or for a group the last step's result inside it (not when the group failed).
    private JsonElement? ElementOf(ToolGraphStepEntry entry, List<int> items)
    {
        var key = string.Join('.', items);
        if (entry.Kind != ToolGraphStepKind.Group)
            return SlotOf(entry.NodeId, key) is { Result: { } value } ? value : null;
        if (SlotOf(entry.NodeId, key) is not { Record.Status: ToolGraphStatus.Succeeded })
            return null;
        var last = steps.Entries.LastOrDefault(child => child.ParentPath == entry.Path && child.Place == ToolGraphStepPlace.Group && child.Kind != ToolGraphStepKind.Choose);
        if (last is null)
            return null;
        // The last step is inside the group's items: it is read with the group's own indexes.
        return TryValue(last, items.Take(Ancestors(last).Count).ToList(), out var inner) ? inner : null;
    }

    // How many items an each has for these outer items: its list, or what ran when the list is not known.
    private int ItemCount(string nodeId, List<int> outer)
    {
        var prefix = string.Join('.', outer);
        var count = 0;
        foreach (var pair in Eaches)
        {
            if (pair.Key.StartsWith(prefix + "|", StringComparison.Ordinal) && Last(pair.Key) == nodeId)
                count = Math.Max(count, pair.Value.List.GetArrayLength());
        }
        foreach (var (key, _) in SlotsOf(nodeId))
        {
            var segments = key.Length == 0 ? [] : key.Split('.');
            if (segments.Length == outer.Count + 1 && segments.Take(outer.Count).SequenceEqual(outer.Select(static i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))) && int.TryParse(segments[^1], out var index))
                count = Math.Max(count, index + 1);
        }
        return count;
    }

    private static string Last(string key) => key[(key.LastIndexOfAny(['/', '|']) + 1)..];

    private static JsonElement ToList(List<JsonElement?> values)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var value in values)
            {
                if (value is { } element)
                    element.WriteTo(writer);
                else
                    writer.WriteNullValue();
            }
            writer.WriteEndArray();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }
}

/// <summary>The list an <c>each</c> step runs over, and the name its item is bound to.</summary>
internal sealed record EachRun(JsonElement List, string As);
