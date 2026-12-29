namespace HPD.ML.Runtime;

using System.Diagnostics;
using HPD.ML.Abstractions;
using HPD.ML.Core;

// While a model computes, new calls wait; a worker that gets a turn takes those that wait and runs their rows together.
// Nothing waits for a group to fill.
public sealed partial class ModelRuntime
{
    private async Task<(ModelAnswer Answer, IDataHandle Inputs)> InvokeInGroupAsync(
        Entry entry, IModel model, IDataHandle rows, TagList tags, CancellationToken ct)
    {
        // Refused here, so that a call that is wrong fails by itself and is in no group.
        var asked = InvokeExtensions.Checked(model, ModelContract.Predict, rows.Schema, null).Operation;
        var inputs = rows is InMemoryDataHandle
            ? Inputs(rows, asked, ct)
            : await Task.Run(() => Inputs(rows, asked, ct), ct).ConfigureAwait(false);

        var call = new GroupedCall((InMemoryDataHandle)inputs, asked);
        using (ct.UnsafeRegister(static (state, token) => ((GroupedCall)state!).Done.TrySetCanceled(token), call))
        {
            Enqueue(entry, call);
            var (answered, took) = await call.Done.Task.ConfigureAwait(false);
            entry.Drift?.Add(inputs, answered);
            _metrics.Answered(tags, inputs.RowCount ?? 0, took);
            return (new(answered, entry.Version), inputs);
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
                    entry.Queue.Dequeue();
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
    /// The same columns, and arrays in them of the same lengths: rows of different lengths cannot be computed as one.
    /// </summary>
    private static bool Alike(GroupedCall first, GroupedCall next)
        => first.Lengths is { } lengths && next.Lengths is { } others && lengths.SequenceEqual(others)
            && first.Inputs.Schema.Columns.All(a => next.Inputs.Schema.FindByName(a.Name) is { } b
                && a.Type.ClrType == b.Type.ClrType
                && (a.Type.Dimensions ?? []).SequenceEqual(b.Type.Dimensions ?? []));

    /// <summary>The length of the arrays in each column that holds arrays, or null if they differ within a column.</summary>
    private static int[]? LengthsOf(InMemoryDataHandle rows, ModelOperation asked)
    {
        var lengths = new List<int>();
        foreach (var name in asked.Inputs.Columns.Select(c => c.Name).Distinct())
        {
            var values = rows.Column(name);
            var element = values.GetType().GetElementType()!;
            if (element != typeof(object) && !element.IsArray)
                continue;
            int length = -1, others = 0;
            foreach (var value in values)
            {
                if (value is not Array one)
                {
                    others++;
                    continue;
                }

                if (length >= 0 && one.Length != length)
                    return null;
                length = one.Length;
            }

            // A column of objects may hold no arrays at all. A column of arrays holds nothing else.
            if (others > 0 && (length >= 0 || element.IsArray))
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

        List<(IDataHandle Rows, TimeSpan Took)>? together = null;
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
                group[i].Done.TrySetResult(together[i]);
            return;
        }

        // The first group of a version is also run apart, and grouping is only kept if the answers are the same.
        bool same = together is not null, allAlone = true;
        for (int i = 0; i < group.Count; i++)
        {
            var alone = Alone(entry, model, group[i]);
            allAlone &= alone is not null;
            if (alone is not null && same)
                same = Same(alone, together![i].Rows);
        }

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

    private IDataHandle? Alone(Entry entry, IModel model, GroupedCall call)
    {
        try
        {
            long started = _options.Time.GetTimestamp();
            var answered = Compute(model, call.Inputs, call.Asked);
            entry.Took(_options.Time.GetElapsedTime(started));
            call.Done.TrySetResult((answered, _options.Time.GetElapsedTime(started)));
            return answered;
        }
        catch (Exception ex)
        {
            call.Done.TrySetException(ex);
            return null;
        }
    }

    private static InMemoryDataHandle Compute(IModel model, IDataHandle inputs, ModelOperation asked)
        => Only(
            model.Invoke(ModelContract.Predict, inputs), [.. asked.Outputs.Columns.Select(c => c.Name).Distinct()],
            static () => { });

    /// <summary>The answers of a group, one for each call, or null if the model did not give a row for each row.</summary>
    private List<(IDataHandle, TimeSpan)>? Together(IModel model, List<GroupedCall> group)
    {
        long started = _options.Time.GetTimestamp();
        int total = group.Sum(call => (int)call.Inputs.RowCount!.Value);
        var first = group[0].Inputs;
        var columns = new Dictionary<string, Array>(StringComparer.Ordinal);
        foreach (var column in first.Schema.Columns)
        {
            var joined = Array.CreateInstance(first.Column(column.Name).GetType().GetElementType()!, total);
            int at = 0;
            foreach (var call in group)
            {
                int rows = (int)call.Inputs.RowCount!.Value;
                Array.Copy(call.Inputs.Column(column.Name), 0, joined, at, rows);
                at += rows;
            }

            columns[column.Name] = joined;
        }

        var answered = Compute(model, Materializer.Create(first.Schema, columns, total), group[0].Asked);
        if (answered.RowCount != total)
            return null;
        var took = _options.Time.GetElapsedTime(started);

        var answers = new List<(IDataHandle, TimeSpan)>(group.Count);
        int offset = 0;
        foreach (var call in group)
        {
            int rows = (int)call.Inputs.RowCount!.Value;
            var own = new Dictionary<string, Array>(StringComparer.Ordinal);
            foreach (var column in answered.Schema.Columns)
            {
                var all = answered.Column(column.Name);
                var part = Array.CreateInstance(all.GetType().GetElementType()!, rows);
                Array.Copy(all, offset, part, 0, rows);
                own[column.Name] = part;
            }

            answers.Add((Materializer.Create(answered.Schema, own, rows), took));
            offset += rows;
        }

        return answers;
    }

    /// <summary>The same answers, numbers as far as running rows together may move their last digits.</summary>
    private static bool Same(IDataHandle alone, IDataHandle together)
    {
        var a = (InMemoryDataHandle)alone;
        var b = (InMemoryDataHandle)together;
        return a.RowCount == b.RowCount
            && a.Schema.Columns.All(c => SameValue(a.Column(c.Name), b.Column(c.Name)));
    }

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

    private sealed class GroupedCall(InMemoryDataHandle inputs, ModelOperation asked)
    {
        public InMemoryDataHandle Inputs { get; } = inputs;
        public ModelOperation Asked { get; } = asked;
        public int[]? Lengths { get; } = LengthsOf(inputs, asked);
        public TaskCompletionSource<(IDataHandle Rows, TimeSpan Took)> Done { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
