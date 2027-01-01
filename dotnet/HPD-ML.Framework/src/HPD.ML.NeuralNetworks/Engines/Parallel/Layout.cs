namespace HPD.ML.NeuralNetworks;

using System.Numerics;
using System.Numerics.Tensors;

/// <summary>
/// Where an axis is cut into the parts that the devices of one direction hold: part k runs from where it begins to
/// where the next one begins. Parts may differ in length, and some may be empty.
/// </summary>
/// <remarks>
/// The devices run one program, whose shapes are the same on all of them. So each holds as many places as the longest
/// part has; those past the end of its own part are padding, which holds whatever numbers and is part of no value.
/// </remarks>
internal sealed class Cut : IEquatable<Cut>
{
    private readonly int[] _begins; // one for each part, and then the length of the whole

    private Cut(int[] begins)
    {
        _begins = begins;
        for (int k = 0; k < Parts; k++)
            Longest = Math.Max(Longest, Length(k));
    }

    /// <summary>
    /// Into parts that are as equal as they can be, each beginning at a multiple of <paramref name="align"/>, so that a
    /// form that keeps numbers in blocks can keep whole blocks on each device.
    /// </summary>
    public static Cut Of(int extent, int parts, int align = 1)
    {
        int units = (extent + align - 1) / align, each = units / parts, longer = units % parts;
        return new([.. Enumerable.Range(0, parts + 1).Select(k => Math.Min(extent, align * (k * each + Math.Min(k, longer))))]);
    }

    public int Parts => _begins.Length - 1;

    /// <summary>The length of what is cut.</summary>
    public int Extent => _begins[^1];

    /// <summary>The length of the longest part, which is how many places every device has.</summary>
    public int Longest { get; }

    public int Begin(int part) => _begins[part];

    public int Length(int part) => _begins[part + 1] - _begins[part];

    /// <summary>Whether some device has padding.</summary>
    public bool Padded => (long)Longest * Parts != Extent;

    /// <summary>
    /// The same cut of an axis that has so many numbers where this one has <see cref="Extent"/>, as after a reshape; or
    /// null if a part would not begin at a whole place.
    /// </summary>
    public Cut? Scaled(int extent)
    {
        if (extent == Extent)
            return this;
        var begins = new int[_begins.Length];
        for (int i = 0; i < begins.Length; i++)
        {
            long at = (long)_begins[i] * extent;
            if (at % Extent != 0)
                return null;
            begins[i] = (int)(at / Extent);
        }
        return new(begins);
    }

    public bool Equals(Cut? other) => other is not null && _begins.AsSpan().SequenceEqual(other._begins);

    public override bool Equals(object? other) => Equals(other as Cut);

    public override int GetHashCode() => _begins.Aggregate(17, HashCode.Combine);

    public override string ToString() => string.Join('|', _begins);
}

internal enum Holds
{
    /// <summary>Each device along the direction has all of it.</summary>
    Whole,

    /// <summary>Each has its part of one axis.</summary>
    Split,

    /// <summary>Each has a part of every number, and their sum is the number.</summary>
    Partial
}

/// <summary>What the devices along one direction of a mesh hold of a value.</summary>
internal readonly record struct Entry(Holds Holds, int Axis, Cut? Cut)
{
    public static Entry Whole => default;

    public static Entry Partial => new(Holds.Partial, 0, null);

    public static Entry Split(int axis, Cut cut) => new(Holds.Split, axis, cut);

    /// <summary>Whether it is split along this axis.</summary>
    public bool On(int axis) => Holds == Holds.Split && Axis == axis;

    public override string ToString() => Holds == Holds.Split ? $"Split({Axis}: {Cut})" : Holds.ToString();
}

/// <summary>
/// How the numbers of a value are spread over the devices of a mesh: an <see cref="Entry"/> for each direction. Where
/// two directions split one axis, the earlier one cuts it first, and the later one cuts each of those parts, padding
/// included.
/// </summary>
internal sealed class Layout : IEquatable<Layout>
{
    private readonly Entry[] _entries;

