namespace HPD.ML.NeuralNetworks;

using HPD.ML.Core;

using System.Text;

/// <summary>
/// Saves a network that was trained with your own steps. One trained in a pipeline is saved with its model.
/// </summary>
public static class ModuleFiles
{
    private const string Format = "hpd-ml-network-2";

    extension(Module network)
    {
        /// <summary>
        /// Saves the network: its settings and all its numbers. A file that is there is replaced only when the new one
        /// is complete.
        /// </summary>
        public void Save(string path)
        {
            // Asked for first, so that a network that cannot be saved does not touch the file.
            var (options, numbers) = (network.Options(), network.Numbers());
            string full = Path.GetFullPath(path);
            CheckedFile.Write(full, $"{full}.{Guid.NewGuid():N}.tmp", Format, writer =>
            {
                writer.Write(network.GetType().FullName!);
                writer.Write(options.Length);
                writer.Write(options);
                writer.Write(numbers.Count);
                foreach (var (name, stored) in numbers)
                {
                    writer.Write(name);
                    int[] shape = stored.Leaf?.Sizes ?? [];
                    writer.Write(stored.HasNumbers);
                    if (!stored.HasNumbers)
                        continue;
                    writer.Write((byte)stored.Leaf!.Type);
                    writer.Write(shape.Length);
                    foreach (int size in shape)
                        writer.Write(size);
                    if (stored.Small is not { } small)
                    {
                        foreach (float number in stored.Data!)
                            writer.Write(number);
                        continue;
                    }
                    // A small form is saved as it is held.
                    if (small.Format == ElementType.Ternary)
                        writer.Write(small.Scales.Span[0]);
                    writer.Write(small.Values.Length);
                    writer.Write(small.Values.Span);
                }
            });
        }
    }

    extension(Module)
    {
        /// <summary>Loads a network that was saved with Save. The program must have the same class.</summary>
        public static T Load<T>(string path) where T : Module
        {
            using var file = File.OpenRead(path);
            using var reader = new BinaryReader(file, Encoding.UTF8);
            return Read<T>(reader, path);
        }
    }

    private static T Read<T>(BinaryReader reader, string path) where T : Module
    {
        if (!CheckedFile.IsOfFormat(reader, Format))
            throw new InvalidDataException(
                $"'{path}' is not a network saved with network.Save. A whole model is loaded with IModel.Load.");
        if (!CheckedFile.IsWhole(reader))
            throw new InvalidDataException($"'{path}' is damaged: it does not hold what was saved. Copy it again, or save the network again.");

        string type = reader.ReadString();
        var created = ModuleTypes.Create(type, reader.ReadBytes(reader.ReadInt32()));
        if (created is not T network)
            throw new InvalidDataException($"'{path}' holds a {type}, not a {typeof(T).Name}. Load it as what it is.");

        var numbers = network.Numbers();
        int count = reader.ReadInt32();
        for (int i = 0; i < Math.Max(count, numbers.Count); i++)
        {
            string? saved = i < count ? reader.ReadString() : null;
            string? name = i < numbers.Count ? numbers[i].Name : null;
            if (saved != name)
                throw new InvalidDataException(
                    $"{type} has changed since it was saved: number {i + 1} of its weights is '{name ?? "nothing"}' now, " +
                    $"but was '{saved ?? "nothing"}'. Change the class back, or train again.");
            if (!reader.ReadBoolean())
                continue;

            var format = (ElementType)reader.ReadByte();
            var shape = new int[reader.ReadInt32()];
            for (int d = 0; d < shape.Length; d++)
                shape[d] = reader.ReadInt32();
            if (format != ElementType.Float32)
            {
                ReadSmall(reader, numbers[i].Stored, name!, format, shape);
                continue;
            }
            var data = new float[Tensor.Count(shape)];
            for (int k = 0; k < data.Length; k++)
                data[k] = reader.ReadSingle();
            numbers[i].Stored.Load(name!, shape, data);
        }
        return network;
    }

    private static void ReadSmall(BinaryReader reader, Stored stored, string name, ElementType format, int[] shape)
    {
        bool fits = stored is Weight weight && shape.Length == 2 && format switch
        {
            ElementType.Ternary => weight.Format == WeightFormat.Ternary,
            ElementType.Int8 or ElementType.Int4 => weight.Format == WeightFormat.Float,
            _ => false
        };
        if (!fits)
            throw new InvalidDataException(
                $"'{name}' was saved as {format} numbers, which the network does not take there now. Change the class back.");
        var leaf = stored.SmallLeaf(shape, format);
        float scale = format == ElementType.Ternary ? reader.ReadSingle() : 0;
        int length = format == ElementType.Ternary ? Ternary.Bytes(leaf.Length) : SmallWeights.Bytes(leaf);
        if (reader.ReadInt32() != length)
            throw new InvalidDataException($"'{name}' does not have as many bytes as its shape asks for.");
        var bytes = Weights.Aligned(length);
        reader.BaseStream.ReadExactly(bytes.Span);
        stored.Load(name, leaf, new(format, bytes, format == ElementType.Ternary ? new[] { scale } : default(ReadOnlyMemory<float>)));
    }
}
