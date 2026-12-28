namespace HPD.ML.TimeSeries;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public sealed record SsaForecastOptions
{
    public int WindowSize { get; init; } = 8;
    public int SeriesLength { get; init; } = 0;
    /// <summary>
    /// How many patterns of the series the model follows, at most one less than the window. 0 to choose it: the number
    /// that predicts the end of the series best after learning from what comes before.
    /// </summary>
    public int Rank { get; init; } = 0;
    public int Horizon { get; init; } = 5;
    public float ConfidenceLevel { get; init; } = 0.95f;
}

/// <summary>
/// Trains an SSA model for forecasting.
/// Identical SVD training to SsaAnomalyLearner, but returns a SsaForecaster transform.
/// </summary>
public sealed class SsaForecastingLearner : ILearner, IRequiresColumns
{
    private readonly string _inputColumn;
    private readonly SsaForecastOptions _options;
    private readonly ProgressSubject _progress = new();

    public SsaForecastingLearner(
        string inputColumn = "Value",
        SsaForecastOptions? options = null)
    {
        _inputColumn = inputColumn;
        _options = options ?? new SsaForecastOptions();
    }

    public IObservable<ProgressEvent> Progress => _progress;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_inputColumn, ColumnKind.Number)];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var extra = new Schema([
            new Column("Forecast", FieldType.Vector<float>(_options.Horizon)),
            new Column("LowerBound", FieldType.Vector<float>(_options.Horizon)),
            new Column("UpperBound", FieldType.Vector<float>(_options.Horizon))
        ]);
        return inputSchema.MergeHorizontal(extra, ConflictPolicy.LastWriterWins);
    }

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        var series = SsaTrainer.MaterializeSeries(input.TrainData, _inputColumn, ct);
        var ssaParams = SsaTrainer.Train(
            series,
            _options.WindowSize,
            _options.SeriesLength,
            _options.Rank,
            horizon: _options.Horizon,
            ct);

        var forecaster = new SsaForecaster(
            ssaParams, _inputColumn, _options.Horizon, _options.ConfidenceLevel);

        _progress.OnCompleted();
        return new Model(new ScanTransformAdapter<SsaForecastState>(forecaster), ssaParams, input.TrainData.Schema);
    }
}
