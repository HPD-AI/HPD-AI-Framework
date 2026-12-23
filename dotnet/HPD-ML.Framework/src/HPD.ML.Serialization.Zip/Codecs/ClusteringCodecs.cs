namespace HPD.ML.Serialization.Zip;

using HPD.ML.Clustering;

internal static class ClusteringCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Parameters<ClusteringModelParameters>("hpd.ml.clustering-parameters",
            (p, w) => { w.Write(p.K); w.Write(p.Dimensionality); w.WriteArray(p.Centroids); },
            r => new ClusteringModelParameters(r.ReadInt32(), r.ReadInt32(), r.ReadSingleArray()));

        s.Transform<ClusteringScoringTransform>("hpd.ml.clustering-scoring",
            (t, w) => { w.WriteParameters(t.Parameters); w.Write(t.FeatureColumn); },
            r => new ClusteringScoringTransform(r.ReadParameters<ClusteringModelParameters>(), r.ReadString()));
    }
}
