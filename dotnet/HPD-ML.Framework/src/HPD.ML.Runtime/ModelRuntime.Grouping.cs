namespace HPD.ML.Runtime;

using System.Diagnostics;
using HPD.ML.Abstractions;
using HPD.ML.Core;

// While a model computes, new calls wait; a worker that gets a turn takes those that wait and runs their rows together.
// Nothing waits for a group to fill.
public sealed partial class ModelRuntime
{
    private async Task<(ModelAnswer Answer, Table Inputs)> InvokeInGroupAsync(
        Entry entry, IModel model, IDataHandle rows, TagList tags, CancellationToken ct)
    {
        // Refused here, so that a call that is wrong fails by itself and is in no group.
        var asked = InvokeExtensions.Checked(model, ModelContract.Predict, rows.Schema, null).Operation;
        var inputs = rows is Table
            ? Inputs(rows, asked, ct)
            : await Task.Run(() => Inputs(rows, asked, ct), ct).ConfigureAwait(false);

        try
        {
            // The worker may still compute with the rows after the caller has left, and disposes its own hold.
            var call = new GroupedCall(Held(inputs), asked);
            using (ct.UnsafeRegister(static (state, token) => ((GroupedCall)state!).Done.TrySetCanceled(token), call))
            {
                Enqueue(entry, call);
                var (answered, took) = await call.Done.Task.ConfigureAwait(false);
                entry.Drift?.Add(inputs, answered);
                _metrics.Answered(tags, inputs.RowCount ?? 0, took);
                return (new(answered, entry.Version), inputs);
            }
        }
        catch
        {
            inputs.Dispose();
            throw;
        }
    }

    private void Enqueue(Entry entry, GroupedCall call)
    {
        bool start;
        lock (entry.Queue)
        {
            entry.Queue.Enqueue(call);
            start = entry.Workers < _options.MaxConcurrentCalls;
            if (start)
                entry.Workers++;
        }

        if (!start)
            return;
        lock (_gate)
            _workers++; // so that disposing waits for it, also if every caller of a group has left
        _ = Task.Run(() => WorkAsync(entry));
    }

    private async Task WorkAsync(Entry entry)
    {
        try
        {
            while (true)
            {
                await entry.Slots.WaitAsync().ConfigureAwait(false);
                try
                {
                    var group = Take(entry);
                    if (group.Count == 0)
                        return;
                    try
                    {
                        var model = entry.Model ?? await ReloadAsync(entry, CancellationToken.None).ConfigureAwait(false);
                        Run(entry, model, group);
                    }
                    catch (Exception ex)
                    {
                        group.ForEach(call => call.Done.TrySetException(ex));
                    }
                    finally
                    {
                        group.ForEach(call => call.Inputs.Dispose());
                    }
                }
                finally
                {
                    entry.Slots.Release();
                }

                // The callers that were answered continue on the same threads: give them one before the next group.
                await Task.Yield();
            }
        }
        finally
        {
            lock (_gate)
                if (--_workers == 0 && _calls == 0)
                    _drained?.TrySetResult();
        }
    }

    /// <summary>
    /// The calls that run next: those that wait, in their order, as far as their rows stay within a group and their
    /// columns are alike. With none, the worker counts itself out.
    /// </summary>
    private List<GroupedCall> Take(Entry entry)
    {
        var group = new List<GroupedCall>();
        long rows = 0;
        lock (entry.Queue)
        {
            while (entry.Queue.TryPeek(out var next))
            {
                if (next.Done.Task.IsCompleted) // its caller left
                {
                    entry.Queue.Dequeue().Inputs.Dispose();
                    continue;
                }

                if (group.Count > 0
                    && (!entry.Grouping || rows + next.Inputs.RowCount > _options.MaxGroupRows || !Alike(group[0], next)))
                    break;
                group.Add(entry.Queue.Dequeue());
                rows += next.Inputs.RowCount!.Value;
            }

            if (group.Count == 0)
                entry.Workers--;
        }

        return group;
    }

    /// <summary>
    /// The same columns, and lists in them of the same lengths: rows of different lengths cannot be computed as one.
    /// </summary>
    private static bool Alike(GroupedCall first, GroupedCall next)
        => first.Lengths is { } lengths && next.Lengths is { } others && lengths.SequenceEqual(others)
            && first.Inputs.Schema.Fields.All(a => next.Inputs.Schema.Find(a.Name) is { } b && a.Type.Equals(b.Type));

    /// <summary>The length of the lists in each column that holds lists, or null if they differ within a column.</summary>
    private static int[]? LengthsOf(Table rows)
    {
        var lengths = new List<int>();
        for (int c = 0; c < rows.Schema.Count; c++)
        {
            if (rows.Schema[c].Type.Kind != DataKind.List)
                continue;
            int length = -1, missing = 0;
            foreach (var batch in rows.Batches)
            {
                var lists = batch[c].List();
                for (int row = 0; row < batch.Rows; row++)
                {
                    if (!lists.Validity[row])
                    {
                        missing++;
                        continue;
                    }

                    int count = lists.Range(row).Count;
                    if (length >= 0 && count != length)
                        return null;
                    length = count;
                }
            }

            if (missing > 0 && length >= 0)
                return null;
            if (length >= 0)
                lengths.Add(length);
        }

        return [.. lengths];
    }

