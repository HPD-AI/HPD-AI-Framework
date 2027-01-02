namespace HPD.ML.Clustering;

using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

/// <summary>
/// A k-d tree that finds the points near a place. Its leaves are blocks of 32 points, compared all at once. With many
/// features the boxes stop helping, and what is left is a plain search through the blocks.
/// <para>
/// All blocks but the last are full, and the left half of a node gets the greater half of its blocks. So a node is just
/// (Node, Blocks, First): its boxes' place, how many blocks it holds, and the first of them.
/// </para>
/// </summary>
internal sealed class PointTree
{
    public const int BlockSize = 32;
    public const int MostWaiting = 40; // deeper than any tree

    private readonly int _features;
    private readonly float[] _values;    // block after block; in a block, the 32 values of one feature after another
    private readonly float[] _low, _high; // the box of each node
    private readonly int[] _rows;        // the row of the point at each position

    public readonly record struct Node(int Id, int Blocks, int First)
    {
        public bool IsLeaf => Blocks == 1;
        private int Half => (Blocks + 1) / 2;
        public Node Left => new(Id + 1, Half, First);
        public Node Right => new(Id + 2 * Half, Blocks - Half, First + Half);
    }

    public PointTree(FeatureRows rows, CancellationToken ct = default)
    {
        (_features, Count) = (rows.FeatureCount, rows.Count);
        int blocks = (Count + BlockSize - 1) / BlockSize;
        Root = new(0, blocks, 0);
        _rows = [.. Enumerable.Range(0, Count)];
        _values = new float[(long)blocks * BlockSize * _features];
        _low = new float[(2L * blocks - 1) * _features];
        _high = new float[_low.Length];
        Build(rows, Root, new float[Count], new ParallelOptions { CancellationToken = ct });
    }

    public int Count { get; }
    public Node Root { get; }

    /// <summary>The row that the point at a position came from. A position is 32 times its block, plus its place in it.</summary>
    public int RowAt(int position) => _rows[position];

    public int PointsIn(Node node) => Math.Min(Count, (node.First + node.Blocks) * BlockSize) - node.First * BlockSize;

    /// <summary>A bit for each point of a block.</summary>
    public uint AllOf(int block)
        => Count - block * BlockSize is var points and < BlockSize ? (1u << points) - 1 : uint.MaxValue;

    public void CopyPoint(int position, Span<float> to)
    {
        ref float from = ref Value(position);
        for (int f = 0; f < to.Length; f++)
            to[f] = Unsafe.Add(ref from, f * BlockSize);
    }

    /// <summary>
    /// The squared distance that decides. It adds the features in their order, without other instructions on other
    /// processors, so that a result never depends on the machine.
    /// </summary>
    public double DistanceSquared(ReadOnlySpan<float> x, int position)
    {
        ref float point = ref Value(position);
        double sum = 0;
        for (int f = 0; f < x.Length; f++)
        {
            double difference = (double)x[f] - Unsafe.Add(ref point, f * BlockSize);
            sum += difference * difference;
        }
        return sum;
    }

    /// <summary>True if any two points in the node are within the limit. No sum of theirs is above that of the corners.</summary>
    public bool IsWithin(Node node, in DistanceLimit limit)
    {
        double sum = 0;
        for (int f = 0; f < _features; f++)
        {
            double width = (double)_high[node.Id * _features + f] - _low[node.Id * _features + f];
            sum += width * width;
        }
        return sum <= limit.Exact;
    }

    public readonly record struct Waiting(Node Node, float Distance);

