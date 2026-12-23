namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Normalizes to zero mean and unit variance (z-score normalization). The elements of a float[] column
/// are each normalized on their own. The output is float.
/// Formula: (value - mean) / stddev
/// </summary>
public sealed class MeanVarianceNormalizeTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly double[] _mean;
    private readonly double[] _stdDev;

    public string ColumnName => _columnName;
    public string? OutputColumnName => _outputColumnName;
    /// <summary>One value per element; a scalar column has one.</summary>
    public IReadOnlyList<double> Mean => _mean;
    public IReadOnlyList<double> StdDev => _stdDev;

    public MeanVarianceNormalizeTransform(
        string columnName,
        IReadOnlyList<double> mean,
        IReadOnlyList<double> stdDev,
        string? outputColumnName = null)
    {
        if (mean.Count != stdDev.Count)
            throw new ArgumentException($"There are {mean.Count} means but {stdDev.Count} standard deviations.", nameof(stdDev));

        _columnName = columnName;
        _outputColumnName = outputColumnName;
        _mean = [.. mean];
        _stdDev = [.. stdDev.Select(s => s == 0 ? 1.0 : s)];
    }

    public TransformProperties Properties => new() { PreservesRowCount = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Features)];

    public ISchema GetOutputSchema(ISchema inputSchema)
        => ColumnNormalizer.GetOutputSchema(inputSchema, _columnName, _outputColumnName);

    public IDataHandle Apply(IDataHandle input)
        => ColumnNormalizer.Apply(
            input, GetOutputSchema(input.Schema), _columnName, _outputColumnName, _mean.Length,
            (i, value) => (float)((value - _mean[i]) / _stdDev[i]));
}

/// <summary>
/// Fits a MeanVarianceNormalizeTransform by computing column statistics. NaN is ignored.
/// </summary>
public sealed class MeanVarianceNormalizeLearner : ILearner, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;

    public MeanVarianceNormalizeLearner(
        string columnName,
        string? outputColumnName = null)
    {
        _columnName = columnName;
        _outputColumnName = outputColumnName;
    }

    public IObservable<ProgressEvent> Progress => new ProgressSubject();

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Features)];

    public ISchema GetOutputSchema(ISchema inputSchema)
        => ColumnNormalizer.GetOutputSchema(inputSchema, _columnName, _outputColumnName);

    public IModel Fit(LearnerInput input)
    {
        input.RefuseInitialModel(this);

        double[]? mean = null, squares = null; // squares: the sum of squared distances to the mean
        long[]? count = null;
        foreach (var values in ColumnNormalizer.ReadTrainingRows(input.TrainData, _columnName))
        {
            mean ??= new double[values.Length];
            squares ??= new double[values.Length];
            count ??= new long[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                if (float.IsNaN(values[i])) continue;

                // Welford's method. Subtracting the squared mean from the mean square loses all digits
                // when the values are large and close together.
                double distance = values[i] - mean[i];
                mean[i] += distance / ++count[i];
                squares[i] += distance * (values[i] - mean[i]);
            }
        }

        var stdDev = squares!.Select((sum, i) => count![i] > 0 ? Math.Sqrt(sum / count[i]) : 0).ToArray();
        var transform = new MeanVarianceNormalizeTransform(
            _columnName, mean!, stdDev, _outputColumnName);

        return new Model(transform, new MeanVarianceParameters(mean!, stdDev));
    }

    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        => Task.FromResult(Fit(input));
}

/// <summary>One value per element of the column; a scalar column has one.</summary>
public sealed record MeanVarianceParameters(double[] Mean, double[] StdDev) : ILearnedParameters;
