namespace HPD.ML.Serialization.Zip;

using HPD.ML.LightGBM;

internal static class LightGbmCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Parameters<TreeEnsembleParameters>("hpd.ml.tree-ensemble-parameters",
            (p, w) =>
            {
                WriteEnsemble(w, p.Ensemble);
                w.Write(p.FeatureImportance is not null);
                if (p.FeatureImportance is not null)
                    w.WriteArray(p.FeatureImportance);
            },
            r => new TreeEnsembleParameters(ReadEnsemble(r), r.ReadBoolean() ? r.ReadDoubleArray() : null));

        s.Transform<TreeEnsembleScoringTransform>("hpd.ml.tree-ensemble-scoring",
            (t, w) =>
            {
                WriteEnsemble(w, t.Ensemble);
                w.Write(t.FeatureColumn);
                w.Write((int)t.Mode);
                w.Write(t.NumberOfClasses);
            },
            r => new TreeEnsembleScoringTransform(
                ReadEnsemble(r), r.ReadString(), r.ReadEnum<TreeEnsembleScoringTransform.OutputMode>(), r.ReadInt32()));
    }

    private static void WriteEnsemble(ModelWriter w, TreeEnsemble ensemble)
    {
        w.Write(ensemble.Bias);
        w.Write(ensemble.NumberOfClasses);
        w.Write(ensemble.Trees.Count);
        foreach (var tree in ensemble.Trees)
            WriteTree(w, tree);
    }

    private static TreeEnsemble ReadEnsemble(ModelReader r)
    {
        double bias = r.ReadDouble();
        int numberOfClasses = r.ReadInt32();
        var trees = new RegressionTree[r.ReadCount(8 * sizeof(int))];
        for (int i = 0; i < trees.Length; i++)
            trees[i] = ReadTree(r);
        return new TreeEnsemble(trees, bias, numberOfClasses);
    }

    private static void WriteTree(ModelWriter w, RegressionTree tree)
    {
        w.Write(tree.NumLeaves);
        w.WriteArray(tree.SplitFeatures);
        w.WriteArray(tree.Thresholds);
        w.WriteArray(tree.LeftChild);
        w.WriteArray(tree.RightChild);

        w.Write(tree.IsCategoricalSplit.Length);
        foreach (bool isCategorical in tree.IsCategoricalSplit)
            w.Write(isCategorical);

        w.Write(tree.CategoricalValues.Length);
        foreach (var values in tree.CategoricalValues)
        {
            w.Write(values is not null);
            if (values is not null)
                w.WriteArray([.. values.Order()]);
        }

        w.WriteArray(tree.LeafValues);
    }

    private static RegressionTree ReadTree(ModelReader r)
    {
        int numLeaves = r.ReadInt32();
        var splitFeatures = r.ReadInt32Array();
        var thresholds = r.ReadDoubleArray();
        var leftChild = r.ReadInt32Array();
        var rightChild = r.ReadInt32Array();

        var isCategorical = new bool[r.ReadCount(sizeof(bool))];
        for (int i = 0; i < isCategorical.Length; i++)
            isCategorical[i] = r.ReadBoolean();

        var categoricalValues = new HashSet<int>?[r.ReadCount(sizeof(bool))];
        for (int i = 0; i < categoricalValues.Length; i++)
            categoricalValues[i] = r.ReadBoolean() ? [.. r.ReadInt32Array()] : null;

        return new RegressionTree(
            numLeaves, splitFeatures, thresholds, leftChild, rightChild,
            isCategorical, categoricalValues, r.ReadDoubleArray());
    }
}
