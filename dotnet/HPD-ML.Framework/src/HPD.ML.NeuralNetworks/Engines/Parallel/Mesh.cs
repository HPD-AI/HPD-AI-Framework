namespace HPD.ML.NeuralNetworks;

/// <summary>
/// The devices that run a step together, arranged in one or more directions. A device's number is that of its
/// coordinates, the first direction going slowest, as the numbers of an array go.
/// </summary>
internal sealed class Mesh : IEquatable<Mesh>
{
    /// <summary>The direction along which the rows of a batch are split, in the mesh that a step makes.</summary>
    public const int Data = 0;

    /// <summary>The direction along which weights with a declared split are, in the mesh that a step makes.</summary>
    public const int Model = 1;

    private readonly int[] _sizes;

    public Mesh(params int[] sizes)
    {
        if (sizes.Length == 0 || sizes.Any(size => size < 1))
            throw new ArgumentException($"A mesh has one or more directions, each of at least one device, not {Tensor.Describe(sizes)}.");
        _sizes = [.. sizes];
        Devices = Tensor.Count(sizes);
    }

    /// <summary>
    /// The mesh of a step: the rows go one way, split weights the other. With nothing split, all devices share the rows.
    /// With split weights, the rows are shared by the smallest number that divides the devices and leaves at least two
    /// to share the weights, or not at all if there is none, as with 2 or 3 devices.
    /// </summary>
    public static Mesh For(int devices, bool splitWeights)
    {
        if (!splitWeights)
            return new(devices, 1);
        for (int data = 2; data * data <= devices; data++)
            if (devices % data == 0)
                return new(data, devices / data);
        return new(1, devices);
    }

    /// <summary>How many directions it has.</summary>
    public int Rank => _sizes.Length;

    public int Devices { get; }

    /// <summary>How many devices lie along a direction.</summary>
    public int Size(int direction) => _sizes[direction];

    /// <summary>Where a device is along a direction.</summary>
    public int At(int device, int direction)
    {
        for (int d = Rank - 1; d > direction; d--)
            device /= _sizes[d];
        return device % _sizes[direction];
    }

    /// <summary>
    /// The devices that differ in these directions and in no other, each group in the order of its numbers: those that
    /// move numbers among one another.
    /// </summary>
    public int[][] Groups(params int[] directions)
        => [.. Enumerable.Range(0, Devices)
            .GroupBy(device => string.Join(',', Enumerable.Range(0, Rank).Where(d => !directions.Contains(d)).Select(d => At(device, d))))
            .Select(group => group.ToArray())];

    public bool Equals(Mesh? other) => other is not null && _sizes.AsSpan().SequenceEqual(other._sizes);

    public override bool Equals(object? other) => Equals(other as Mesh);

    public override int GetHashCode() => _sizes.Aggregate(17, HashCode.Combine);

    public override string ToString() => string.Join('x', _sizes);
}
