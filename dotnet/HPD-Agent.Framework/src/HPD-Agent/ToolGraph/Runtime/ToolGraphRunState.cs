using System.Collections.Concurrent;
using System.Text.Json;

namespace HPD.Agent.ToolGraph;

/// <summary>How one run of a step ended, as the handlers saw it. Steps Graph skipped have no record: the journal says so.</summary>
/// <param name="Status">One of <see cref="ToolGraphStatus"/>.</param>
/// <param name="Code">The stable reason or error code.</param>
/// <param name="Message">What a person reads.</param>
internal sealed record ToolGraphStepRecord(string Status, string? Code = null, string? Message = null);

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
internal sealed class ToolGraphRunState(ToolGraphStepMap steps)
{
    private readonly ConcurrentDictionary<string, JsonElement> _results = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, JsonElement>> _items = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ToolGraphStepRecord> _records = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, ToolGraphStepRecord>> _itemRecords = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _runs = new(StringComparer.Ordinal);
    private int _terminated;

    /// <summary>The lists the <c>each</c> steps run over, by the journal path of the map node.</summary>
    public ConcurrentDictionary<string, EachRun> Eaches { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether the execution has ended (an interrupted call): the steps not yet started are not run.</summary>
    public bool Terminated => Volatile.Read(ref _terminated) != 0;

    public void Terminate() => Interlocked.Exchange(ref _terminated, 1);

    /// <summary>Records the result of a step run (the last run of a repeated step wins) and counts the run.</summary>
    public void Record(string nodeId, int? item, JsonElement result, ToolGraphStepRecord record)
    {
        if (item is { } index)
        {
            _items.GetOrAdd(nodeId, static _ => new()).AddOrUpdate(index, result, (_, _) => result);
            _itemRecords.GetOrAdd(nodeId, static _ => new())[index] = record;
        }
        else
        {
            _results[nodeId] = result;
            _records[nodeId] = record;
        }
        _runs.AddOrUpdate(nodeId, 1, static (_, count) => count + 1);
    }

    /// <summary>Records a run that produced no result (a failure).</summary>
    public void RecordFailure(string nodeId, int? item, ToolGraphStepRecord record)
    {
        if (item is { } index)
            _itemRecords.GetOrAdd(nodeId, static _ => new())[index] = record;
        else
            _records[nodeId] = record;
        _runs.AddOrUpdate(nodeId, 1, static (_, count) => count + 1);
    }

    public ToolGraphStepRecord? RecordOf(string nodeId) => _records.GetValueOrDefault(nodeId);

    public int RunsOf(string nodeId) => _runs.GetValueOrDefault(nodeId);

    /// <summary>The per-item records of an <c>each</c> step: index to record, items that ran only.</summary>
    public IReadOnlyDictionary<int, ToolGraphStepRecord> ItemRecordsOf(string nodeId) =>
        _itemRecords.TryGetValue(nodeId, out var records) ? records : new Dictionary<int, ToolGraphStepRecord>();

    /// <summary>
    /// What a reference to a step reads: its result, the list of its items' results (null at an item that failed or did not run),
    /// or a group's last step's result. False while the step has no result (it did not run, was skipped or failed).
    /// </summary>
    public bool TryGetResult(string stepId, out JsonElement result)
    {
        result = default;
        return steps.ById(stepId) is { } entry && TryGetResult(entry, out result);
    }

    private bool TryGetResult(ToolGraphStepEntry entry, out JsonElement result)
    {
        result = default;
        if (entry.Each)
        {
            if (!_items.TryGetValue(entry.NodeId, out var items) && !_itemRecords.ContainsKey(entry.NodeId))
                return false;
            var count = Math.Max(items?.Keys.DefaultIfEmpty(-1).Max() ?? -1, _itemRecords.GetValueOrDefault(entry.NodeId)?.Keys.DefaultIfEmpty(-1).Max() ?? -1) + 1;
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartArray();
                for (var index = 0; index < count; index++)
                {
                    if (items is not null && items.TryGetValue(index, out var item) && _itemRecords.GetValueOrDefault(entry.NodeId)?.GetValueOrDefault(index) is { Status: ToolGraphStatus.Succeeded })
                        item.WriteTo(writer);
                    else
                        writer.WriteNullValue();
                }
                writer.WriteEndArray();
            }
            using var document = JsonDocument.Parse(stream.ToArray());
            result = document.RootElement.Clone();
            return true;
        }
        if (entry.Kind == ToolGraphStepKind.Group)
        {
            var last = steps.Entries.LastOrDefault(child => child.ParentPath == entry.Path && child.Place == ToolGraphStepPlace.Group && child.Kind != ToolGraphStepKind.Choose);
            return last is not null && TryGetResult(last, out result);
        }
        return _results.TryGetValue(entry.NodeId, out result);
    }
}

/// <summary>The list an <c>each</c> step runs over, and the name its item is bound to.</summary>
internal sealed record EachRun(JsonElement List, string As);
