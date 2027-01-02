namespace HPD.ML.LightGBM;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// The rows of a LightGBM dataset. A first pass checks them and keeps what LightGBM needs of each row in any case: the
/// label, the weight and the sizes of the groups. The features, in which a missing value is NaN, as LightGBM takes it,
/// are read again where they are needed, and never held as a whole: LightGBM keeps them as bins.
/// </summary>
internal sealed class LightGbmRows : IDisposable
{
    private readonly TrainingRows<byte> _features;

    private LightGbmRows(TrainingRows<byte> features, float[] labels, float[]? weights, int[]? groups)
        => (_features, Labels, Weights, Groups) = (features, labels, weights, groups);

    public int Rows => _features.Count;
    public int Width => _features.Width;
    public float[] Labels { get; }
    public float[]? Weights { get; }
    public int[]? Groups { get; }

    /// <param name="check">Called with each batch's features and labels, in order, for what depends on the objective.</param>
    public static LightGbmRows Read(
        IDataHandle data, string featureColumn, string labelColumn, string? weightColumn, string? groupColumn,
        Action<RowBlock<byte>, float[]>? check, CancellationToken ct)
    {
        var labels = new List<float[]>();
        var weights = new List<float[]>();
        var groups = new GroupSizes(groupColumn);
        bool anyWeight = false;
        var features = TrainingRows<byte>.Read(
            data, featureColumn, null, null,
            (block, batch) =>
            {
                var these = batch.ReadSingles(labelColumn);
                labels.Add(these);
                if (weightColumn is not null)
                {
                    var given = batch.ReadSingles(weightColumn);
                    int bad = Array.FindIndex(given, w => !(w >= 0 && float.IsFinite(w)));
                    if (bad >= 0)
                        throw new InvalidOperationException(
                            $"Row {block.First + bad} of the weight column '{weightColumn}' is {given[bad]}. A weight must be 0 or more, and finite.");
                    anyWeight |= given.AsSpan().ContainsAnyExcept(0f);
                    weights.Add(given);
                }
                if (groupColumn is not null)
                    groups.Add(batch.ReadValues(groupColumn));
                check?.Invoke(block, these);
            },
            ct, MissingNumbers.NaN,
            others: [.. new[] { labelColumn, weightColumn, groupColumn }.OfType<string>()], hold: false);
        try
        {
            if (features.Count == 0)
                throw new InvalidOperationException("LightGBM cannot train or validate on data with no rows.");
            if (features.Width == 0)
                throw new InvalidOperationException($"The vectors in column '{featureColumn}' are empty, so there is nothing to learn from.");
            if (weightColumn is not null && !anyWeight)
                throw new InvalidOperationException($"Every weight in '{weightColumn}' is 0, so there is nothing to learn from.");
            return new(
                features, [.. labels.SelectMany(l => l)], weightColumn is null ? null : [.. weights.SelectMany(w => w)],
                groupColumn is null ? null : groups.Result());
        }
        catch
        {
            features.Dispose();
            throw;
        }
    }

    /// <summary>The features, stretch by stretch in order.</summary>
    public IEnumerable<RowBlock<byte>> Features() => _features.InOrder();

    /// <summary>The features of these rows, one after another.</summary>
    public float[] Gather(ReadOnlySpan<int> rows) => _features.Gather(rows);

    /// <summary>The whole matrix and what goes with it, for looking at it.</summary>
    public void Deconstruct(
        out float[] matrix, out float[] labels, out float[]? weights, out int[]? groups, out int rows, out int width)
        => (matrix, labels, weights, groups, rows, width)
            = (Gather([.. Enumerable.Range(0, Rows)]), Labels, Weights, Groups, Rows, Width);

    public void Dispose() => _features.Dispose();

    /// <summary>The number of rows of each group, whose rows must follow each other.</summary>
    private sealed class GroupSizes(string? name)
    {
        private readonly List<int> _sizes = [];
        private readonly HashSet<object> _seen = [];
        private object? _current;
        private int _row, _start;

        public void Add(object?[] column)
        {
            foreach (var value in column)
            {
                var group = value
                    ?? throw new InvalidOperationException($"Row {_row} of the group column '{name}' has no value.");
                if (_current is null || !Equals(_current, group))
                {
                    if (_current is not null)
                        _sizes.Add(_row - _start);
                    if (!_seen.Add(group))
                        throw new InvalidOperationException(
                            $"The rows of group {group} in '{name}' do not follow each other: it starts again at " +
                            $"row {_row}. Sort the data by group.");
                    (_current, _start) = (group, _row);
                }
                _row++;
            }
        }

        public int[] Result() => [.. _sizes, _row - _start];
    }
}
