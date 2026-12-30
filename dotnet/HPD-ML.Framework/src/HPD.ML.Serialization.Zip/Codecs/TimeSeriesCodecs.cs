namespace HPD.ML.Serialization.Zip;

using HPD.ML.Abstractions;
using HPD.ML.TimeSeries;

/// <summary>
/// Codecs for HPD.ML.TimeSeries. They store configuration only: running state belongs to a cursor,
/// so a loaded transform starts from its initial state, as the original does on every Apply.
/// </summary>
internal static class TimeSeriesCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Parameters<SsaModelParameters>("hpd.ml.ssa-parameters",
            (p, w) =>
            {
                w.Write(p.WindowSize);
                w.Write(p.SeriesLength);
                w.Write(p.Rank);
                w.WriteArray(p.AutoRegressiveCoefficients);
                w.WriteArray(p.Eigenvectors);
                w.WriteArray(p.SingularValues);
                w.WriteArray(p.InitialStateVector);
                w.Write(p.ResidualVariance);
            },
            r => new SsaModelParameters(
                r.ReadInt32(), r.ReadInt32(), r.ReadInt32(),
                r.ReadDoubleArray(), r.ReadDoubleArray(), r.ReadDoubleArray(), r.ReadDoubleArray(), r.ReadDouble()),
            version: 2);

        s.Transform<SsaSpikeDetector>("hpd.ml.ssa-spike-detector",
            (t, w) => WriteSsa(w, t.Parameters, t.InputColumn, t.ErrorFunction, t.Alerting, t.Threshold, t.Side, t.Martingale, t.ScoreWindowSize),
            r => new SsaSpikeDetector(
                r.ReadParameters<SsaModelParameters>(), r.ReadString(), r.ReadEnum<ErrorFunction>(), r.ReadEnum<AlertingMode>(),
                r.ReadDouble(), r.ReadEnum<AnomalySide>(), r.ReadEnum<MartingaleType>(), r.ReadInt32()));
        s.Transform<SsaChangePointDetector>("hpd.ml.ssa-change-point-detector",
            (t, w) => WriteSsa(w, t.Parameters, t.InputColumn, t.ErrorFunction, t.Alerting, t.Threshold, t.Side, t.Martingale, t.ScoreWindowSize),
            r => new SsaChangePointDetector(
                r.ReadParameters<SsaModelParameters>(), r.ReadString(), r.ReadEnum<ErrorFunction>(), r.ReadEnum<AlertingMode>(),
                r.ReadDouble(), r.ReadEnum<AnomalySide>(), r.ReadEnum<MartingaleType>(), r.ReadInt32()));
        s.Transform<IidSpikeDetector>("hpd.ml.iid-spike-detector",
            (t, w) => WriteIid(w, t.InputColumn, t.Alerting, t.Threshold, t.Side, t.Martingale, t.ScoreWindowSize),
            r => new IidSpikeDetector(
                r.ReadString(), r.ReadEnum<AlertingMode>(), r.ReadDouble(),
                r.ReadEnum<AnomalySide>(), r.ReadEnum<MartingaleType>(), r.ReadInt32()));
        s.Transform<IidChangePointDetector>("hpd.ml.iid-change-point-detector",
            (t, w) => WriteIid(w, t.InputColumn, t.Alerting, t.Threshold, t.Side, t.Martingale, t.ScoreWindowSize),
            r => new IidChangePointDetector(
                r.ReadString(), r.ReadEnum<AlertingMode>(), r.ReadDouble(),
                r.ReadEnum<AnomalySide>(), r.ReadEnum<MartingaleType>(), r.ReadInt32()));
        s.Transform<SpectralResidualDetector>("hpd.ml.spectral-residual-detector",
            (t, w) =>
            {
                w.Write(t.InputColumn);
                w.Write(t.WindowSize);
                w.Write(t.SpectralAveragingWindow);
                w.Write(t.SaliencyAveragingWindow);
                w.Write(t.Threshold);
            },
            r => new SpectralResidualDetector(r.ReadString(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadDouble()));
        s.Transform<SsaForecaster>("hpd.ml.ssa-forecaster",
            (t, w) => { w.WriteParameters(t.Parameters); w.Write(t.InputColumn); w.Write(t.Horizon); w.Write(t.ConfidenceLevel); },
            r => new SsaForecaster(r.ReadParameters<SsaModelParameters>(), r.ReadString(), r.ReadInt32(), r.ReadSingle()));

        // One per state type, since each is a separate closed generic type.
        Adapter<SsaAnomalyState>(s, "hpd.ml.scan-adapter.ssa-anomaly");
        Adapter<SsaForecastState>(s, "hpd.ml.scan-adapter.ssa-forecast");
        Adapter<IidAnomalyState>(s, "hpd.ml.scan-adapter.iid-anomaly");
        Adapter<SpectralResidualState>(s, "hpd.ml.scan-adapter.spectral-residual");
    }

    private static void Adapter<TState>(ZipSerializer s, string typeId)
        => s.Transform<ScanTransformAdapter<TState>>(typeId,
            (t, w) => w.WriteTransform(t.Scan),
            r => new ScanTransformAdapter<TState>(r.ReadTransform<IScanTransform<TState>>()));

    private static void WriteSsa(
        ModelWriter w, SsaModelParameters parameters, string inputColumn, ErrorFunction errorFunction,
        AlertingMode alerting, double threshold, AnomalySide side, MartingaleType martingale, int scoreWindowSize)
    {
        w.WriteParameters(parameters);
        w.Write(inputColumn);
        w.Write((int)errorFunction);
        WriteAlerting(w, alerting, threshold, side, martingale, scoreWindowSize);
    }

    private static void WriteIid(
        ModelWriter w, string inputColumn,
        AlertingMode alerting, double threshold, AnomalySide side, MartingaleType martingale, int scoreWindowSize)
    {
        w.Write(inputColumn);
        WriteAlerting(w, alerting, threshold, side, martingale, scoreWindowSize);
    }

    private static void WriteAlerting(
        ModelWriter w, AlertingMode alerting, double threshold, AnomalySide side, MartingaleType martingale, int scoreWindowSize)
    {
        w.Write((int)alerting);
        w.Write(threshold);
        w.Write((int)side);
        w.Write((int)martingale);
        w.Write(scoreWindowSize);
    }
}
