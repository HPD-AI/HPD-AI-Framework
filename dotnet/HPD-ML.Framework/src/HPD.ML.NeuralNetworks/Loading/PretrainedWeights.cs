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
        /// used, is an error, and so is a size that does not fit a weight that has its shape; then no weight is changed.
        /// For a network that has not run, sizes that do not fit show when it first does.
        /// </summary>
        /// <param name="file">The file.</param>
        /// <param name="source">For the name of each weight here, such as <c>blocks[0].first.scale</c>, where it is.</param>
        /// <param name="ignore">Tensors of the file that are meant to be left, such as a mask it keeps.</param>
        /// <param name="format">
        /// <see cref="WeightFormat.Int8"/> or <see cref="WeightFormat.Int4"/> to make the matrices small as they are read,
        /// one at a time, as <see cref="Module.Shrink"/> does.
        /// </param>
        public void Load(
            SafeTensorsFile file, Func<string, FromFile> source, Func<string, bool>? ignore = null,
            WeightFormat format = WeightFormat.Float)
        {
            if (format == WeightFormat.Ternary)
                throw new ArgumentException("Ternary weights are trained as such, not made from a file of floats.", nameof(format));
            var used = new HashSet<string>();
            // Nothing is changed before all of the file has been read and found to be right.
            var all = new List<Action>();
            float[] room = []; // for a matrix that is made small, used again for each
            var shapes = new Dictionary<Stored, int[]>(); // one that two layers share must be given one shape
            foreach (var (name, stored) in network.Numbers())
            {
                var from = source(name);
                int[] shape = [.. file.Shape(from.Name)];
                used.Add(from.Name);
                ElementType? small = stored is Weight weight ? weight.SmallType(shape, format) : null;
                if (from.Parts != 1 && (shape.Length == 0 || from.Parts < 1 || shape[^1] % from.Parts != 0
                        || from.Part < 0 || from.Part >= from.Parts))
                    throw new InvalidDataException($"'{from.Name}' cannot be cut into {from.Parts} parts.");

                float[] data;
                if (small is not null && from.Parts == 1)
                {
                    int count = Tensor.Count(shape);
                    if (room.Length < count)
                        room = GC.AllocateUninitializedArray<float>(count);
                    file.Read(from.Name, room.AsSpan(0, count));
                    data = room;
                }
                else
                    data = file.Read(from.Name);

                if (from.Parts != 1)
                {
                    int whole = shape[^1], width = whole / from.Parts;
                    var part = new float[data.Length / from.Parts];
                    for (int row = 0; row < data.Length / whole; row++)
                        data.AsSpan(row * whole + from.Part * width, width).CopyTo(part.AsSpan(row * width));
                    (data, shape[^1]) = (part, width);
                }

                stored.CheckShape(from.Name, shape);
                if (shapes.TryGetValue(stored, out var before) && !before.SequenceEqual(shape))
                    throw new InvalidDataException(
                        $"'{name}' is shared, and is {Tensor.Describe(before)} in one place of the file and {Tensor.Describe(shape)} in '{from.Name}'.");
                shapes[stored] = shape;

                if (small is { } type)
                {
                    var leaf = stored.SmallLeaf(shape, type);
                    var packed = SmallWeights.Pack(data, leaf);
                    all.Add(() => stored.Load(from.Name, leaf, packed));
                }
                else
                    all.Add(() => stored.Load(from.Name, shape, data));
            }

            var left = file.Names.Where(n => !used.Contains(n) && ignore?.Invoke(n) != true).Order(StringComparer.Ordinal).ToArray();
            if (left.Length > 0)
                throw new InvalidDataException(
                    $"The network has no place for {left.Length} tensors of the file, such as {string.Join(", ", left.Take(3))}.");
            foreach (var load in all)
                load();
            if (format != WeightFormat.Float)
            {
                room = [];
                Module.FreeMemory();
            }
        }
    }
}
