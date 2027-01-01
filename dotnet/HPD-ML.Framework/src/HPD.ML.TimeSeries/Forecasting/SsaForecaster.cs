namespace HPD.ML.TimeSeries;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// IScanTransform for SSA-based multi-step forecasting.
/// Each observation: consume → update state → forecast h steps ahead.
/// </summary>
public sealed class SsaForecaster : IScanTransform<SsaForecastState>, IRequiresColumns, IProvidesSessions
{
    private const int LongestHorizon = 10_000;

    private readonly SsaModelParameters _params;
    private readonly string _inputColumn;
    private readonly int _horizon;
    private readonly float _confidenceLevel;
    private float[]? _margins;

    public SsaModelParameters Parameters => _params;
    public string InputColumn => _inputColumn;
    public int Horizon => _horizon;
    public float ConfidenceLevel => _confidenceLevel;

    public SsaForecaster(
        SsaModelParameters parameters,
        string inputColumn = "Value",
        int horizon = 5,
        float confidenceLevel = 0.95f)
    {
        if (confidenceLevel is not (> 0 and < 1))
            throw new ArgumentOutOfRangeException(nameof(confidenceLevel), "The confidence level is between 0 and 1.");
        _params = parameters;
        _inputColumn = inputColumn;
        _horizon = horizon;
        _confidenceLevel = confidenceLevel;
    }

