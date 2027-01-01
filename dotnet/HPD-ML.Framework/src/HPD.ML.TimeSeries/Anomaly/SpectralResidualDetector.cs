using System.Numerics;

namespace HPD.ML.TimeSeries;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// IScanTransform for spectral residual anomaly detection.
/// No training needed — computes FFT spectral residual on each window.
/// Window size must be a power of 2.
/// </summary>
public sealed class SpectralResidualDetector : IScanTransform<SpectralResidualState>, IRequiresColumns
{
    private readonly string _inputColumn;
    private readonly int _windowSize;
    private readonly int _spectralAveragingWindow;
    private readonly int _saliencyAveragingWindow;
    private readonly double _threshold;

    public string InputColumn => _inputColumn;
    public int WindowSize => _windowSize;
    public int SpectralAveragingWindow => _spectralAveragingWindow;
    public int SaliencyAveragingWindow => _saliencyAveragingWindow;
    public double Threshold => _threshold;

    public SpectralResidualDetector(
        string inputColumn = "Value",
        int windowSize = 128,
        int spectralAveragingWindow = 3,
        int saliencyAveragingWindow = 5,
        double threshold = 0.3)
    {
        // Enforce power of 2 for FFT
        _windowSize = FftHelper.NextPowerOfTwo(windowSize);
        _inputColumn = inputColumn;
        _spectralAveragingWindow = spectralAveragingWindow;
        _saliencyAveragingWindow = saliencyAveragingWindow;
        _threshold = threshold;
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
        new("Magnitude", DataType.Float32)
    ];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Added);

    public SpectralResidualState InitializeState() => new(_windowSize);

    public (SpectralResidualState NextState, ColumnBatch Output) Process(SpectralResidualState state, ColumnBatch rows)
    {
        var values = rows.ReadSingles(_inputColumn);
        var alert = new bool[values.Length];
        var rawScore = new float[values.Length];
        var magnitude = new float[values.Length];
        for (int i = 0; i < values.Length; i++)
            (alert[i], rawScore[i], magnitude[i]) = Step(state, values[i]);

        return (state, rows.With(
            (Added[0], ColumnData.From<bool>(alert)),
            (Added[1], ColumnData.From<float>(rawScore)),
            (Added[2], ColumnData.From<float>(magnitude))));
    }

    private (bool Alert, float RawScore, float Magnitude) Step(SpectralResidualState state, double observation)
    {
        state.Window.Push(observation);
        state.RowCount++;

        if (!state.Window.IsFull)
            return (false, 0, 0);

        int n = state.Window.Count;
        var series = new double[n];
        state.Window.CopyTo(series);

        // FFT
        var complex = new Complex[n];
        for (int i = 0; i < n; i++)
            complex[i] = new Complex(series[i], 0);
        FftHelper.Transform(complex, forward: true);

        // Log amplitude spectrum
        var logAmplitude = new double[n];
        var phase = new double[n];
        for (int i = 0; i < n; i++)
        {
            logAmplitude[i] = Math.Log(complex[i].Magnitude + 1e-10);
            phase[i] = complex[i].Phase;
        }

        // Spectral residual = logAmplitude - movingAverage(logAmplitude)
        var spectralResidual = new double[n];
        for (int i = 0; i < n; i++)
        {
            double avg = 0;
            int count = 0;
            for (int j = Math.Max(0, i - _spectralAveragingWindow);
                 j <= Math.Min(n - 1, i + _spectralAveragingWindow); j++)
            {
                avg += logAmplitude[j];
                count++;
            }
            spectralResidual[i] = logAmplitude[i] - avg / count;
        }

        // IFFT of spectral residual (reconstruct with phase)
        var srComplex = new Complex[n];
        for (int i = 0; i < n; i++)
        {
            double magnitude = Math.Exp(spectralResidual[i]);
            srComplex[i] = Complex.FromPolarCoordinates(magnitude, phase[i]);
        }
        FftHelper.Transform(srComplex, forward: false);

        // Saliency map
        var saliency = new double[n];
        for (int i = 0; i < n; i++)
            saliency[i] = srComplex[i].Magnitude * srComplex[i].Magnitude;

        // Score the last point
        double localMean = 0;
        int mCount = 0;
        int last = n - 1;
        for (int j = Math.Max(0, last - _saliencyAveragingWindow); j < last; j++)
        {
            localMean += saliency[j];
            mCount++;
        }
        localMean = mCount > 0 ? localMean / mCount : 1e-10;

        double score = Math.Abs(saliency[last] - localMean) / Math.Max(localMean, 1e-10);
        bool alert = score >= _threshold;

        return (alert, (float)score, (float)saliency[last]);
    }

    public IStateSerializer<SpectralResidualState> StateSerializer => new SpectralResidualStateSerializer(_windowSize);

    public IDataHandle Apply(IDataHandle input) => input.Scan(this);
}
