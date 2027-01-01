namespace HPD.ML.TimeSeries;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// IScanTransform for IID spike detection.
/// No model — the input value IS the raw anomaly score.
/// Applies KDE p-value and optional martingale scoring.
/// </summary>
public sealed class IidSpikeDetector : IScanTransform<IidAnomalyState>, IRequiresColumns
{
    private readonly string _inputColumn;
    private readonly AlertingMode _alerting;
    private readonly double _threshold;
    private readonly AnomalySide _side;
    private readonly MartingaleType _martingale;
    private readonly int _scoreWindowSize;

    public string InputColumn => _inputColumn;
    public AlertingMode Alerting => _alerting;
    public double Threshold => _threshold;
    public AnomalySide Side => _side;
    public MartingaleType Martingale => _martingale;
    public int ScoreWindowSize => _scoreWindowSize;

    public IidSpikeDetector(
        string inputColumn = "Value",
        AlertingMode alerting = AlertingMode.PValueScore,
        double threshold = 0.01,
        AnomalySide side = AnomalySide.TwoSided,
        MartingaleType martingale = MartingaleType.None,
        int scoreWindowSize = 100)
    {
        _inputColumn = inputColumn;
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
        new("PValue", DataType.Float32)
    ];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Added);

    public IidAnomalyState InitializeState() => new(_scoreWindowSize);

    public (IidAnomalyState NextState, ColumnBatch Output) Process(IidAnomalyState state, ColumnBatch rows)
    {
        var values = rows.ReadSingles(_inputColumn);
        var alert = new bool[values.Length];
        var rawScore = new float[values.Length];
        var pValue = new float[values.Length];
        for (int i = 0; i < values.Length; i++)
            (alert[i], rawScore[i], pValue[i]) = Step(state, values[i]);

        return (state, rows.With(
            (Added[0], ColumnData.From<bool>(alert)),
            (Added[1], ColumnData.From<float>(rawScore)),
            (Added[2], ColumnData.From<float>(pValue))));
    }

    private (bool Alert, float RawScore, float PValue) Step(IidAnomalyState state, double rawScore)
    {
        state.RowCount++;

        double pValue = AnomalyScorer.ComputeKdePValue(rawScore, state.ScoreHistory, _side);

        if (_martingale != MartingaleType.None)
            state.LogMartingale = AnomalyScorer.UpdateMartingale(
                state.LogMartingale, pValue, _martingale);

        bool alert = AnomalyScorer.ShouldAlert(rawScore, pValue, state.LogMartingale, _alerting, _threshold);

        state.ScoreHistory.Push(rawScore);

        return (alert, (float)rawScore, (float)pValue);
    }

    public IStateSerializer<IidAnomalyState> StateSerializer => new IidAnomalyStateSerializer(_scoreWindowSize);

    public IDataHandle Apply(IDataHandle input) => input.Scan(this);
}