    public TransformProperties Properties => new()
    {
        IsStateful = true,
        RequiresOrdering = true,
        PreservesRowCount = true
    };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_inputColumn, ColumnKind.Number)];

    internal static DataField[] Added(int horizon)
    {
        var type = DataType.Vector(DataType.Float32, horizon);
        return [new("Forecast", type), new("LowerBound", type), new("UpperBound", type)];
    }

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Added(_horizon));

    public SsaForecastState InitializeState() => new(_params);

    public (SsaForecastState NextState, ColumnBatch Output) Process(SsaForecastState state, ColumnBatch rows)
    {
        var values = rows.ReadSingles(_inputColumn);
        var forecasts = new float[checked(values.Length * _horizon)];
        var lower = new float[forecasts.Length];
        var upper = new float[forecasts.Length];
        for (int i = 0; i < values.Length; i++)
            Step(state, values[i],
                forecasts.AsSpan(i * _horizon, _horizon), lower.AsSpan(i * _horizon, _horizon), upper.AsSpan(i * _horizon, _horizon));

        var added = Added(_horizon);
        return (state, rows.With(
            (added[0], ColumnData.From<float>(forecasts, added[0].Type)),
            (added[1], ColumnData.From<float>(lower, added[1].Type)),
            (added[2], ColumnData.From<float>(upper, added[2].Type))));
    }

    /// <summary>Leaves the spans at 0 while there is less history than the window.</summary>
    private void Step(SsaForecastState state, double observation, Span<float> forecast, Span<float> lower, Span<float> upper)
    {
        state.ObservationWindow.Push(observation);
        state.RowCount++;

        if (!state.ObservationWindow.IsFull)
            return;

        // Forecast h steps using AR coefficients
        var alpha = state.Parameters.AutoRegressiveCoefficients;
        int L = state.Parameters.WindowSize;

        var extended = new double[L + _horizon];
        for (int i = 0; i < L; i++)
            extended[i] = state.ObservationWindow[state.ObservationWindow.Count - L + i];

        for (int h = 0; h < _horizon; h++)
        {
            double predicted = 0;
            for (int j = 0; j < L - 1; j++)
                predicted += alpha[j] * extended[L + h - (L - 1) + j];
            extended[L + h] = predicted;
        }

        for (int h = 0; h < _horizon; h++)
            forecast[h] = (float)extended[L + h];

        var margins = Margins();
        for (int h = 0; h < _horizon; h++)
        {
            lower[h] = forecast[h] - margins[h];
            upper[h] = forecast[h] + margins[h];
        }

        // Update SSA state vector
        int rank = state.Parameters.Rank;
        var evecs = state.Parameters.Eigenvectors;
        for (int k = 0; k < rank; k++)
        {
            double dot = 0;
            for (int i = 0; i < L && i < state.ObservationWindow.Count; i++)
                dot += evecs[k * L + i] * state.ObservationWindow[state.ObservationWindow.Count - L + i];
            state.SsaStateVector[k] = dot;
        }
    }

    public IReadOnlyList<string> OperationNames => ["forecast"];

    public IReadOnlyList<ModelOperation> Operations(DataSchema trainedOn)
        =>
        [
            new("forecast",
                new DataSchema(trainedOn.Find(_inputColumn)!),
                new DataSchema(Answered),
                [new("horizon", SettingType.WholeNumber, _horizon, Min: 1, Max: LongestHorizon)],
                Stateful: true)
        ];

    /// <summary>One row: what comes after the history that the rows are.</summary>
    public IScanning Scanning(string operation, IReadOnlyDictionary<string, object> settings)
        => new SsaForecaster(_params, _inputColumn, (int)settings["horizon"], _confidenceLevel);

    /// <summary>The columns of the answer to "forecast", whose length a setting says.</summary>
    private static readonly DataField[] Answered =
    [
        new("Forecast", DataType.List(DataType.Float32)),
        new("LowerBound", DataType.List(DataType.Float32)),
        new("UpperBound", DataType.List(DataType.Float32))
    ];

    /// <summary>One row with the forecast, or none while there is less history than the window. Dispose it.</summary>
    public IDataHandle Answer(string operation, ColumnBatch? last, long rows)
    {
        int answers = last is null || rows < _params.WindowSize ? 0 : 1;
        var schema = new DataSchema(Answered);
        return Table.From(schema, [new ColumnBatch(schema, [.. Answered.Select(field => ColumnData.FromArray(
            answers == 0 ? Array.Empty<float[]>() : [(float[])last![field.Name].GetValue(last.Rows - 1)!], field.Type))], answers)]);
    }

    public IDataHandle Invoke(string operation, IDataHandle rows, IReadOnlyDictionary<string, object> settings)
    {
        var state = Scanning(operation, settings).Start();
        ColumnBatch? last = null;
        long count = 0;
        try
        {
            foreach (var batch in rows.Batches(new() { Columns = [_inputColumn] }))
                using (batch)
                {
                    if (batch.Rows == 0)
                        continue;
                    using var answered = state.Push(batch);
                    last?.Dispose();
                    last = answered.Slice(answered.Rows - 1, 1);
                    count += batch.Rows;
                }

            if (count < _params.WindowSize)
                throw new ArgumentException(
                    $"A forecast needs at least {_params.WindowSize} rows of history, but there are {count}.");

            return Answer(operation, last, count);
        }
        finally
        {
            last?.Dispose();
        }
    }

    public IStateSerializer<SsaForecastState> StateSerializer => new SsaForecastStateSerializer(_params);

    public IDataHandle Apply(IDataHandle input) => input.Scan(this);

    /// <summary>
    /// How far the range reaches to each side, at each step ahead. An error one step ahead is carried into the later
    /// steps by the recurrence, so the variance at a step adds up the squares of how much of each earlier error is left.
    /// </summary>
    private float[] Margins()
    {
        if (_margins is { } made)
            return made;

        var alpha = _params.AutoRegressiveCoefficients;
        int order = _params.WindowSize - 1;
        var left = new double[_horizon]; // how much of an error is left after h steps
        var margins = new float[_horizon];
        double z = NormalQuantile(0.5 + _confidenceLevel / 2.0), sum = 0;
        for (int h = 0; h < _horizon; h++)
        {
            double share = h == 0 ? 1 : 0;
            for (int lag = 1; lag <= Math.Min(h, order); lag++)
                share += alpha[order - lag] * left[h - lag];
            left[h] = share;
            sum += share * share;
            margins[h] = (float)(z * Math.Sqrt(_params.ResidualVariance * sum));
        }

        return _margins = margins;
    }

    /// <summary>The value that a normal number is below with this probability, after Acklam, to about 1e-9.</summary>
    private static double NormalQuantile(double p)
    {
        if (p is <= 0 or >= 1)
            return p <= 0 ? double.NegativeInfinity : double.PositiveInfinity;

        if (p is >= 0.02425 and <= 0.97575)
        {
            double q = p - 0.5, r = q * q;
            return q * (((((-39.69683028665376 * r + 220.9460984245205) * r - 275.9285104469687) * r + 138.3577518672690) * r
                    - 30.66479806614716) * r + 2.506628277459239)
                / (((((-54.47609879822406 * r + 161.5858368580409) * r - 155.6989798598866) * r + 66.80131188771972) * r
                    - 13.28068155288572) * r + 1);
        }

        double t = Math.Sqrt(-2 * Math.Log(Math.Min(p, 1 - p)));
        double tail = (((((-0.007784894002430293 * t - 0.3223964580411365) * t - 2.400758277161838) * t - 2.549732539343734) * t
                + 4.374664141464968) * t + 2.938163982698783)
            / ((((0.007784695709041462 * t + 0.3224671290700398) * t + 2.445134137142996) * t + 3.754408661907416) * t + 1);
        return p < 0.5 ? tail : -tail;
    }
}
