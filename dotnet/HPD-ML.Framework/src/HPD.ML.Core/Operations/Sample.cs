namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>Random samples of rows.</summary>
/// <remarks>
/// <para>Whether a row is taken follows from the seed and from where it came from (<see cref="ColumnBatch.Sources"/>)
/// alone: the same data and seed give the same rows, whatever the order, the batches, the parts and the threads. Two
/// samples of one data with one seed take the same rows, so give each its own.</para>
/// <para>Rows are never copied to make more of them: give a learner a weight column instead.</para>
/// </remarks>
public static class SampleExtensions
{
    extension(IDataHandle data)
    {
        /// <summary>About this part of the rows: each is taken with this chance.</summary>
        public IDataHandle Sample(double fraction, int seed) => new SampleNode(data, fraction, seed, null);

        /// <summary>
        /// All rows whose label is true or not zero, and about this part of those whose label is false or zero. A row
        /// without a label stays. A label is a number or a yes or no.
        /// </summary>
        public IDataHandle SampleNegatives(ColumnName<bool> label, double fraction, int seed)
            => new SampleNode(data, fraction, seed, label.Name);

        public IDataHandle SampleNegatives(string label, double fraction, int seed) => new SampleNode(data, fraction, seed, label);

        /// <summary>Exactly this many rows, or all if there are fewer, in their order. It reads the data twice.</summary>
        public IDataHandle SampleRows(long rows, int seed) => new SampleRowsNode(data, rows, seed, []);

        /// <summary>
        /// Exactly this many rows of each value of a column, or all of a value that has fewer, in their order. A missing
        /// value is a class of its own. It reads the data twice.
        /// </summary>
        public IDataHandle SamplePerClass(string column, long rows, int seed) => new SampleRowsNode(data, rows, seed, [column]);
    }

    /// <summary>The row's place in the random order of a seed.</summary>
    internal static ulong Draw(int seed, SourceRow row)
        => SeededRandom.Key((ulong)seed, (ulong)row.Source, (ulong)row.Row, (ulong)row.Output);
}

internal sealed class SampleNode : StepNode
{
    private readonly double _fraction;
    private readonly int _seed;
    private readonly string? _label;

    public SampleNode(IDataHandle input, double fraction, int seed, string? label) : base(input)
    {
        if (!(fraction is >= 0 and <= 1))
            throw new ArgumentOutOfRangeException(nameof(fraction), fraction, "A fraction is from 0 to 1.");
        if (label is not null && !Input.Schema[label].Type.IsNumber)
            throw new InvalidOperationException($"Column '{label}' holds {Input.Schema[label].Type}, not a number or a yes or no.");
        (_fraction, _seed, _label) = (fraction, seed, label);
    }

    public override DataSchema Schema => Input.Schema;
    public override long? RowCount => null;
    public string Settings => FormattableString.Invariant($"{_seed} {_fraction:R} {_label}");

    internal override IEnumerable<int> Needs(IReadOnlyList<int> columns)
        => _label is null ? columns : columns.Union([Schema.IndexOf(_label)]);

    internal override (ColumnBatch, int[]?) Apply(ColumnBatch batch, int[] from, int[] to, DataSchema schema, BatchPool pool)
    {
        var labels = _label is null ? null : batch.ReadDoubles(_label, MissingNumbers.NaN);
        var kept = new int[batch.Rows];
        int count = 0;
        for (int row = 0; row < batch.Rows; row++)
            // The label is not NaN and zero: it is a negative, and may be left out.
            if (labels is not null && labels[row] != 0
                || (SampleExtensions.Draw(_seed, batch.Sources[row]) >> 11) * (1.0 / (1UL << 53)) < _fraction)
                kept[count++] = row;
        var chosen = Make(batch, schema, Array.ConvertAll(to, c => batch[Array.IndexOf(from, c)].Retain()));
        if (count == batch.Rows)
            return (chosen, null);
        using (chosen)
            return (chosen.Gather(kept.AsSpan(0, count), pool), kept[..count]);
    }
}