    /// <summary>
    /// Goes through the leaves that are not too far away from a point, or from a box around several, near ones first.
    /// For a point, both corners are the point itself.
    /// </summary>
    public ref struct Search
    {
        private readonly PointTree _tree;
        private readonly ReadOnlySpan<float> _low, _high;
        private readonly Span<Waiting> _waiting;
        private int _waits = 1;

        public Search(PointTree tree, ReadOnlySpan<float> low, ReadOnlySpan<float> high, Span<Waiting> waiting)
        {
            _tree = tree;
            _low = low;
            _high = high;
            _waiting = waiting;
            waiting[0] = new(tree.Root, 0);
        }

        /// <param name="outside">The squared distance that is too far. It may shrink from call to call.</param>
        /// <param name="node">The next leaf.</param>
        public bool Next(float outside, out Node node)
        {
            while (_waits > 0)
            {
                (node, float distance) = _waiting[--_waits];
                if (distance > outside)
                    continue;
                while (!node.IsLeaf)
                {
                    Node near = node.Left, far = node.Right;
                    float toNear = _tree.ToBox(_low, _high, near.Id), toFar = _tree.ToBox(_low, _high, far.Id);
                    if (toFar < toNear)
                        (near, far, toFar) = (far, near, toNear);
                    if (!(toFar > outside))
                        _waiting[_waits++] = new(far, toFar);
                    node = near;
                }
                return true;
            }
            node = default;
            return false;
        }
    }

    /// <summary>
    /// How many points are within the limit. It stops once there are <paramref name="enough"/>, or after
    /// <paramref name="mostLeaves"/>, and then it gives -1 if it may have missed some.
    /// </summary>
    public int CountNear(ReadOnlySpan<float> x, in DistanceLimit limit, int enough, int mostLeaves)
    {
        var search = new Search(this, x, x, stackalloc Waiting[MostWaiting]);
        int count = 0;
        for (; count < enough && search.Next(limit.Outside, out var leaf); mostLeaves--)
        {
            if (mostLeaves == 0)
                return -1;
            count += CountIn(leaf.First, x, limit, enough - count);
        }
        return count;
    }

    /// <summary>How many points of a block are within the limit, or at least <paramref name="enough"/> if there are so many.</summary>
    public int CountIn(int block, ReadOnlySpan<float> x, in DistanceLimit limit, int enough)
    {
        uint possible = Possible(x, block, limit, out uint certain) & AllOf(block);
        int count = BitOperations.PopCount(possible & certain);
        for (possible &= ~certain; possible != 0 && count < enough; possible &= possible - 1)
            if (DistanceSquared(x, block * BlockSize + BitOperations.TrailingZeroCount(possible)) <= limit.Exact)
                count++;
        return count;
    }

    /// <summary>
    /// The position of the nearest point within the limit, or -1. Among equally near ones, the one whose first
    /// different feature is the least, so that the order of the rows does not matter.
    /// </summary>
    public int Nearest(ReadOnlySpan<float> x, DistanceLimit limit)
    {
        var search = new Search(this, x, x, stackalloc Waiting[MostWaiting]);
        int nearest = -1;
        while (search.Next(limit.Outside, out var leaf))
        {
            double least = limit.Exact;
            for (uint possible = Possible(x, leaf.First, limit, out _) & AllOf(leaf.First); possible != 0; possible &= possible - 1)
            {
                int position = leaf.First * BlockSize + BitOperations.TrailingZeroCount(possible);
                double distance = DistanceSquared(x, position);
                if (distance < least || (distance == least && (nearest < 0 || IsBefore(position, nearest))))
                    (least, nearest) = (distance, position);
            }
            if (least == 0 && nearest >= 0)
                break;
            if (least < limit.Exact)
                limit = new(least, _features);
        }
        return nearest;
    }

    /// <summary>The squared distances to the nearest points, the least first. There must be at least as many points.</summary>
    public void NearestDistances(ReadOnlySpan<float> x, Span<double> least)
    {
        least.Fill(double.PositiveInfinity);
        AddNearest(x, least);
    }

