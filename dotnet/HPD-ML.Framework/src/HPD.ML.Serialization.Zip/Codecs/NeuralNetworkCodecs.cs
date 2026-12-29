namespace HPD.ML.Serialization.Zip;

using HPD.ML.NeuralNetworks;

internal static class NeuralNetworkCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Transform<NetworkTransform>("hpd.ml.neural-network", Write, Read, version: 2); // 2: the format of each weight

        s.Parameters<NetworkParameters>("hpd.ml.neural-network-parameters",
            // First the float ones, and then the ternary ones, which are saved as they are stored.
            (p, w) =>
            {
                var ternary = p.Weights.Where(x => x.Value is TernaryNumbers).ToArray();
                w.Write(p.Weights.Count - ternary.Length);
                foreach (var (name, values) in p.Weights)
                    if (values is not TernaryNumbers)
                    {
                        w.Write(name);
                        w.WriteArray([.. values]);
                    }
                w.Write(ternary.Length);
                foreach (var (name, values) in ternary)
                {
                    var numbers = (TernaryNumbers)values;
                    w.Write(name);
                    w.Write(numbers.Weight.Scales.Span[0]);
                    w.Write(numbers.Count);
                    w.Write(numbers.Weight.Values.Span);
                }
            },
            r =>
            {
                var weights = new Dictionary<string, IReadOnlyList<float>>();
                for (int n = r.ReadInt32(); n > 0; n--)
                    weights.Add(r.ReadString(), Array.AsReadOnly(r.ReadSingleArray()));
                for (int n = r.ReadInt32(); n > 0; n--)
                {
                    string name = r.ReadString();
                    weights.Add(name, ReadTernary(name, r));
                }
                return new NetworkParameters(weights.AsReadOnly());
            },
            version: 2); // 2: ternary weights
    }

    private static TernaryNumbers ReadTernary(string name, ModelReader r)
    {
        float scale = r.ReadSingle();
        int count = r.ReadInt32();
        if (count < 0 || Ternary.Bytes(count) > r.BaseStream.Length - r.BaseStream.Position)
            throw new InvalidDataException($"The data is too short for the {count} numbers of '{name}'.");
        return new(new(ElementType.Ternary, r.ReadBytes(Ternary.Bytes(count)), new[] { scale }), count);
    }

    private static void Write(NetworkTransform t, ModelWriter w)
    {
        w.Write(t.Network.GetType().FullName!);
        byte[] options = t.Network.Options();
        w.Write(options.Length);
        w.Write(options);

        w.Write((int)t.Signature.Answer);
        w.Write(t.Signature.Outputs);
        if (t.Signature.Scaling is { } scaling)
        {
            w.WriteArray(scaling.Mean);
            w.WriteArray(scaling.Spread);
        }
        w.Write(t.Signature.Features.Length);
        foreach (var feature in t.Signature.Features)
        {
            w.Write(feature.Name);
            w.WriteArray(feature.Shape);
        }

        w.Write(t.Numbers.Length);
        foreach (var (name, leaf, _) in t.Numbers)
        {
            w.Write(name);
            w.Write((byte)(leaf?.Type ?? ElementType.Float32));
            w.WriteArray(leaf?.Sizes ?? []);
        }
        w.WriteParameters(t.Parameters);
    }

    private static NetworkTransform Read(ModelReader r)
    {
        string type = r.ReadString();
        var network = ModuleTypes.Create(type, r.ReadBytes(r.ReadCount(1)));

        var answer = r.ReadEnum<Answer>();
        int outputs = r.ReadInt32();
        var scaling = answer == Answer.Amount ? new Scaling(r.ReadSingleArray(), r.ReadSingleArray()) : null;
        if (scaling is not null && (scaling.Mean.Length != outputs || scaling.Spread.Length != outputs))
            throw new InvalidDataException($"The scaling of the label does not have {outputs} numbers.");
        var features = new Feature[r.ReadCount(sizeof(int))];
        for (int i = 0; i < features.Length; i++)
            features[i] = new(r.ReadString(), r.ReadInt32Array());

        var signature = new Signature(features, answer, outputs) { Scaling = scaling };
        try
        {
            signature.Settle(network);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            throw Changed(type, error.Message, error);
        }

        var numbers = network.Numbers();
        var saved = new (string Name, ElementType Format, int[] Shape)[r.ReadCount(sizeof(int))];
        for (int i = 0; i < saved.Length; i++)
        {
            string name = r.ReadString();
            var format = (ElementType)r.ReadByte();
            if (format is not (ElementType.Float32 or ElementType.Ternary))
                throw new InvalidDataException($"'{name}' is saved as {format} numbers, which this version does not read.");
            saved[i] = (name, format, r.ReadInt32Array());
        }
        for (int i = 0; i < Math.Max(numbers.Count, saved.Length); i++)
        {
            string now = i < numbers.Count ? $"'{numbers[i].Name}'" : "missing";
            string was = i < saved.Length ? $"'{saved[i].Name}'" : "missing";
            if (now != was)
                throw Changed(type, $"number {i + 1} of its weights was {was}, and now it is {now}");
        }

        var parameters = r.ReadParameters<NetworkParameters>();
        foreach (var ((name, stored), (_, format, shape)) in numbers.Zip(saved))
            if (parameters.Weights.TryGetValue(name, out var data))
            {
                bool ternary = stored is Weight { Format: WeightFormat.Ternary };
                if (ternary != (format == ElementType.Ternary) || ternary != data is TernaryNumbers)
                    throw Changed(type, $"'{name}' was saved as {format} numbers, and the network now declares another format");
                if (!ternary)
                    stored.Load(name, shape, [.. data]);
                else if (stored.Leaf is not { } leaf || !leaf.Sizes.SequenceEqual(shape) || data.Count != leaf.Length)
                    throw new InvalidDataException($"'{name}' of this network does not have the shape it was saved with.");
            }
            else if (stored.Leaf is not null)
                throw Changed(type, $"it now uses '{name}', which was not used and not saved");
        return new(network, signature, parameters);
    }

    private static InvalidDataException Changed(string type, string difference, Exception? cause = null)
        => new($"The network '{type}' has changed since this model was saved: {difference}. Change it back, or train the model again.", cause);
}
