namespace HPD.ML.NeuralNetworks;

using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Saves a network that was trained with your own steps. One trained in a pipeline is saved with its model.
/// </summary>
public static class ModuleFiles
{
    private const string Format = "hpd-ml-network-1";

    extension(Module network)
    {
        /// <summary>Saves the network: its settings and all its numbers.</summary>
        public void Save(string path)
        {
            // Asked for first, so that a network that cannot be saved does not leave an empty file.
            var (options, numbers) = (network.Options(), network.Numbers());
            using var file = File.Create(path);
            using var writer = new BinaryWriter(file, Encoding.UTF8);
            writer.Write(Format);
            long start = file.Position;
            writer.Write(new byte[SHA256.HashSizeInBytes]);
            writer.Write(network.GetType().FullName!);
            writer.Write(options.Length);
            writer.Write(options);
            writer.Write(numbers.Count);
            foreach (var (name, stored) in numbers)
            {
                writer.Write(name);
                int[] shape = stored.Leaf?.Sizes ?? [];
                writer.Write(stored.Data is not null);
                if (stored.Data is not { } data)
                    continue;
                writer.Write(shape.Length);
                foreach (int size in shape)
                    writer.Write(size);
                foreach (float number in data)
                    writer.Write(number);
            }

            writer.Flush();
            file.Position = start + SHA256.HashSizeInBytes;
            byte[] check = SHA256.HashData(file);
            file.Position = start;
            writer.Write(check);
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
        // Compared as bytes: a file of another kind may not even start with text.
        byte[] format = [(byte)Format.Length, .. Encoding.UTF8.GetBytes(Format)];
        if (!reader.ReadBytes(format.Length).SequenceEqual(format))
            throw new InvalidDataException(
                $"'{path}' is not a network saved with network.Save. A whole model is loaded with IModel.Load.");

        // Checked before anything is read: a wrong size could ask for all memory.
        byte[] check = reader.ReadBytes(SHA256.HashSizeInBytes);
        long start = reader.BaseStream.Position;
        if (!check.SequenceEqual(SHA256.HashData(reader.BaseStream)))
            throw new InvalidDataException($"'{path}' is damaged: it does not hold what was saved. Copy it again, or save the network again.");
        reader.BaseStream.Position = start;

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

            var shape = new int[reader.ReadInt32()];
            for (int d = 0; d < shape.Length; d++)
                shape[d] = reader.ReadInt32();
            var data = new float[Tensor.Count(shape)];
            for (int k = 0; k < data.Length; k++)
                data[k] = reader.ReadSingle();
            numbers[i].Stored.Load(name!, shape, data);
        }
        return network;
    }
}
