namespace HPD.ML.Clustering;

using System.Numerics;

/// <summary>
/// Finds the core points, and which of them are connected. Points are asked for their neighbours, but no list of
/// neighbours is ever kept.
/// </summary>
internal sealed class DensityClusters
{
    private const int NoCore = -1, SeveralClusters = -2;
    private const int FewPoints = 8, FewLeaves = 64;
    private const int SmallGroup = 1000;

    private readonly PointTree _tree;
    private readonly int _features;
    private readonly DistanceLimit _limit;
    private readonly ParallelOptions _parallel;
    private readonly uint[] _cores;  // for each block of the tree, a bit for each core point
    private readonly uint[] _open;   // the same, without those that need not be found any more
    private readonly int[] _parents; // for each position, one nearer to the first of its cluster (union-find)
    private readonly int[] _inNode;  // for each node, a core point if all of its open points are in one cluster

    public DensityClusters(PointTree tree, int features, DistanceLimit limit, CancellationToken ct)
    {
        (_tree, _features, _limit) = (tree, features, limit);
        _parallel = new ParallelOptions { CancellationToken = ct };
        _cores = new uint[tree.Root.Blocks];
        _open = new uint[_cores.Length];
        _parents = [.. Enumerable.Range(0, tree.Count)];
        _inNode = new int[2 * tree.Root.Blocks - 1];
    }

    public bool IsCore(int position) => (_cores[position / PointTree.BlockSize] >> position % PointTree.BlockSize & 1) != 0;

    /// <param name="minimumNeighbors">The points that must be near a core point, with itself.</param>
    /// <param name="report">Is told ten times how many points are done.</param>
    public void FindCores(int minimumNeighbors, Action<int> report)
    {
        MarkDense(_tree.Root, minimumNeighbors);
        int[] open = [.. Enumerable.Range(0, _cores.Length).Where(block => _cores[block] == 0)];
        int step = open.Length / 10 + 1;
        for (int from = 0; from < open.Length; from += step)
        {
            Parallel.For(from, Math.Min(from + step, open.Length), _parallel,
                i => _cores[open[i]] = CoresIn(open[i], minimumNeighbors));
            report((int)((long)_tree.Count * Math.Min(from + step, open.Length) / open.Length));
        }
    }

    private uint CoresIn(int block, int enough)
    {
        var points = new Points(_tree, _features, block, stackalloc float[Points.OnStack(_features)]);
        uint cores = 0, unsure = 0;
        for (uint left = _tree.AllOf(block); left != 0; left &= left - 1)
        {
            int place = BitOperations.TrailingZeroCount(left);
            int count = _tree.CountNear(points[place], _limit, enough, FewLeaves);
            if (count >= enough)
                cores |= 1u << place;
            else if (count < 0)
                unsure |= 1u << place;
        }
        if (unsure == 0)
            return cores;

        // Those that need a long search go through the tree together. So a leaf is fetched once for all of them.
        Span<int> counts = stackalloc int[PointTree.BlockSize];
        counts.Clear();
        points.Box(unsure, out var low, out var high);
        var search = new PointTree.Search(_tree, low, high, stackalloc PointTree.Waiting[PointTree.MostWaiting]);
        while (unsure != 0 && search.Next(_limit.Outside, out var leaf))
        {
            for (uint left = unsure; left != 0; left &= left - 1)
            {
                int place = BitOperations.TrailingZeroCount(left);
                var x = points[place];
                if (_tree.ToBox(x, leaf.Id) > _limit.Outside)
                    continue;
                counts[place] += _tree.CountIn(leaf.First, x, _limit, enough - counts[place]);
                if (counts[place] >= enough)
                {
                    cores |= 1u << place;
                    unsure &= ~(1u << place);
                }
            }
        }
        return cores;
    }

    /// <summary>The points of a block, one after another, and room for a box around them.</summary>
    private readonly ref struct Points
    {
        private readonly int _features;
        private readonly Span<float> _values;

        /// <summary>Few features fit on the stack, so that nothing has to be collected.</summary>
        public static int OnStack(int features) => features <= 128 ? (PointTree.BlockSize + 2) * features : 0;

        public Points(PointTree tree, int features, int block, Span<float> stack)
        {
            _features = features;
            _values = stack.Length > 0 ? stack : new float[(PointTree.BlockSize + 2) * features];
            for (uint left = tree.AllOf(block); left != 0; left &= left - 1)
            {
                int place = BitOperations.TrailingZeroCount(left);
                tree.CopyPoint(block * PointTree.BlockSize + place, _values.Slice(place * features, features));
            }
        }

        public ReadOnlySpan<float> this[int place] => _values.Slice(place * _features, _features);

        public void Box(uint of, out ReadOnlySpan<float> low, out ReadOnlySpan<float> high)
        {
            var least = _values.Slice(PointTree.BlockSize * _features, _features);
            var greatest = _values.Slice((PointTree.BlockSize + 1) * _features, _features);
            this[BitOperations.TrailingZeroCount(of)].CopyTo(least);
            least.CopyTo(greatest);
            for (; of != 0; of &= of - 1)
                PointTree.Widen(least, greatest, this[BitOperations.TrailingZeroCount(of)]);
            low = least;
            high = greatest;
        }
    }