    /// <summary>Puts the squared distances to points of this tree that are less in the place of the greatest.</summary>
    public void AddNearest(ReadOnlySpan<float> x, Span<double> least)
    {
        var search = new Search(this, x, x, stackalloc Waiting[MostWaiting]);
        var limit = new DistanceLimit(least[^1], _features);
        while (search.Next(limit.Outside, out var leaf))
        {
            for (uint possible = Possible(x, leaf.First, limit, out _) & AllOf(leaf.First); possible != 0; possible &= possible - 1)
            {
                double distance = DistanceSquared(x, leaf.First * BlockSize + BitOperations.TrailingZeroCount(possible));
                if (distance >= least[^1])
                    continue;
                int place = least.Length - 1;
                for (; place > 0 && least[place - 1] > distance; place--)
                    least[place] = least[place - 1];
                least[place] = distance;
            }
            limit = new(least[^1], _features);
        }
    }

    public float ToBox(ReadOnlySpan<float> x, int node) => ToBox(x, x, node);

    /// <summary>The squared distance between the nearest places of a box and a node's box, in float.</summary>
    public float ToBox(ReadOnlySpan<float> low, ReadOnlySpan<float> high, int node)
    {
        ref float nodeLow = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_low), (nint)node * _features);
        ref float nodeHigh = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_high), (nint)node * _features);
        float sum = 0;
        int f = 0;
        if (low.Length >= Vector256<float>.Count)
        {
            var sums = Vector256<float>.Zero;
            for (; f <= low.Length - Vector256<float>.Count; f += Vector256<float>.Count)
            {
                var away = Vector256.Max(Vector256<float>.Zero, Vector256.Max(
                    Vector256.LoadUnsafe(ref nodeLow, (nuint)f) - Vector256.LoadUnsafe(in high[f]),
                    Vector256.LoadUnsafe(in low[f]) - Vector256.LoadUnsafe(ref nodeHigh, (nuint)f)));
                sums += away * away;
            }
            sum = Vector256.Sum(sums);
        }
        for (; f < low.Length; f++)
        {
            float away = Math.Max(Math.Max(Unsafe.Add(ref nodeLow, f) - high[f], low[f] - Unsafe.Add(ref nodeHigh, f)), 0);
            sum += away * away;
        }
        return sum;
    }

    /// <summary>
    /// The points of a block that may be within the limit, and those that certainly are. The last block may have bits
    /// for points that do not exist.
    /// </summary>
    public uint Possible(ReadOnlySpan<float> x, int block, in DistanceLimit limit, out uint certain)
    {
        const int width = 8, featuresBetweenLooks = 8;
        ref float values = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_values), (nint)block * BlockSize * _features);
        Vector256<float> a = default, b = default, c = default, d = default, outside = Vector256.Create(limit.Outside);
        for (int f = 0; f < x.Length; f++)
        {
            var value = Vector256.Create(x[f]);
            a = Add(a, value - Vector256.LoadUnsafe(ref values));
            b = Add(b, value - Vector256.LoadUnsafe(ref values, width));
            c = Add(c, value - Vector256.LoadUnsafe(ref values, 2 * width));
            d = Add(d, value - Vector256.LoadUnsafe(ref values, 3 * width));
            values = ref Unsafe.Add(ref values, BlockSize);
            // With many features, most blocks are too far away long before the last one.
            if (f % featuresBetweenLooks == featuresBetweenLooks - 1
                && Vector256.GreaterThanAll(Vector256.Min(Vector256.Min(a, b), Vector256.Min(c, d)), outside))
            {
                certain = 0;
                return 0;
            }
        }
        var inside = Vector256.Create(limit.Inside);
        certain = Bits(Vector256.LessThan(a, inside), Vector256.LessThan(b, inside), Vector256.LessThan(c, inside), Vector256.LessThan(d, inside));
        // Asked this way round, a NaN is possible, and the exact distance decides.
        return ~Bits(Vector256.GreaterThan(a, outside), Vector256.GreaterThan(b, outside), Vector256.GreaterThan(c, outside), Vector256.GreaterThan(d, outside));

        static Vector256<float> Add(Vector256<float> sum, Vector256<float> difference) => sum + difference * difference;
        static uint Bits(Vector256<float> a, Vector256<float> b, Vector256<float> c, Vector256<float> d)
            => a.ExtractMostSignificantBits() | b.ExtractMostSignificantBits() << width
                | c.ExtractMostSignificantBits() << 2 * width | d.ExtractMostSignificantBits() << 3 * width;
    }

    private ref float Value(int position) => ref _values[(long)(position / BlockSize) * BlockSize * _features + position % BlockSize];

    private bool IsBefore(int position, int other)
    {
        for (int f = 0; f < _features; f++)
        {
            float a = Unsafe.Add(ref Value(position), f * BlockSize), b = Unsafe.Add(ref Value(other), f * BlockSize);
            if (a != b)
                return a < b;
        }
        return false;
    }

    private void Build(FeatureRows rows, Node node, float[] keys, ParallelOptions options)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        int from = node.First * BlockSize, points = PointsIn(node);
        var inNode = _rows.AsSpan(from, points);
        var low = _low.AsSpan(node.Id * _features, _features);
        var high = _high.AsSpan(node.Id * _features, _features);
        rows[inNode[0]].CopyTo(low);
        rows[inNode[0]].CopyTo(high);
        foreach (int row in inNode)
            Widen(low, high, rows[row]);

        if (node.IsLeaf)
        {
            for (int i = 0; i < points; i++)
            {
                var row = rows[inNode[i]];
                ref float to = ref Value(from + i);
                for (int f = 0; f < row.Length; f++)
                    Unsafe.Add(ref to, f * BlockSize) = row[f];
            }
            return;
        }

        int widest = 0;
        for (int f = 1; f < _features; f++)
            if ((double)high[f] - low[f] > (double)high[widest] - low[widest])
                widest = f;
        if (low[widest] < high[widest])
        {
            for (int i = 0; i < points; i++)
                keys[from + i] = rows[inNode[i]][widest];
            Split(keys.AsSpan(from, points), inNode, node.Left.Blocks * BlockSize);
        }

        if (points < 1 << 13)
        {
            Build(rows, node.Left, keys, options);
            Build(rows, node.Right, keys, options);
        }
        else
        {
            Parallel.Invoke(options, () => Build(rows, node.Left, keys, options), () => Build(rows, node.Right, keys, options));
        }
    }

    public static void Widen(Span<float> low, Span<float> high, ReadOnlySpan<float> row)
    {
        if (row.Length >= 8)
        {
            TensorPrimitives.Min(low, row, low);
            TensorPrimitives.Max(high, row, high);
            return;
        }
        for (int f = 0; f < row.Length; f++)
        {
            low[f] = Math.Min(low[f], row[f]);
            high[f] = Math.Max(high[f], row[f]);
        }
    }

    /// <summary>Puts the least keys first, <paramref name="first"/> of them, with their rows (quickselect).</summary>
    internal static void Split(Span<float> keys, Span<int> rows, int first)
    {
        // Some orders of the keys make it slow. Sorting never is.
        for (int rounds = 4 * BitOperations.Log2((uint)keys.Length) + 4; keys.Length > 1; rounds--)
        {
            if (rounds == 0)
            {
                keys.Sort(rows);
                return;
            }
            float a = keys[0], b = keys[keys.Length / 2], c = keys[^1];
            float pivot = Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));
            // Equal keys go to both sides, so that many of them are halved too.
            int left = 0, right = keys.Length - 1;
            while (left <= right)
            {
                while (keys[left] < pivot)
                    left++;
                while (keys[right] > pivot)
                    right--;
                if (left > right)
                    break;
                (keys[left], keys[right]) = (keys[right], keys[left]);
                (rows[left], rows[right]) = (rows[right], rows[left]);
                left++;
                right--;
            }
            // Between the two sides there may be one key, equal to the pivot, which is in its place.
            if (first <= right)
            {
                keys = keys[..(right + 1)];
                rows = rows[..(right + 1)];
            }
            else if (first >= left)
            {
                keys = keys[left..];
                rows = rows[left..];
                first -= left;
            }
            else
            {
                return;
            }
        }
    }
}
