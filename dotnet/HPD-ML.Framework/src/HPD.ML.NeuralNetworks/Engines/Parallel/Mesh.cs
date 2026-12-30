namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Devices that run a step together, arranged in one or more directions. A <see cref="Placement"/> says which direction
/// the rows of a batch are shared along, and which the weights are split along.
/// </summary>
/// <remarks>
/// <code>var mesh = Mesh.Over(Devices.All).Axes(2, 2, out var data, out var model);</code>
/// A device's place is that of its coordinates, the first direction going slowest, as the numbers of an array go.
/// </remarks>
public sealed class Mesh : IEquatable<Mesh>
{
    /// <summary>As the size of one direction: as many devices as the others leave.</summary>
    public const int Rest = -1;

    /// <summary>The first direction, along which a plan shares rows unless it says another.</summary>
    internal const int Data = 0;

    /// <summary>The second, along which a plan written by hand splits weights unless it says another.</summary>
    internal const int Model = 1;

    private readonly int[] _sizes;

    internal Mesh(params int[] sizes)
        : this(sizes, NeuralNetworks.Devices.First(Math.Max(1, sizes.Aggregate(1, (a, b) => a * b))))
    {
    }

    internal Mesh(int[] sizes, Devices chosen)
    {
        if (sizes.Length == 0 || sizes.Count(size => size == Rest) > 1 || sizes.Any(size => size < 1 && size != Rest))
            throw new ArgumentException(
                $"A mesh has one or more directions, each of at least one device, and at most one of them Mesh.Rest, not {Tensor.Describe(sizes)}.");
        _sizes = [.. sizes];
        Chosen = chosen;
        if (chosen.Count is { } count && (Known ? Devices != count : count % Stated != 0))
            throw new ArgumentException($"A mesh of {this} does not take {count} devices.");
    }

    /// <summary>A mesh of these devices, which <c>Axes</c> arranges.</summary>
    public static MeshBuilder Over(Devices devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        return new(devices);
    }

    /// <summary>How many devices lie along each direction; <see cref="Rest"/> where the engine decides.</summary>
    public IReadOnlyList<int> Shape => _sizes;

    /// <summary>Which devices it is made of.</summary>
    internal Devices Chosen { get; }

    /// <summary>How many directions it has.</summary>
    internal int Rank => _sizes.Length;

    private bool Known => !_sizes.Contains(Rest);

    private int Stated => _sizes.Where(s => s != Rest).Aggregate(1, (a, b) => a * b);

    /// <summary>How many devices it has, where every size is known.</summary>
    internal int Devices => Known ? Stated : throw new InvalidOperationException($"The mesh {this} has no engine yet.");

    /// <summary>How many devices lie along a direction.</summary>
    internal int Size(int direction) => _sizes[direction];

    /// <summary>
    /// The mesh on an engine with so many devices, with every size known, and the engine's number of the device at each
    /// place.
    /// </summary>
    internal (Mesh Mesh, int[] Devices) On(int there)
    {
        var chosen = Chosen.Of(there);
        if (Known ? Devices != chosen.Length : chosen.Length % Stated != 0)
            throw new ArgumentException(
                $"The mesh is {this}, and {Chosen} of the engine are {NeuralNetworks.Devices.Plural(chosen.Length)}. " +
                (chosen.Length < Stated
                    ? "Make the mesh smaller, or run it on an engine with more devices."
                    : $"Make the mesh larger, or choose with Devices.First({Stated})."));
        return (new([.. _sizes.Select(s => s == Rest ? chosen.Length / Stated : s)], Chosen), chosen);
    }

    /// <summary>Where a device is along a direction.</summary>
    internal int At(int device, int direction)
    {
        for (int d = Rank - 1; d > direction; d--)
            device /= _sizes[d];
        return device % _sizes[direction];
    }

    /// <summary>
    /// The devices that differ in these directions and in no other, each group in the order of its numbers: those that
    /// move numbers among one another.
    /// </summary>
    internal int[][] Groups(params int[] directions)
        => [.. Enumerable.Range(0, Devices)
            .GroupBy(device => string.Join(',', Enumerable.Range(0, Rank).Where(d => !directions.Contains(d)).Select(d => At(device, d))))
            .Select(group => group.ToArray())];

    /// <summary>Whether the directions have the same sizes and the same devices are chosen.</summary>
    public bool Equals(Mesh? other) => other is not null && _sizes.AsSpan().SequenceEqual(other._sizes) && Chosen.Equals(other.Chosen);

    public override bool Equals(object? other) => Equals(other as Mesh);

    public override int GetHashCode() => _sizes.Aggregate(Chosen.GetHashCode(), HashCode.Combine);

    public override string ToString() => string.Join('x', _sizes.Select(s => s == Rest ? "*" : s.ToString(System.Globalization.CultureInfo.InvariantCulture)));
}

/// <summary>Arranges the devices of <see cref="Mesh.Over"/> in directions, and gives a value for each of them.</summary>
public sealed class MeshBuilder
{
    private readonly Devices _devices;

    internal MeshBuilder(Devices devices) => _devices = devices;

    /// <summary>One direction, of all the devices.</summary>
    public Mesh Axis(out Direction direction)
    {
        var mesh = new Mesh([_devices.Count ?? Mesh.Rest], _devices);
        direction = new(mesh, 0);
        return mesh;
    }

    /// <summary>Two directions of so many devices each.</summary>
    public Mesh Axes(int first, int second, out Direction one, out Direction two)
    {
        var mesh = new Mesh([first, second], _devices);
        (one, two) = (new(mesh, 0), new(mesh, 1));
        return mesh;
    }

    /// <summary>Three directions of so many devices each.</summary>
    public Mesh Axes(int first, int second, int third, out Direction one, out Direction two, out Direction three)
    {
        var mesh = new Mesh([first, second, third], _devices);
        (one, two, three) = (new(mesh, 0), new(mesh, 1), new(mesh, 2));
        return mesh;
    }
}

/// <summary>One direction of a <see cref="Mesh"/>.</summary>
public sealed class Direction : IEquatable<Direction>
{
    internal Direction(Mesh mesh, int index) => (Mesh, Index) = (mesh, index);

    /// <summary>The mesh it is a direction of.</summary>
    public Mesh Mesh { get; }

    /// <summary>Which of the mesh's directions, from 0.</summary>
    public int Index { get; }

    public bool Equals(Direction? other) => other is not null && Index == other.Index && Mesh.Equals(other.Mesh);

    public override bool Equals(object? other) => Equals(other as Direction);

    public override int GetHashCode() => HashCode.Combine(Mesh, Index);

    public override string ToString() => $"direction {Index} of {Mesh}";
}