/// <summary>The rows that come first in the seed's random order, of all or of each class.</summary>
internal sealed class SampleRowsNode : OperatorNode
{
    private readonly long _rows;
    private readonly int _seed;
    private readonly string[] _by;

    public SampleRowsNode(IDataHandle data, long rows, int seed, string[] by) : base(data)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        foreach (var name in by)
            Inputs[0].Schema.IndexOf(name);
        (_rows, _seed, _by) = (rows, seed, by);
    }

    public override DataSchema Schema => Inputs[0].Schema;
    internal override string Settings => $"{_rows} {_seed} {string.Join('|', _by)}";

    protected override async ValueTask<ScanNode> PrepareAsync(BatchPool pool, CancellationToken ct)
    {
        var result = new SpillTable(Schema, pool: pool);
        using var memory = pool.Reserve();
        using var classes = new KeyTable([.. _by.Select(name => Schema[name].Type)], missingMatches: true, pool);
        try
        {
            // First the last row that each class takes, by its draw and then its place.
            var taken = new List<PriorityQueue<(ulong, long), (ulong, long)>>();
            var latestFirst = Comparer<(ulong, long)>.Create((a, b) => b.CompareTo(a));
            long held = 0, place = 0;
            string[]? read = _by.Length > 0 ? _by : Schema.Count > 0 ? [Schema[0].Name] : null;
            await using (var reader = Inputs[0].Read(new() { Columns = read, Pool = pool }))
                while (await reader.NextAsync(ct).ConfigureAwait(false) is { } batch)
                    using (batch)
                    {
                        ct.ThrowIfCancellationRequested();
                        var of = Classes(classes, batch);
                        for (int row = 0; row < batch.Rows; row++, place++)
                        {
                            int key = of?[row] ?? 0;
                            while (taken.Count <= key)
                                taken.Add(new(latestFirst));
                            var draw = (SampleExtensions.Draw(_seed, batch.Sources[row]), place);
                            if (taken[key].Count < _rows)
                            {
                                taken[key].Enqueue(draw, draw);
                                held++;
                            }
                            else if (_rows > 0)
                                taken[key].EnqueueDequeue(draw, draw);
                        }
                        long bytes = held * 48 + classes.Bytes + taken.Count * 64L;
                        if (bytes > memory.Bytes)
                            memory.Grow(bytes - memory.Bytes);
                    }
            var last = taken.Select(q => q.Count > 0 ? q.Peek() : ((ulong, long)?)null).ToArray();
            taken.Clear();

            place = 0;
            await using (var reader = Inputs[0].Read(new() { Pool = pool }))
                while (await reader.NextAsync(ct).ConfigureAwait(false) is { } batch)
                    using (batch)
                    {
                        ct.ThrowIfCancellationRequested();
                        var of = _by.Length > 0 ? classes.Find(Array.ConvertAll(_by, name => batch[name])) : null;
                        var kept = new List<int>();
                        for (int row = 0; row < batch.Rows; row++, place++)
                        {
                            int key = of?[row] ?? 0;
                            if (key >= 0 && key < last.Length && last[key] is { } end
                                && (SampleExtensions.Draw(_seed, batch.Sources[row]), place).CompareTo(end) <= 0)
                                kept.Add(row);
                        }
                        if (kept.Count > 0)
                            result.Add(kept.Count == batch.Rows ? batch.Retain()
                                : batch.Gather(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(kept), pool));
                    }
            return result;
        }
        catch (MemoryBudgetException error)
        {
            result.Dispose();
            throw new MemoryBudgetException(
                "The sample does not fit in memory: it keeps a number for each row it takes. Take fewer rows, use " +
                "Sample with a fraction, which needs no memory, or raise the pool's Budget. " + error.Message);
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private int[]? Classes(KeyTable classes, ColumnBatch batch)
        => _by.Length > 0 ? classes.Add(Array.ConvertAll(_by, name => batch[name])) : null;
}
