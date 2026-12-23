namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Scales column values to [scaleMin, scaleMax] range. The elements of a float[] column are scaled
/// each by their own range. The output is float.
/// Formula: (value - dataMin) / (dataMax - dataMin) * (scaleMax - scaleMin) + scaleMin
/// </summary>
public sealed class MinMaxNormalizeTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly float[] _dataMin;
    private readonly float[] _dataMax;
    private readonly float _scaleMin;
    private readonly float _scaleMax;

    public string ColumnName => _columnName;
    public string? OutputColumnName => _outputColumnName;
    /// <summary>One value per element; a scalar column has one.</summary>
    public IReadOnlyList<float> DataMin => _dataMin;
    public IReadOnlyList<float> DataMax => _dataMax;
    public float ScaleMin => _scaleMin;
    public float ScaleMax => _scaleMax;

    public MinMaxNormalizeTransform(
        string columnName,
        IReadOnlyList<float> dataMin,
        IReadOnlyList<float> dataMax,
        float scaleMin = 0f,
        float scaleMax = 1f,
        string? outputColumnName = null)
    {
        if (dataMin.Count != dataMax.Count)
            throw new ArgumentException($"There are {dataMin.Count} minimums but {dataMax.Count} maximums.", nameof(dataMax));

        _columnName = columnName;
        _outputColumnName = outputColumnName;
        _dataMin = [.. dataMin];
        _dataMax = [.. dataMax];
        _scaleMin = scaleMin;
        _scaleMax = scaleMax;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Features)];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        _ = inputSchema.FindByName(_columnName)
            ?? throw new InvalidOperationException($"Column '{_columnName}' not found.");

        return ColumnNormalizer.GetOutputSchema(inputSchema, _columnName, _outputColumnName);
    }

    public IDataHandle Apply(IDataHandle input)
        => ColumnNormalizer.Apply(
            input, GetOutputSchema(input.Schema), _columnName, _outputColumnName, _dataMin.Length,
            (i, value) =>
            {
                float range = _dataMax[i] - _dataMin[i];
                float scale = (_scaleMax - _scaleMin) / (range == 0 ? 1f : range);
                return (value - _dataMin[i]) * scale + _scaleMin;
            });
}

/// <summary>
/// Fits a MinMaxNormalizeTransform by scanning data for min/max. NaN is ignored.
/// </summary>
public sealed class MinMaxNormalizeLearner : ILearner, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string? _outputColumnName;
    private readonly float _scaleMin;
    private readonly float _scaleMax;

    public MinMaxNormalizeLearner(
        string columnName,
        float scaleMin = 0f,
        float scaleMax = 1f,
        string? outputColumnName = null)
    {
        _columnName = columnName;
        _scaleMin = scaleMin;
        _scaleMax = scaleMax;
        _outputColumnName = outputColumnName;
    }

    public IObservable<ProgressEvent> Progress => new ProgressSubject();

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Features)];

    public ISchema GetOutputSchema(ISchema inputSchema)
        => new MinMaxNormalizeTransform(_columnName, [0], [1], _scaleMin, _scaleMax, _outputColumnName)
            .GetOutputSchema(inputSchema);

    public IModel Fit(LearnerInput input)
    {
        input.RefuseInitialModel(this);

        float[]? min = null, max = null;
        foreach (var values in ColumnNormalizer.ReadTrainingRows(input.TrainData, _columnName))
        {
            if (min is null || max is null)
            {
                min = new float[values.Length];
                max = new float[values.Length];
                Array.Fill(min, float.PositiveInfinity);
                Array.Fill(max, float.NegativeInfinity);
            }
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] < min[i]) min[i] = values[i];
                if (values[i] > max[i]) max[i] = values[i];
            }
        }

        // An element that was always NaN has no range.
        for (int i = 0; i < min!.Length; i++)
            if (min[i] > max![i]) min[i] = max[i] = 0;

        var transform = new MinMaxNormalizeTransform(
            _columnName, min, max!, _scaleMin, _scaleMax, _outputColumnName);

        return new Model(transform, new NormalizationParameters(min, max!));
    }

    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        => Task.FromResult(Fit(input));
}

/// <summary>One value per element of the column; a scalar column has one.</summary>
public sealed record NormalizationParameters(float[] Min, float[] Max) : ILearnedParameters;