    /// <summary>Where many points are so close together that all are near each other, none has to look for neighbours.</summary>
    private void MarkDense(PointTree.Node node, int minimumNeighbors)
    {
        if (_tree.PointsIn(node) < minimumNeighbors)
            return;
        if (_tree.IsWithin(node, _limit))
        {
            for (int block = node.First; block < node.First + node.Blocks; block++)
                _cores[block] = _tree.AllOf(block);
        }
        else if (!node.IsLeaf)
        {
            MarkDense(node.Left, minimumNeighbors);
            MarkDense(node.Right, minimumNeighbors);
        }
    }

    /// <summary>
    /// Joins all core points that are near each other. A point need not search a part of the tree that is in its own
    /// cluster already. So each one first joins a few that are quickly found, which connects most of every cluster.
    /// <para>
    /// After that, each one must look at all others, but a pair needs only one of the two to look. So a point that has
    /// looked is taken out. The first are those that keep parts of the tree from being in one cluster: small groups at
    /// the edge of a cluster, and then points of several clusters that share a block.
    /// </para>
    /// </summary>
    public void Connect()
    {
        JoinDense(_tree.Root);
        Parallel.For(0, _cores.Length, _parallel, JoinFew);
        _cores.CopyTo(_open, 0);
        LookAround(InSmallGroups());
        LookAround(InSharedBlocks());
        LookAround([.. _open]);
    }

    /// <summary>The parts that are in one cluster grow with each round, so the first ones are short.</summary>
    private void LookAround(uint[] cores)
    {
        for (int from = 0, size = 64; from < cores.Length; from += size, size = from)
        {
            Update(_tree.Root);
            int to = (int)Math.Min(cores.Length, (long)from + size);
            Parallel.For(from, to, _parallel, block => JoinAll(block, cores[block]));
            for (int block = from; block < to; block++)
                _open[block] &= ~cores[block];
        }
    }

    private uint[] InSharedBlocks()
    {
        Update(_tree.Root);
        var shared = new uint[_open.Length];
        void Find(PointTree.Node node)
        {
            if (_inNode[node.Id] != SeveralClusters)
                return;
            if (node.IsLeaf)
            {
                shared[node.First] = _open[node.First];
                return;
            }
            Find(node.Left);
            Find(node.Right);
        }
        Find(_tree.Root);
        return shared;
    }

    private uint[] InSmallGroups()
    {
        var sizes = new int[_parents.Length];
        for (int position = 0; position < sizes.Length; position++)
            if (IsCore(position))
                sizes[First(position)]++;
        var small = new uint[_cores.Length];
        for (int position = 0; position < sizes.Length; position++)
            if (IsCore(position) && sizes[First(position)] < SmallGroup)
                small[position / PointTree.BlockSize] |= 1u << position % PointTree.BlockSize;
        return small;
    }

