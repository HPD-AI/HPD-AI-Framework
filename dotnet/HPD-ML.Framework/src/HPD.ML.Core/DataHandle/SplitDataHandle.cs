namespace HPD.ML.Core;

using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;

/// <summary>
/// Splits rows, at random or as a <see cref="SplitBy"/> says. The parts are views of the same data, not copies, and
/// keep its row order.
/// </summary>
public static class SplitExtensions
{
    extension(IDataHandle data)
    {
        /// <summary>Splits into training and test data.</summary>
        /// <param name="testFraction">The part of the rows that goes to Test, rounded down. 0 or 1 leaves one side empty.</param>
        /// <param name="by">What must be kept apart or shared alike. Default: rows are taken at random.</param>
        /// <param name="seed">The same seed gives the same split of the same rows. Default: another split every time.</param>
        /// <exception cref="ArgumentOutOfRangeException">The fraction is not from 0 to 1.</exception>
        /// <exception cref="InvalidOperationException">
        /// There are too few rows, groups or times to give both sides one, or the column of <paramref name="by"/> is
        /// missing, has a row without a value, or holds values of the wrong type.
        /// </exception>
        public (IDataHandle Train, IDataHandle Test) Split(double testFraction = 0.2, SplitBy? by = null, int? seed = null)
        {
            if (!(testFraction is >= 0 and <= 1))
                throw new ArgumentOutOfRangeException(nameof(testFraction), testFraction,
                    "The test fraction must be from 0 to 1, such as 0.2 for a fifth of the rows.");

            var (rows, count) = Read(data);
            var (train, test) = Splitter.Split(rows, count, testFraction, by, Random(seed));
            return (View(rows, train), View(rows, test));
        }

        /// <summary>
        /// Splits for cross-validation. Every row is in the Test data of exactly one fold, except with
        /// <see cref="SplitBy.Time"/>, which says what it does.
        /// </summary>
        /// <param name="count">How many folds, at least 2 and at most one per row, or per group.</param>
        /// <param name="by">What must be kept apart or shared alike. Default: rows are taken at random.</param>
        /// <param name="seed">The same seed gives the same folds of the same rows. Default: other folds every time.</param>
        /// <exception cref="ArgumentOutOfRangeException">There are fewer than 2 folds, or more than rows or groups.</exception>
        /// <exception cref="InvalidOperationException">As for <c>Split</c>.</exception>
        public IReadOnlyList<(IDataHandle Train, IDataHandle Test)> Folds(int count = 5, SplitBy? by = null, int? seed = null)
        {
            var (rows, length) = Read(data);
            return Views(rows, Splitter.Folds(rows, length, count, by, Random(seed)));
        }

        /// <summary>
        /// The folds to measure a learner with. If it has groups (<see cref="IHasGroups"/>), no group is in both the
        /// training and the test data of a fold: without <paramref name="by"/> the folds are split by them.
        /// Cross-validation and tuning use this.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// <paramref name="by"/> would put a group of the learner on both sides, or the data has no column of its groups.
        /// </exception>
        /// <inheritdoc cref="extension(IDataHandle).Folds(int, SplitBy?, int?)" path="/param"/>
        public IReadOnlyList<(IDataHandle Train, IDataHandle Test)> FoldsFor(
            ILearner learner, int count = 5, SplitBy? by = null, int? seed = null)
        {
            var columns = (learner as IHasGroups)?.GroupColumns ?? [];
            if (columns.Count == 0)
                return data.Folds(count, by, seed);

            if (by is null && columns.Count > 1)
                throw new InvalidOperationException(
                    $"The learners group their rows by different columns: {string.Join(", ", columns)}. " +
                    "Pass SplitBy.Group with a column that keeps every one of these groups together.");
            by ??= SplitBy.Group(columns[0]);

            var (rows, length) = Read(data);
            var groups = columns.Select(column => Splitter.LearnerGroups(rows, length, column, by)).ToList();
            var folds = Splitter.Folds(rows, length, count, by, Random(seed));
            foreach (var group in groups)
                group.CheckApart(folds, by);
            return Views(rows, folds);
        }
    }

    private static Random Random(int? seed) => seed.HasValue ? new Random(seed.Value) : System.Random.Shared;

    private static (IDataHandle Rows, int Count) Read(IDataHandle data)
    {
        var rows = data.Materialize();
        return (rows, (int)(rows.RowCount
            ?? throw new InvalidOperationException("Cannot split data with unknown row count.")));
    }

    private static (IDataHandle, IDataHandle)[] Views(IDataHandle rows, (int[] Train, int[] Test)[] folds)
        => Array.ConvertAll(folds, fold => ((IDataHandle)View(rows, fold.Train), (IDataHandle)View(rows, fold.Test)));

    internal static IndexedDataHandle View(IDataHandle rows, int[] indices)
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
        var rows = Materializer.Read(_source);
        var columns = Schema.Columns.Select(c => c.Name).Distinct().ToDictionary(
            name => name, name => Materializer.Pick(Materializer.TypeOf(Schema, name), rows.Column(name), _indices));
        return Materializer.Create(Schema, columns, _indices.Length);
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
