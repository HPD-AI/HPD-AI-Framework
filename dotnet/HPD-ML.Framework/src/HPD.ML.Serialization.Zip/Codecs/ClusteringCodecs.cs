namespace HPD.ML.Serialization.Zip;

using System.Runtime.InteropServices;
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

        s.Parameters<DbscanParameters>("hpd.ml.dbscan-parameters",
            (p, w) =>
            {
                w.Write(p.FeatureCount);
                w.Write(p.Radius);
                w.Write(p.TrainingRowCount);
                w.Write(p.NoiseRowCount);
                w.WriteArray(p.CorePoints);
                w.WriteArray(MemoryMarshal.Cast<uint, int>(p.CoreClusters));
            },
            r =>
            {
                int features = r.ReadInt32();
                double radius = r.ReadDouble();
                int rows = r.ReadInt32(), noise = r.ReadInt32();
                float[] corePoints = r.ReadSingleArray();
                return new DbscanParameters(corePoints, MemoryMarshal.Cast<int, uint>(r.ReadInt32Array()), features, radius, rows, noise);
            });

        s.Transform<DbscanScoringTransform>("hpd.ml.dbscan-scoring",
            (t, w) => { w.WriteParameters(t.Parameters); w.Write(t.FeatureColumn); },
            r => new DbscanScoringTransform(r.ReadParameters<DbscanParameters>(), r.ReadString()));
    }
}