    private void JoinFew(int block)
    {
        if (_cores[block] == 0)
            return;
        var points = new Points(_tree, _features, block, stackalloc float[Points.OnStack(_features)]);
        Span<PointTree.Waiting> waiting = stackalloc PointTree.Waiting[PointTree.MostWaiting];
        for (uint left = _cores[block]; left != 0; left &= left - 1)
        {
            int place = BitOperations.TrailingZeroCount(left);
            var x = points[place];
            var search = new PointTree.Search(_tree, x, x, waiting);
            for (int near = 0, leaves = 0; near < FewPoints && leaves < FewLeaves && search.Next(_limit.Outside, out var leaf); leaves++)
            {
                uint possible = _tree.Possible(x, leaf.First, _limit, out uint certain) & _cores[leaf.First];
                for (; possible != 0; possible &= possible - 1)
                {
                    int other = BitOperations.TrailingZeroCount(possible), position = leaf.First * PointTree.BlockSize + other;
                    if ((certain >> other & 1) != 0 || _tree.DistanceSquared(x, position) <= _limit.Exact)
                    {
                        near++;
                        Join(block * PointTree.BlockSize + place, position);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Joins some core points of a block with all open points near them. They go through the tree together, with a box
    /// around them, and ask one by one only at the leaves.
    /// </summary>
    private void JoinAll(int block, uint cores)
    {
        if (cores == 0)
            return;
        var points = new Points(_tree, _features, block, stackalloc float[Points.OnStack(_features)]);
        points.Box(cores, out var low, out var high);
        int own = block * PointTree.BlockSize, one = own + BitOperations.TrailingZeroCount(cores);
        bool together = true;
        for (uint left = cores; left != 0; left &= left - 1)
            together &= First(own + BitOperations.TrailingZeroCount(left)) == First(one);

        Span<PointTree.Node> waiting = stackalloc PointTree.Node[PointTree.MostWaiting];
        int waits = 0;
        waiting[waits++] = _tree.Root;
        while (waits > 0)
        {
            var node = waiting[--waits];
            int inNode = _inNode[node.Id];
            if (inNode == NoCore
                || (inNode >= 0 && together && First(inNode) == First(one))
                || _tree.ToBox(low, high, node.Id) > _limit.Outside)
                continue;
            if (!node.IsLeaf)
            {
                waiting[waits++] = node.Right;
                waiting[waits++] = node.Left;
                continue;
            }
            for (uint left = cores; left != 0; left &= left - 1)
            {
                int place = BitOperations.TrailingZeroCount(left);
                JoinLeaf(points[place], own + place, node, inNode);
            }
        }
    }

    private void JoinLeaf(ReadOnlySpan<float> x, int position, PointTree.Node leaf, int inLeaf)
    {
        if ((inLeaf >= 0 && First(inLeaf) == First(position)) || _tree.ToBox(x, leaf.Id) > _limit.Outside)
            return;
        uint possible = _tree.Possible(x, leaf.First, _limit, out uint certain) & _open[leaf.First];
        for (; possible != 0; possible &= possible - 1)
        {
            int place = BitOperations.TrailingZeroCount(possible), other = leaf.First * PointTree.BlockSize + place;
            if (First(other) == First(position)
                || ((certain >> place & 1) == 0 && _tree.DistanceSquared(x, other) > _limit.Exact))
                continue;
            Join(position, other);
            if (inLeaf >= 0)
                return;
        }
    }

    private void JoinDense(PointTree.Node node)
    {
        if (_tree.IsWithin(node, _limit))
        {
            int first = -1;
            for (int block = node.First; block < node.First + node.Blocks; block++)
            {
                for (uint left = _cores[block]; left != 0; left &= left - 1)
                {
                    int position = block * PointTree.BlockSize + BitOperations.TrailingZeroCount(left);
                    first = first < 0 ? position : first;
                    Join(first, position);
                }
            }
        }
        else if (!node.IsLeaf)
        {
            JoinDense(node.Left);
            JoinDense(node.Right);
        }
    }

    private int Update(PointTree.Node node)
    {
        if (!node.IsLeaf)
        {
            int left = Update(node.Left), right = Update(node.Right);
            return _inNode[node.Id] = left == NoCore ? right
                : right == NoCore ? left
                : left >= 0 && right >= 0 && First(left) == First(right) ? left
                : SeveralClusters;
        }
        int one = NoCore;
        for (uint left = _open[node.First]; left != 0; left &= left - 1)
        {
            int position = node.First * PointTree.BlockSize + BitOperations.TrailingZeroCount(left);
            if (one >= 0 && First(one) != First(position))
                return _inNode[node.Id] = SeveralClusters;
            one = position;
        }
        return _inNode[node.Id] = one;
    }

    /// <summary>
    /// The first position of the cluster as it is now. Several threads may join clusters meanwhile, and then two equal
    /// answers still mean the same cluster, but two different ones may be out of date.
    /// </summary>
    public int First(int position)
    {
        while (true)
        {
            int parent = Volatile.Read(ref _parents[position]);
            if (parent == position)
                return position;
            int next = Volatile.Read(ref _parents[parent]);
            if (next != parent)
                Interlocked.CompareExchange(ref _parents[position], next, parent);
            position = next;
        }
    }

    /// <summary>Links only ever go to an earlier position, so there is no circle, and the result has no order.</summary>
    private void Join(int a, int b)
    {
        while ((a = First(a)) != (b = First(b)))
        {
            if (a < b)
                (a, b) = (b, a);
            if (Interlocked.CompareExchange(ref _parents[a], b, a) == a)
                return;
        }
    }
}
