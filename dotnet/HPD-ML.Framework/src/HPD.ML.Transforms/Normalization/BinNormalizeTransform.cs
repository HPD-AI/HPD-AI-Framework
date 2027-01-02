namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Assigns values to bins using equal-density (quantile) binning.
/// Output is the bin index normalized to [0, 1], as float. NaN stays NaN.
/// The elements of a vector column each have their own bins.
/// </summary>
public sealed class BinNormalizeTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly float[][] _binEdges;

    public string ColumnName => _columnName;
    public string? OutputColumnName => _outputColumnName;
    /// <summary>The ascending edges of each element; a scalar column has one list. A bin includes its upper edge.</summary>
    public IReadOnlyList<IReadOnlyList<float>> BinEdges => _binEdges;

    public BinNormalizeTransform(
        string columnName,
        IReadOnlyList<IReadOnlyList<float>> binEdges,
        string? outputColumnName = null)
    {
        _columnName = columnName;
        _binEdges = [.. binEdges.Select(e => e.ToArray())];
        _outputColumnName = outputColumnName;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Features)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => ColumnNormalizer.GetOutputSchema(inputSchema, _columnName, _outputColumnName);

    public IDataHandle Apply(IDataHandle input)
        => ColumnNormalizer.Apply(
            input, this.OutputSchemaFor(input.Schema), _columnName, _outputColumnName, _binEdges.Length,
            (i, value) =>
            {
                var edges = _binEdges[i];
                if (float.IsNaN(value)) return value;
                return edges.Length > 0 ? (float)Bin(edges, value) / edges.Length : 0f;
            });

    /// <summary>
    /// The number of edges below the value. Edges repeat when many values are equal, as in a one-hot vector,
    /// so this cannot be Array.BinarySearch, which finds any one of them.
    /// </summary>
    private static int Bin(float[] edges, float value)
    {
        int low = 0, high = edges.Length;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (edges[middle] < value) low = middle + 1;
            else high = middle;
        }
        return low;
    }
}

/// <summary>
/// Fits a BinNormalizeTransform by computing quantile boundaries. NaN is ignored.
/// </summary>
public sealed class BinNormalizeLearner : ILearner, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly int _numBins;

    public BinNormalizeLearner(string columnName, int numBins = 10, string? outputColumnName = null)
    {
        _columnName = columnName;
        _numBins = numBins;
        _outputColumnName = outputColumnName;
    }

    public IObservable<ProgressEvent> Progress => new ProgressSubject();

    public bool LearnsFromLabels => false;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Features)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => ColumnNormalizer.GetOutputSchema(inputSchema, _columnName, _outputColumnName);

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        using var read = new Reread(input.TrainData, [_columnName], ct);
        int? width = null;
        long rows = 0;
        bool first = true;
        using var ranks = Ranks.Find("Quantile binning (ILearner.BinNormalize)", sink =>
        {
            read.Each(batch =>
            {
                var matrix = ColumnNormalizer.ReadTrainingBatch(batch, _columnName, ref width);
                if (matrix.Rows == 0)
                    return;
                if (first)
                    rows += matrix.Rows;
                sink.Begin(matrix.Width);
                var there = new float[matrix.Rows];
                for (int i = 0; i < matrix.Width; i++)
                {
                    int count = 0;
                    for (int row = 0; row < matrix.Rows; row++)
                        if (matrix.Values[row * matrix.Width + i] is var value && !float.IsNaN(value))
                            there[count++] = value;
                    sink.Add(i, there.AsSpan(0, count));
                }
            });
            first = false;
            if (width is null)
                throw ColumnNormalizer.NoRows(_columnName);
        }, (_, count) =>
        {
            var places = new long[count == 0 ? 0 : _numBins - 1];
            for (int i = 0; i < places.Length; i++)
                places[i] = Math.Min((long)((i + 1.0) / _numBins * count), count - 1);
            return places;
        }, ct: ct);

        var edges = new float[width!.Value][];
        for (int i = 0; i < edges.Length; i++)
            edges[i] = ranks.Count(i) == 0 ? new float[_numBins - 1] : ranks.Of(i);

        var transform = new BinNormalizeTransform(_columnName, edges, _outputColumnName);
        return new Model(transform, new BinParameters(edges) { Rows = rows, Passes = ranks.Passes }, input.TrainData.Schema);
    }
}

/// <summary>The bin edges of each element of the column; a scalar column has one list.</summary>
public sealed record BinParameters(float[][] Edges) : ILearnedParameters
{
    /// <summary>The training rows that the edges were found in; 0 in a model that was loaded, as it is not saved.</summary>
    public long Rows { get; init; }

    /// <summary>How many times they were read; more than once where they did not fit in memory.</summary>
    public int Passes { get; init; }
}