    private void Run(Entry entry, IModel model, List<GroupedCall> group)
    {
        if (group.Count == 1)
        {
            Alone(entry, model, group[0]);
            return;
        }

        List<(Table Rows, TimeSpan Took)>? together = null;
        try
        {
            together = Together(model, group);
        }
        catch (Exception)
        {
            // One call's rows may be what fails. Each runs alone below, and only its caller hears of it.
        }

        if (together is not null && entry.Proven)
        {
            entry.Failures = 0;
            _metrics.Grouped(entry.Name, group.Count);
            for (int i = 0; i < group.Count; i++)
                if (!group[i].Done.TrySetResult(together[i]))
                    together[i].Rows.Dispose();
            return;
        }

        // The first group of a version is also run apart, and grouping is only kept if the answers are the same.
        bool same = together is not null, allAlone = true;
        for (int i = 0; i < group.Count; i++)
        {
            int at = i;
            allAlone &= Alone(entry, model, group[i], alone => same = same && Same(alone, together![at].Rows));
        }

        together?.ForEach(answer => answer.Rows.Dispose());

        if (together is null)
        {
            // Every call ran alone but not with the others: after a few such groups there is no use in trying.
            if (!allAlone)
                entry.Failures = 0;
            else if (Interlocked.Increment(ref entry.Failures) == FailedGroups)
                Stop(entry);
        }
        else if (!entry.Proven)
        {
            entry.Failures = 0;
            if (same)
                entry.Proven = true;
            else
                Stop(entry);
        }
    }

    private const int FailedGroups = 3;

    private void Stop(Entry entry)
    {
        lock (entry.Queue)
        {
            if (!entry.Grouping)
                return; // another worker stopped it, and counted it
            entry.Grouping = false;
        }

        _metrics.GroupingStopped(entry.Name);
    }

    /// <param name="compare">Sees the answer before the caller has it, who may dispose it at once.</param>
    private bool Alone(Entry entry, IModel model, GroupedCall call, Action<Table>? compare = null)
    {
        try
        {
            long started = _options.Time.GetTimestamp();
            var answered = Compute(model, call.Inputs, call.Asked);
            var took = _options.Time.GetElapsedTime(started);
            entry.Took(took);
            compare?.Invoke(answered);
            if (!call.Done.TrySetResult((answered, took)))
                answered.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            call.Done.TrySetException(ex);
            return false;
        }
    }

    private static Table Compute(IModel model, Table inputs, ModelOperation asked)
    {
        var given = model.Transform.Apply(inputs);
        using (ReferenceEquals(given, inputs) ? null : given as IDisposable)
            return Only(given, Selection.Of(asked.Outputs), CancellationToken.None);
    }

    /// <summary>The answers of a group, one for each call, or null if the model did not give a row for each row.</summary>
    private List<(Table, TimeSpan)>? Together(IModel model, List<GroupedCall> group)
    {
        long started = _options.Time.GetTimestamp();
        int total = group.Sum(call => (int)call.Inputs.RowCount!.Value);
        // Into one batch: calls of one row each would otherwise be computed one by one.
        using var joined = Gathered([.. group.SelectMany(call => call.Inputs.Batches)], group[0].Inputs.Schema, 0, total);
        using var answered = Compute(model, joined, group[0].Asked);
        if (answered.RowCount != total)
            return null;
        var took = _options.Time.GetElapsedTime(started);

        var answers = new List<(Table, TimeSpan)>(group.Count);
        int offset = 0;
        foreach (var call in group)
        {
            int rows = (int)call.Inputs.RowCount!.Value;
            answers.Add((Gathered(answered.Batches, answered.Schema, offset, rows), took));
            offset += rows;
        }

        return answers;
    }

    /// <summary>A table of its own of some rows of batches, as if they followed one another.</summary>
    private static Table Gathered(IReadOnlyList<ColumnBatch> batches, DataSchema schema, long from, int count)
    {
        if (count == 0)
            return Table.From(schema, []);
        var rows = new long[count];
        for (int i = 0; i < count; i++)
            rows[i] = from + i;
        return Table.From(schema, [ColumnBatch.Gather(batches, rows)]);
    }

    /// <summary>The same answers, numbers as far as running rows together may move their last digits.</summary>
    private static bool Same(Table alone, Table together)
        => alone.RowCount == together.RowCount
            && alone.Schema.Fields.All(c => SameValue(alone.ReadValues(c.Name), together.ReadValues(c.Name)));

    private static bool SameValue(object? a, object? b)
    {
        switch (a, b)
        {
            case (float x, float y):
                return Near(x, y);
            case (double x, double y):
                return Near(x, y);
            case (Array x, Array y):
                if (x.Length != y.Length)
                    return false;
                for (int i = 0; i < x.Length; i++)
                    if (!SameValue(x.GetValue(i), y.GetValue(i)))
                        return false;
                return true;
            default:
                return Equals(a, b);
        }

        static bool Near(double x, double y)
            => x.Equals(y) || Math.Abs(x - y) <= 1e-4 * Math.Max(1, Math.Max(Math.Abs(x), Math.Abs(y)));
    }

    private sealed class GroupedCall(Table inputs, ModelOperation asked)
    {
        public Table Inputs { get; } = inputs;
        public ModelOperation Asked { get; } = asked;
        public int[]? Lengths { get; } = LengthsOf(inputs);
        public TaskCompletionSource<(Table Rows, TimeSpan Took)> Done { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
