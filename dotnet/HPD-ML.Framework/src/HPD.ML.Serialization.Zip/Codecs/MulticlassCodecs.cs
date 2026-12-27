namespace HPD.ML.Serialization.Zip;

using HPD.ML.MulticlassClassification;

internal static class MulticlassCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Parameters<MulticlassLinearParameters>("hpd.ml.multiclass-linear-parameters",
            (p, w) => { w.WriteArray([.. p.Weights]); w.WriteArray([.. p.Biases]); },
            r => new MulticlassLinearParameters(r.ReadDoubleArray(), r.ReadDoubleArray()));
        s.Parameters<NaiveBayesParameters>("hpd.ml.naive-bayes-parameters",
            (p, w) => { w.WriteArray([.. p.Means]); w.WriteArray([.. p.Variances]); w.WriteArray([.. p.ClassProbabilities]); },
            r => new NaiveBayesParameters(r.ReadDoubleArray(), r.ReadDoubleArray(), r.ReadDoubleArray()));

        s.Transform<ClassScoringTransform>("hpd.ml.class-scoring",
            (t, w) => { w.WriteParameters(t.Parameters); w.Write(t.FeatureColumn); },
            r => new ClassScoringTransform(r.ReadParameters<ClassParameters>(), r.ReadString()));
    }
}
