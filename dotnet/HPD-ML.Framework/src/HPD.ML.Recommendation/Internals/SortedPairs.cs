namespace HPD.ML.Recommendation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The rows of some users or items, one user or item after another: of each row the other one and a number.
/// </summary>
/// <param name="From">The first of them here, and <paramref name="To"/> the one after the last.</param>
/// <param name="Base">The place among all rows of the first row here.</param>
internal readonly record struct PairChunk(int From, int To, int Base, int[] Others, float[] Values);

/// <summary>The training rows by user or by item, in memory or on disk.</summary>
internal interface IPairRows
{
    /// <summary>Where the rows of each one start among all rows, and then the count of all.</summary>
    int[] Starts { get; }

    int Count => Starts.Length - 1;

    /// <summary>All rows, some users or items at a time, each with all of its rows. A chunk lasts until the next one.</summary>
    void Chunks(Action<PairChunk> work, CancellationToken ct);
}

/// <summary>Rows in a sorted table, which is read through once for every pass over them.</summary>
internal sealed class SortedPairs : IPairRows, IDisposable
{
    private const int MostRows = 1 << 20;

    private readonly IDataHandle _sorted;
    private readonly string _other;
    private readonly Func<double, float> _value;
    private readonly MemoryReservation _memory;
    private readonly int _room;
    private readonly int[] _others;
    private readonly float[] _values;

    /// <param name="sorted">Rows in the order of the users or items whose rows <paramref name="starts"/> counts.</param>
    /// <param name="other">The column of the other one.</param>
    /// <param name="value">Makes the number of a row from the column Value.</param>
    public SortedPairs(IDataHandle sorted, int[] starts, string other, Func<double, float> value)
    {
        (_sorted, Starts, _other, _value) = (sorted, starts, other, value);
        int most = 1;
        for (int one = 0; one + 1 < starts.Length; one++)
            most = Math.Max(most, starts[one + 1] - starts[one]);
        long rows = Math.Min(starts[^1], Math.Clamp(AllRows.Most(BatchPool.Shared) / 32, 1, MostRows));
        _room = (int)Math.Max(most, rows);
        _memory = BatchPool.Shared.Reserve(_room * 8L);
        (_others, _values) = (new int[_room], new float[_room]);
    }

    public int[] Starts { get; }

    public void Chunks(Action<PairChunk> work, CancellationToken ct)
    {
        int from = 0, to = 0, filled = 0, wanted = 0, count = Starts.Length - 1;
        Next();
        foreach (var batch in _sorted.Batches(new() { Columns = [_other, "Value"] }, ct))
            using (batch)
                for (int row = 0; row < batch.Rows;)
                {
                    int take = Math.Min(wanted - filled, batch.Rows - row);
                    batch.Column<int>(_other).Values.Slice(row, take).CopyTo(_others.AsSpan(filled));
                    if (batch["Value"].Type.Kind == DataKind.Float32)
                    {
                        var values = batch.Column<float>("Value").Values;
                        for (int i = 0; i < take; i++)
                            _values[filled + i] = _value(values[row + i]);
                    }
                    else
                    {
                        var values = batch.Column<double>("Value").Values;
                        for (int i = 0; i < take; i++)
                            _values[filled + i] = _value(values[row + i]);
                    }
                    (filled, row) = (filled + take, row + take);
                    if (filled < wanted)
                        continue;
                    work(new(from, to, Starts[from], _others, _values));
                    from = to;
                    filled = 0;
                    Next();
                }

        // As many of the next ones as have room for all their rows, at least one.
        void Next()
        {
            while (to < count && (to == from || Starts[to + 1] - Starts[from] <= _room))
                to++;
            wanted = Starts[to] - Starts[from];
        }
    }

    public void Dispose() => _memory.Dispose();
}