    public Layout(params Entry[] entries) => _entries = entries;

    /// <summary>Every device has all of it.</summary>
    public static Layout Whole(Mesh mesh) => new(new Entry[mesh.Rank]);

    /// <summary>A weight with its axis cut along one direction, and whole along the others.</summary>
    /// <param name="axis">The axis, or -1 for none.</param>
    /// <param name="blocks">An axis of the weight that is made of blocks, which stay whole where it is the split one.</param>
    public static Layout Declared(Tensor weight, int axis, Mesh mesh, Blocks blocks = default, int direction = Mesh.Model)
    {
        if (axis < 0 || mesh.Size(direction) == 1)
            return Whole(mesh);
        if (axis >= weight.Sizes.Length)
            throw new ArgumentException($"{weight} has no axis {axis} to split it along.");
        return Whole(mesh).With(direction, Entry.Split(axis, Cut.Of(weight.Sizes[axis], mesh.Size(direction), Align(weight, axis, blocks))));
    }

    /// <summary>
    /// At multiples of what a part of this axis may begin: of 32 numbers in 8 and 4 bits, along the lines and of 16
    /// lines, so that 32 keeps both whole; of the 4 ternary numbers in a byte; and of a block of the module.
    /// </summary>
    /// <param name="form">Whether the form the numbers are kept in counts, or only the module's blocks.</param>
    public static int Align(Tensor weight, int axis, Blocks blocks, bool form = true)
    {
        // Both axes are cut alike, so that the outputs of one layer and the inputs of the next have the same parts.
        int align = !form ? 1 : SmallWeights.Is(weight.Type) ? SmallWeights.Block : weight.Type == ElementType.Ternary ? 4 : 1;
        int extent = weight.Sizes[axis];
        if (blocks.Count > 1 && blocks.Axis == axis && extent % blocks.Count == 0)
            align = Both(align, extent / blocks.Count, extent);
        return align;
    }

    /// <summary>The smallest number that both divide, or the whole extent if that is less.</summary>
    public static int Both(int a, int b, int extent) => (int)BigInteger.Min(extent, a / BigInteger.GreatestCommonDivisor(a, b) * b);

    public int Rank => _entries.Length;

    public Entry this[int direction] => _entries[direction];

    public Layout With(int direction, Entry entry)
    {
        Entry[] entries = [.. _entries];
        entries[direction] = entry;
        return new(entries);
    }

    public bool IsWhole => _entries.All(e => e.Holds == Holds.Whole);

    /// <summary>Whether some device holds places that are part of no value.</summary>
    public bool Padded => _entries.Any(e => e.Holds == Holds.Split && e.Cut!.Padded);

    /// <summary>The sizes of what each device holds of a value of these sizes.</summary>
    public int[] Sizes(int[] sizes)
    {
        int[] held = [.. sizes];
        foreach (var entry in _entries)
            if (entry.Holds == Holds.Split)
            {
                if (entry.Cut!.Extent != held[entry.Axis])
                    throw new InvalidOperationException($"{this} does not fit {Tensor.Describe(sizes)}.");
                held[entry.Axis] = entry.Cut.Longest;
            }
        return held;
    }

    /// <summary>
    /// For every place that a device has along an axis, which place of the whole axis it is, or -1 for padding.
    /// </summary>
    /// <param name="size">The size of the whole axis.</param>
    public int[] Places(Mesh mesh, int device, int axis, int size)
    {
        int held = size;
        foreach (var entry in _entries)
            if (entry.On(axis))
                held = entry.Cut!.Longest;
        var places = new int[held];
        for (int x = 0; x < held; x++)
        {
            int at = x;
            for (int d = Rank - 1; d >= 0 && at >= 0; d--)
                if (_entries[d].On(axis))
                {
                    int part = mesh.At(device, d);
                    at = at < _entries[d].Cut!.Length(part) ? at + _entries[d].Cut!.Begin(part) : -1;
                }
            places[x] = at;
        }
        return places;
    }

