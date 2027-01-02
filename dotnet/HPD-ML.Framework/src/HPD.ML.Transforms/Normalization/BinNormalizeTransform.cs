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

        using var room = new AllRows("Quantile binning (ILearner.BinNormalize)");
        List<float>[]? sorted = null;
        foreach (var values in ColumnNormalizer.ReadTrainingRows(input.TrainData, _columnName, ct))
        {
            sorted ??= [.. values.Select(_ => new List<float>())];
            room.Add(values.Length * 2L * sizeof(float)); // a list grows by doubling
            for (int i = 0; i < values.Length; i++)
                if (!float.IsNaN(values[i])) sorted[i].Add(values[i]);
        }

        var edges = Array.ConvertAll(sorted!, values =>
        {
            ct.ThrowIfCancellationRequested();
            values.Sort();
            var quantiles = new float[_numBins - 1];
            for (int i = 0; i < quantiles.Length && values.Count > 0; i++)
            {
                int idx = (int)((i + 1.0) / _numBins * values.Count);
                quantiles[i] = values[Math.Min(idx, values.Count - 1)];
            }
            return quantiles;
        });

        var transform = new BinNormalizeTransform(_columnName, edges, _outputColumnName);
        return new Model(transform, new BinParameters(edges), input.TrainData.Schema);
    }
}

/// <summary>The bin edges of each element of the column; a scalar column has one list.</summary>
public sealed record BinParameters(float[][] Edges) : ILearnedParameters;
