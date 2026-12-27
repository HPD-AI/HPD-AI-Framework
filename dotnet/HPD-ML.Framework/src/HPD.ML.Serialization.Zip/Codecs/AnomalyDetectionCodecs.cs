namespace HPD.ML.Serialization.Zip;

using HPD.ML.AnomalyDetection;

internal static class AnomalyDetectionCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Parameters<IsolationForestParameters>("hpd.ml.isolation-forest-parameters",
            (p, w) =>
            {
                w.Write(p.FeatureCount);
                w.Write(p.RowsPerTree);
                w.Write(p.Threshold);
                w.Write(p.Trees.Count);
                foreach (var tree in p.Trees)
                {
                    w.WriteArray(tree.SplitFeatures);
                    w.WriteArray(tree.Thresholds);
                    w.WriteArray(tree.LeftChildren);
                    w.WriteArray(tree.RowCounts);
                }
            },
            r =>
            {
                int featureCount = r.ReadInt32(), rowsPerTree = r.ReadInt32();
                double threshold = r.ReadDouble();
                var trees = new IsolationTree[r.ReadCount(4 * sizeof(int))];
                for (int i = 0; i < trees.Length; i++)
                    trees[i] = new(r.ReadInt32Array(), r.ReadSingleArray(), r.ReadInt32Array(), r.ReadInt32Array());
                return new IsolationForestParameters(trees, featureCount, rowsPerTree, threshold);
            });

        s.Transform<IsolationForestScoringTransform>("hpd.ml.isolation-forest-scoring",
            (t, w) => { w.WriteParameters(t.Parameters); w.Write(t.FeatureColumn); },
            r => new IsolationForestScoringTransform(r.ReadParameters<IsolationForestParameters>(), r.ReadString()));
    }
}
