namespace HPD.ML.NeuralNetworks;

/// <summary>Where one weight of a network is found in a file.</summary>
/// <param name="Name">The tensor in the file.</param>
/// <param name="Part">Which part of it, if the file keeps several weights side by side in one tensor.</param>
/// <param name="Parts">How many equal parts of the last axis there are.</param>
public readonly record struct FromFile(string Name, int Part = 0, int Parts = 1);

/// <summary>Gives a network the weights of a published one.</summary>
public static class PretrainedWeights
{
    extension(Module network)
    {
        /// <summary>
        /// Takes every weight of the network from the file. A weight that is not found, or a tensor of the file that is not
        /// used, is an error. Sizes that do not fit the network show when it first runs.
        /// </summary>
        /// <param name="file">The file.</param>
        /// <param name="source">For the name of each weight here, such as <c>blocks[0].first.scale</c>, where it is.</param>
        /// <param name="ignore">Tensors of the file that are meant to be left, such as a mask it keeps.</param>
        public void Load(SafeTensorsFile file, Func<string, FromFile> source, Func<string, bool>? ignore = null)
        {
            var used = new HashSet<string>();
            var all = new List<(Stored Stored, string Name, int[] Shape, float[] Data)>();
            foreach (var (name, stored) in network.Numbers())
            {
                var from = source(name);
                int[] shape = [.. file.Shape(from.Name)];
                float[] data = file.Read(from.Name);
                used.Add(from.Name);
                if (from.Parts != 1)
                {
                    if (shape.Length == 0 || from.Parts < 1 || shape[^1] % from.Parts != 0 || from.Part < 0 || from.Part >= from.Parts)
                        throw new InvalidDataException($"'{from.Name}' cannot be cut into {from.Parts} parts.");
                    int whole = shape[^1], width = whole / from.Parts;
                    var part = new float[data.Length / from.Parts];
                    for (int row = 0; row < data.Length / whole; row++)
                        data.AsSpan(row * whole + from.Part * width, width).CopyTo(part.AsSpan(row * width));
                    (data, shape[^1]) = (part, width);
                }
                all.Add((stored, from.Name, shape, data));
            }

            var left = file.Names.Where(n => !used.Contains(n) && ignore?.Invoke(n) != true).Order(StringComparer.Ordinal).ToArray();
            if (left.Length > 0)
                throw new InvalidDataException(
                    $"The network has no place for {left.Length} tensors of the file, such as {string.Join(", ", left.Take(3))}.");
            foreach (var (stored, name, shape, data) in all)
                stored.Load(name, shape, data);
        }
    }
}
