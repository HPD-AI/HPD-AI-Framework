namespace HPD.ML.TimeSeries;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// IScanTransform for SSA-based spike detection.
/// Each observation: predict → score → p-value → alert.
/// </summary>
public sealed class SsaSpikeDetector : IScanTransform<SsaAnomalyState>, IRequiresColumns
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

    public SsaSpikeDetector(
        SsaModelParameters parameters,
        string inputColumn,
        ErrorFunction errorFunction = ErrorFunction.SignedDifference,
        AlertingMode alerting = AlertingMode.PValueScore,
        double threshold = 0.01,
        AnomalySide side = AnomalySide.TwoSided,
        MartingaleType martingale = MartingaleType.None,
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

        // Predict next value using AR coefficients
        double predicted = PredictFromAR(state);

        // Score
        double rawScore = AnomalyScorer.ComputeRawScore(observation, predicted, _errorFunction);

        // P-value
        double pValue = AnomalyScorer.ComputeKdePValue(rawScore, state.ScoreHistory, _side);

        // Martingale
        if (_martingale != MartingaleType.None)
            state.LogMartingale = AnomalyScorer.UpdateMartingale(
                state.LogMartingale, pValue, _martingale);

        // Alert
        bool alert = AnomalyScorer.ShouldAlert(
            rawScore, pValue, state.LogMartingale, _alerting, _threshold);

        // Update state
        state.ObservationWindow.Push(observation);
        state.ScoreHistory.Push(rawScore);
        UpdateSsaState(state);

        return (alert, (float)rawScore, (float)pValue, (float)Math.Exp(state.LogMartingale));
    }

    public IStateSerializer<SsaAnomalyState> StateSerializer => new SsaAnomalyStateSerializer(_params, _scoreWindowSize);

    public IDataHandle Apply(IDataHandle input) => input.Scan(this);

    internal static double PredictFromAR(SsaAnomalyState state)
    {
        double predicted = 0;
        var alpha = state.Parameters.AutoRegressiveCoefficients;
        int L = state.Parameters.WindowSize;
        for (int j = 0; j < L - 1; j++)
            predicted += alpha[j] * state.ObservationWindow[state.ObservationWindow.Count - L + 1 + j];
        return predicted;
    }

    internal static void UpdateSsaState(SsaAnomalyState state)
    {
        int rank = state.Parameters.Rank;
        int L = state.Parameters.WindowSize;
        var evecs = state.Parameters.Eigenvectors;

        for (int k = 0; k < rank; k++)
        {
            double dot = 0;
            for (int i = 0; i < L && i < state.ObservationWindow.Count; i++)
                dot += evecs[k * L + i] * state.ObservationWindow[state.ObservationWindow.Count - L + i];
            state.SsaStateVector[k] = dot;
        }
    }
}
