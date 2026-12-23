namespace HPD.ML.Core;

using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;

/// <summary>Splits rows at random. The parts are views of the same data, not copies, and keep its row order.</summary>
public static class SplitExtensions
{
    extension(IDataHandle data)
    {
        /// <summary>Splits into training and test data.</summary>
        /// <param name="testFraction">The part of the rows that goes to Test, rounded down. 0 or 1 leaves one side empty.</param>
        /// <param name="seed">The same seed gives the same split. Default: another split every time.</param>
        /// <exception cref="ArgumentOutOfRangeException">The fraction is not from 0 to 1.</exception>
        /// <exception cref="InvalidOperationException">There are too few rows to give both sides one.</exception>
        public (IDataHandle Train, IDataHandle Test) Split(double testFraction = 0.2, int? seed = null)
        {
            if (!(testFraction is >= 0 and <= 1))
                throw new ArgumentOutOfRangeException(nameof(testFraction), testFraction,
                    "The test fraction must be from 0 to 1, such as 0.2 for a fifth of the rows.");

            var (rows, order) = Shuffled(data, seed);
            // Rounded first, because 0.29 * 100 is 28.999999999999996.
            int testCount = (int)Math.Floor(Math.Round(order.Length * testFraction, 6));
            if (testFraction is > 0 and < 1 && (testCount == 0 || testCount == order.Length))
                throw new InvalidOperationException(FormattableString.Invariant(
                    $"{order.Length} rows are too few to split with a test fraction of {testFraction}: one side would be empty. Use more rows or another fraction."));

            return (View(rows, order[testCount..]), View(rows, order[..testCount]));
        }

        /// <summary>Splits for cross-validation: every row is in the Test data of exactly one fold,
        /// and their sizes differ by at most one row.</summary>
        /// <param name="count">How many folds, at least 2 and at most one per row.</param>
        /// <param name="seed">The same seed gives the same folds. Default: other folds every time.</param>
        /// <exception cref="ArgumentOutOfRangeException">There are fewer than 2 folds, or more than rows.</exception>
        public IReadOnlyList<(IDataHandle Train, IDataHandle Test)> Folds(int count = 5, int? seed = null)
        {
            var (rows, order) = Shuffled(data, seed);
            if (count < 2 || count > order.Length)
                throw new ArgumentOutOfRangeException(nameof(count), count,
                    $"The number of folds must be at least 2 and at most the number of rows, which is {order.Length}.");

            var folds = new (IDataHandle, IDataHandle)[count];
            for (int f = 0; f < count; f++)
            {
                int start = (int)((long)f * order.Length / count);
                int end = (int)((f + 1L) * order.Length / count);
                folds[f] = (View(rows, [.. order[..start], .. order[end..]]), View(rows, order[start..end]));
            }
            return folds;
        }
    }

    private static (IDataHandle Rows, int[] Order) Shuffled(IDataHandle data, int? seed)
    {
        var rows = data.Materialize();
        var order = Enumerable.Range(0, (int)(rows.RowCount
            ?? throw new InvalidOperationException("Cannot split data with unknown row count."))).ToArray();
        (seed.HasValue ? new Random(seed.Value) : Random.Shared).Shuffle(order);
        return (rows, order);
    }

    private static IndexedDataHandle View(IDataHandle rows, int[] indices)
    {
        Array.Sort(indices);
        return new IndexedDataHandle(rows, indices);
    }
}

/// <summary>
/// View over a subset of rows from a materialized DataHandle, selected by index.
/// </summary>
internal sealed class IndexedDataHandle : IDataHandle
{
    private readonly IDataHandle _source;
    private readonly int[] _indices;

    public IndexedDataHandle(IDataHandle source, int[] indices)
    {
        _source = source;
        _indices = indices;
    }

    public ISchema Schema => _source.Schema;
    public long? RowCount => _indices.Length;
    public OrderingPolicy Ordering => OrderingPolicy.Ordered;
    public MaterializationCapabilities Capabilities => MaterializationCapabilities.CursorOnly;

    public IRowCursor GetCursor(IEnumerable<string> columnsNeeded)
        => new IndexedCursor(_source, _indices, columnsNeeded);

    public IDataHandle Materialize()
    {
        // Build a sorted order for sequential cursor scan, then scatter to output positions.
        var sortedOrder = Enumerable.Range(0, _indices.Length)
            .OrderBy(i => _indices[i])
            .ToArray();

        var columns = new Dictionary<string, Array>();
        foreach (var col in Schema.Columns)
        {
            var values = new object?[_indices.Length];
            using var cursor = _source.GetCursor([col.Name]);
            int srcRow = 0;
            int scanIdx = 0;

            while (cursor.MoveNext() && scanIdx < sortedOrder.Length)
            {
                int outputPos = sortedOrder[scanIdx];
                if (srcRow == _indices[outputPos])
                {
                    values[outputPos] = cursor.Current.GetValue<object?>(col.Name);
                    scanIdx++;
                }
                srcRow++;
            }

            columns[col.Name] = Materializer.ToArray(col.Type, values);
        }
        return Materializer.Create(_source.Schema, columns);
    }

    public async IAsyncEnumerable<IRow> StreamRows(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var cursor = GetCursor(Schema.Columns.Select(c => c.Name));
        while (cursor.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            yield return cursor.Current;
        }
    }

    public bool TryGetColumnBatch<T>(
        string columnName, int startRow, int rowCount,
        out ReadOnlyTensorSpan<T> batch) where T : unmanaged, INumber<T>
    {
        batch = default;
        return false;
    }
}

internal sealed class IndexedCursor : IRowCursor
{
    private readonly IDataHandle _source;
    private readonly int[] _indices;
    private readonly IEnumerable<string> _columns;
    private IRowCursor? _inner;
    private int _position = -1;
    private int _sourceRow = -1;

    public IndexedCursor(IDataHandle source, int[] indices, IEnumerable<string> columns)
    {
        _source = source;
        _indices = indices;
        _columns = columns;
        _inner = source.GetCursor(columns);
    }

    public IRow Current => _inner!.Current;

    public bool MoveNext()
    {
        _position++;
        if (_position >= _indices.Length) return false;

        int target = _indices[_position];
        while (_sourceRow < target)
        {
            if (!_inner!.MoveNext()) return false;
            _sourceRow++;
        }
        return true;
    }

    public void Dispose() => _inner?.Dispose();
}
