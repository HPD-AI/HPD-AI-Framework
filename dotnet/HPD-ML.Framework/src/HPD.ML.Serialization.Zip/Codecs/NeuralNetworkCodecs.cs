namespace HPD.ML.Serialization.Zip;

using HPD.ML.NeuralNetworks;

internal static class NeuralNetworkCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Transform<NetworkTransform>("hpd.ml.neural-network", Write, Read);
        s.Parameters<NetworkParameters>("hpd.ml.neural-network-parameters",
            (p, w) =>
            {
                w.Write(p.Weights.Count);
                foreach (var (name, values) in p.Weights) { w.Write(name); w.WriteArray(values); }
            },
            r =>
            {
                var weights = new Dictionary<string, float[]>();
                for (int n = r.ReadInt32(); n > 0; n--) weights.Add(r.ReadString(), r.ReadSingleArray());
                return new NetworkParameters(weights);
            });
    }

    private static void Write(NetworkTransform t, ModelWriter w)
    {
        w.Write(t.Network.GetType().FullName!); t.Network.WriteOptions(w);
        w.Write((int)t.Answer); w.Write(t.Outputs); w.Write(t.Features.Length);
        foreach (var f in t.Features) { w.Write(f.Name); w.WriteArray(f.Shape); }
        var stored = t.Network.Stored(); w.Write(stored.Count);
        foreach (var (name, s) in stored) { w.Write(name); w.WriteArray(s.Leaf?.Sizes ?? []); w.WriteArray(s.Data ?? []); }
    }
    private static NetworkTransform Read(ModelReader r)
    {
        var network = ModuleTypes.Create(r.ReadString(), r);
        var (answer, outputs) = ((Answer)r.ReadInt32(), r.ReadInt32());
        var features = new Feature[r.ReadInt32()]; for (int i = 0; i < features.Length; i++) features[i] = new(r.ReadString(), r.ReadInt32Array());
        var t = new NetworkTransform(network, features, answer, outputs); t.Settle();
        var stored = network.Stored();
        if (r.ReadInt32() != stored.Count) throw new InvalidDataException("The network has other weights than when it was saved.");
        foreach (var (name, s) in stored)
        {
            if (r.ReadString() is var saved && saved != name) throw new InvalidDataException($"The network now has '{name}' where '{saved}' was saved.");
            var (shape, data) = (r.ReadInt32Array(), r.ReadSingleArray());
            if (s.Leaf is { } leaf && !leaf.Sizes.SequenceEqual(shape)) throw new InvalidDataException($"'{name}' is now {leaf}, but was saved as [{string.Join(", ", shape)}].");
            if (s.Leaf is not null) s.Data = data;
        }
        return t;
    }
}
