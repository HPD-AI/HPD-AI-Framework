namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Which of the engine's devices, such as GPUs, do the work together. A batch keeps its meaning: it is the rows that
/// go through the network together, whatever the number of devices, and they are shared among them. The numbers that
/// come out are those of one device, up to the order in which they are added.
/// </summary>
/// <remarks>
/// A batch that the devices cannot share evenly is still shared: the devices with fewer rows wait for the others. So a
/// batch size that the number of devices divides wastes nothing.
/// <para>
/// Weights with a declared split, such as of a <see cref="Dense"/> with <see cref="Dense.Split"/>, are shared in another
/// direction than the rows: of 4 devices, 2 then share the rows and 2 the weights. With 2 or 3 devices there is one
/// direction only, which goes to the weights, and each device computes all rows.
/// </para>
/// </remarks>
public sealed class Devices
{
    private readonly int _count; // 0 for all of them

    private Devices(int count) => _count = count;

    /// <summary>Every device the engine has.</summary>
    public static Devices All { get; } = new(0);

    /// <summary>One device.</summary>
    public static Devices One { get; } = new(1);

    /// <summary>The first so many. An engine with fewer refuses.</summary>
    public static Devices First(int count)
        => count >= 1 ? new(count) : throw new ArgumentOutOfRangeException(nameof(count), count, "Choose at least one device.");

    internal int Of(int there)
        => _count == 0 ? there
            : _count <= there ? _count
            : throw new ArgumentException($"{_count} devices were asked for, and the engine has {there}.");

    public override string ToString() => _count == 0 ? "All" : _count.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
