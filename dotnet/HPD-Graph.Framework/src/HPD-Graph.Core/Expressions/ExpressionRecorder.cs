using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Journal;

namespace HPD.Graph.Core.Expressions;

/// <summary>
/// The results of non-deterministic functions one execution's expressions called, by where they were called. Results
/// recorded in the journal are read back on resume; new ones are appended before the next node starts.
/// </summary>
internal sealed class ExpressionRecorder
{
    private static readonly ConcurrentDictionary<string, ExpressionRecorder> ByExecution = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, JsonElement> _values = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<ExpressionValueRecordedEntry> _pending = new();

    /// <summary>The recorder of a running execution, opened with what its journal holds.</summary>
    internal static ExpressionRecorder Open(string executionId, GraphJournalWriter journal)
    {
        var recorder = new ExpressionRecorder();
        foreach (var recorded in journal.Entries.OfType<ExpressionValueRecordedEntry>())
            recorder._values[recorded.Key] = recorded.Value;
        ByExecution[executionId] = recorder;
        return recorder;
    }

    internal static ExpressionRecorder? Of(string executionId) =>
        ByExecution.TryGetValue(executionId, out var recorder) ? recorder : null;

    internal static void Close(string executionId) => ByExecution.TryRemove(executionId, out _);

    /// <summary>The recorded result of the call at <paramref name="key"/>, or a new one, recorded.</summary>
    internal JsonElement Record(string key, string function, Func<JsonElement> call)
    {
        if (_values.TryGetValue(key, out var recorded))
            return recorded;
        var value = call().Clone();
        if (_values.TryAdd(key, value))
            _pending.Enqueue(new ExpressionValueRecordedEntry { Key = key, Function = function, Value = value });
        return _values[key];
    }

    /// <summary>Appends the results recorded since the last flush.</summary>
    internal async Task FlushAsync(GraphJournalWriter journal, CancellationToken cancellationToken)
    {
        while (_pending.TryDequeue(out var entry))
            await journal.AppendAsync(entry, cancellationToken).ConfigureAwait(false);
    }
}
