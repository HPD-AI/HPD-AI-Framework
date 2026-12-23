namespace HPD.ML.Serialization.Zip;

using HPD.ML.BinaryClassification;
using HPD.ML.Regression;

/// <summary>Codecs for HPD.ML.BinaryClassification and HPD.ML.Regression, which share their parameters.</summary>
internal static class LinearCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Parameters<LinearModelParameters>("hpd.ml.linear-parameters", Write, Read);

        s.Transform<LinearScoringTransform>("hpd.ml.linear-scoring",
            (t, w) => { w.WriteParameters(t.Parameters); w.Write(t.FeatureColumn); w.Write(t.Threshold); },
            r => new LinearScoringTransform(r.ReadParameters<LinearModelParameters>(), r.ReadString(), r.ReadDouble()));
        s.Transform<CalibratorTransform>("hpd.ml.calibrator",
            (t, w) => { w.Write(t.A); w.Write(t.B); w.Write(t.ScoreColumn); w.Write(t.Threshold); },
            r => new CalibratorTransform(r.ReadDouble(), r.ReadDouble(), r.ReadString(), r.ReadDouble()));
        s.Transform<RegressionScoringTransform>("hpd.ml.regression-scoring",
            (t, w) => { w.WriteParameters(t.Parameters); w.Write(t.FeatureColumn); w.Write(t.AppliesExp); },
            r => new RegressionScoringTransform(r.ReadParameters<LinearModelParameters>(), r.ReadString(), r.ReadBoolean()));
    }

    private static void Write(LinearModelParameters p, ModelWriter w)
    {
        w.WriteArray([.. p.Weights]);
        w.Write(p.Bias);

        w.Write(p.FeatureNames is not null);
        if (p.FeatureNames is not null)
            w.WriteArray([.. p.FeatureNames]);

        w.Write(p.Statistics is not null);
        if (p.Statistics is not null)
        {
            w.Write(p.Statistics.Count);
            foreach (var s in p.Statistics)
            {
                w.Write(s.Weight);
                w.Write(s.StandardError);
                w.Write(s.ZScore);
                w.Write(s.PValue);
            }
        }
    }

    private static LinearModelParameters Read(ModelReader r)
        => new(r.ReadDoubleArray(), r.ReadDouble())
        {
            FeatureNames = r.ReadBoolean() ? r.ReadStringArray() : null,
            Statistics = r.ReadBoolean() ? ReadStatistics(r) : null
        };

    private static WeightStatistics[] ReadStatistics(ModelReader r)
    {
        var statistics = new WeightStatistics[r.ReadCount(4 * sizeof(double))];
        for (int i = 0; i < statistics.Length; i++)
            statistics[i] = new WeightStatistics(r.ReadDouble(), r.ReadDouble(), r.ReadDouble(), r.ReadDouble());
        return statistics;
    }
}