    /// <summary>Whether a device is the first one along every direction in which the value is held like this.</summary>
    public bool First(Mesh mesh, int device, Holds holds)
    {
        for (int d = 0; d < Rank; d++)
            if (_entries[d].Holds == holds && mesh.At(device, d) != 0)
                return false;
        return true;
    }

    /// <summary>What a device holds of these numbers: its part, with 0 in the padding.</summary>
    public float[] Part(Mesh mesh, int device, int[] sizes, ReadOnlySpan<float> whole)
    {
        var part = new float[Tensor.Count(Sizes(sizes))];
        foreach (var (there, here, length) in Runs(mesh, device, sizes))
            whole.Slice(there, length).CopyTo(part.AsSpan(here));
        return part;
    }

    /// <summary>Puts what a device holds into its places of the whole.</summary>
    public void Put(Mesh mesh, int device, int[] sizes, ReadOnlySpan<float> part, Span<float> whole)
    {
        foreach (var (there, here, length) in Runs(mesh, device, sizes))
            part.Slice(here, length).CopyTo(whole[there..]);
    }

    /// <summary>
    /// Puts what every device holds together. <paramref name="part"/> gives what a device holds; it is asked for one of
    /// those that hold the same.
    /// </summary>
    public void Join(Mesh mesh, int[] sizes, Func<int, float[]> part, Span<float> whole)
    {
        bool sums = this.IsPartial();
        if (sums)
            whole.Clear();
        for (int device = 0; device < mesh.Devices; device++)
        {
            if (!First(mesh, device, Holds.Whole))
                continue;
            var held = part(device);
            if (!sums)
                Put(mesh, device, sizes, held, whole);
            else
                foreach (var (there, here, length) in Runs(mesh, device, sizes))
                    TensorPrimitives.Add(whole.Slice(there, length), held.AsSpan(here, length), whole.Slice(there, length));
        }
    }

    /// <summary>
    /// The stretches of numbers that lie side by side both in the whole and in a device's part: where each begins in
    /// the one and in the other, and how long it is.
    /// </summary>
    public IEnumerable<(int Whole, int Part, int Length)> Runs(Mesh mesh, int device, int[] sizes)
    {
        int last = -1;
        foreach (var entry in _entries)
            if (entry.Holds == Holds.Split)
                last = Math.Max(last, entry.Axis);
        if (last < 0)
        {
            yield return (0, 0, Tensor.Count(sizes));
            yield break;
        }
        int[][] places = [.. Enumerable.Range(0, last + 1).Select(axis => Places(mesh, device, axis, sizes[axis]))];
        int block = 1;
        for (int axis = last + 1; axis < sizes.Length; axis++)
            block *= sizes[axis];
        var runs = new List<(int There, int Here, int Length)>();
        int[] innermost = places[last];
        for (int x = 0, end; x < innermost.Length; x = end)
        {
            end = x + 1;
            if (innermost[x] < 0)
                continue;
            while (end < innermost.Length && innermost[end] == innermost[end - 1] + 1)
                end++;
            runs.Add((innermost[x], x, end - x));
        }
        int outer = 1;
        for (int axis = 0; axis < last; axis++)
            outer *= places[axis].Length;
        for (int o = 0; o < outer; o++)
        {
            int rest = o, there = 0, step = 1;
            bool padding = false;
            for (int axis = last - 1; axis >= 0; axis--)
            {
                int place = places[axis][rest % places[axis].Length];
                rest /= places[axis].Length;
                padding |= place < 0;
                there += place * step;
                step *= sizes[axis];
            }
            if (!padding)
                foreach (var run in runs)
                    yield return ((there * sizes[last] + run.There) * block, (o * innermost.Length + run.Here) * block, run.Length * block);
        }
    }

    public bool Equals(Layout? other) => other is not null && _entries.AsSpan().SequenceEqual(other._entries);

    public override bool Equals(object? other) => Equals(other as Layout);

    public override int GetHashCode() => _entries.Aggregate(17, HashCode.Combine);

    public override string ToString() => $"[{string.Join(", ", _entries)}]";
}
