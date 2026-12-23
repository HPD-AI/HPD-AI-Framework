namespace HPD.ML.Serialization.Zip;

using HPD.ML.DeepLearning;

internal static class DeepLearningCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Parameters<NeuralNetworkParameters>("hpd.ml.neural-network-parameters", Write, Read);

        s.Transform<NeuralNetworkScoringTransform>("hpd.ml.neural-network-scoring",
            (t, w) => w.WriteParameters(t.Parameters),
            r => new NeuralNetworkScoringTransform(r.ReadParameters<NeuralNetworkParameters>()));
    }

    private static void Write(NeuralNetworkParameters p, ModelWriter w)
    {
        w.Write(p.Definition.FeatureColumn);
        w.Write(p.Definition.LabelColumn);
        w.Write(p.Definition.Layers.Count);
        for (int i = 0; i < p.Definition.Layers.Count; i++)
        {
            var layer = p.Definition.Layers[i];
            w.Write(layer.InputSize);
            w.Write(layer.OutputSize);
            w.Write((int)layer.Activation);
            w.WriteArray(p.Weights[i]);
            w.WriteArray(p.Biases[i]);
        }
    }

    private static NeuralNetworkParameters Read(ModelReader r)
    {
        string featureColumn = r.ReadString();
        string labelColumn = r.ReadString();
        int count = r.ReadCount(5 * sizeof(int));
        var layers = new DenseLayerSpec[count];
        var weights = new float[count][];
        var biases = new float[count][];
        for (int i = 0; i < count; i++)
        {
            layers[i] = new DenseLayerSpec(r.ReadInt32(), r.ReadInt32(), r.ReadEnum<ActivationKind>());
            weights[i] = r.ReadSingleArray();
            biases[i] = r.ReadSingleArray();
        }
        return new NeuralNetworkParameters(new NeuralNetworkDefinition(featureColumn, labelColumn, layers), weights, biases);
    }
}
