namespace HPD.ML.TimeSeries;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// IScanTransform for SSA-based change point detection.
/// Same scoring as spike detection but with martingale-based alerting
/// and martingale reset on alert (cooldown).
/// </summary>
public sealed class SsaChangePointDetector : IScanTransform<SsaAnomalyState>, IRequiresColumns
{
    private readonly SsaModelParameters _params;
    private readonly string _inputColumn;
    private readonly ErrorFunction _errorFunction;
    private readonly AlertingMode _alerting;
    private readonly double _threshold;
    private readonly AnomalySide _side;
    private readonly MartingaleType _martingale;
    private readonly int _scoreWindowSize;

    public SsaModelParameters Parameters => _params;
    public string InputColumn => _inputColumn;
    public ErrorFunction ErrorFunction => _errorFunction;
    public AlertingMode Alerting => _alerting;
    public double Threshold => _threshold;
    public AnomalySide Side => _side;
    public MartingaleType Martingale => _martingale;
    public int ScoreWindowSize => _scoreWindowSize;

    public SsaChangePointDetector(
        SsaModelParameters parameters,
        string inputColumn,
        ErrorFunction errorFunction = ErrorFunction.SignedDifference,
        AlertingMode alerting = AlertingMode.MartingaleScore,
        double threshold = 100,
        AnomalySide side = AnomalySide.TwoSided,
        MartingaleType martingale = MartingaleType.Power,
        int scoreWindowSize = 100)
    {
        _params = parameters;
        _inputColumn = inputColumn;
        _errorFunction = errorFunction;
        _alerting = alerting;
        _threshold = threshold;
        _side = side;
        _martingale = martingale;
        _scoreWindowSize = scoreWindowSize;
    }

    public TransformProperties Properties => new()
    {
        IsStateful = true,
        RequiresOrdering = true,
        PreservesRowCount = true
    };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_inputColumn, ColumnKind.Number)];

    private static readonly DataField[] Added =
    [
        new("Alert", DataType.Bool),
        new("RawScore", DataType.Float32),
        new("PValue", DataType.Float32),
        new("MartingaleScore", DataType.Float32)
    ];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Added);

    public SsaAnomalyState InitializeState()
        => new(_params, _scoreWindowSize);

    public (SsaAnomalyState NextState, ColumnBatch Output) Process(SsaAnomalyState state, ColumnBatch rows)
    {
        var values = rows.ReadSingles(_inputColumn);
        var alert = new bool[values.Length];
        var rawScore = new float[values.Length];
        var pValue = new float[values.Length];
        var martingaleScore = new float[values.Length];
        for (int i = 0; i < values.Length; i++)
            (alert[i], rawScore[i], pValue[i], martingaleScore[i]) = Step(state, values[i]);

        return (state, rows.With(
            (Added[0], ColumnData.From<bool>(alert)),
            (Added[1], ColumnData.From<float>(rawScore)),
            (Added[2], ColumnData.From<float>(pValue)),
            (Added[3], ColumnData.From<float>(martingaleScore))));
    }

    private (bool Alert, float RawScore, float PValue, float MartingaleScore) Step(SsaAnomalyState state, double observation)
    {
        state.RowCount++;

        if (!state.ObservationWindow.IsFull)
        {
            state.ObservationWindow.Push(observation);
            return (false, 0, 0.5f, 0);
        }

        double predicted = SsaSpikeDetector.PredictFromAR(state);
        double rawScore = AnomalyScorer.ComputeRawScore(observation, predicted, _errorFunction);
        double pValue = AnomalyScorer.ComputeKdePValue(rawScore, state.ScoreHistory, _side);
        state.LogMartingale = AnomalyScorer.UpdateMartingale(
            state.LogMartingale, pValue, _martingale);

        bool alert = AnomalyScorer.ShouldAlert(
            rawScore, pValue, state.LogMartingale, _alerting, _threshold);

        // Change point specific: on alert, reset martingale (cooldown)
        if (alert)
            state.LogMartingale = 0;

        state.ObservationWindow.Push(observation);
        state.ScoreHistory.Push(rawScore);
        SsaSpikeDetector.UpdateSsaState(state);

        return (alert, (float)rawScore, (float)pValue, (float)Math.Exp(state.LogMartingale));
    }

    public IStateSerializer<SsaAnomalyState> StateSerializer => new SsaAnomalyStateSerializer(_params, _scoreWindowSize);

    public IDataHandle Apply(IDataHandle input) => input.Scan(this);
}
