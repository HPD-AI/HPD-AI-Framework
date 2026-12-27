namespace HPD.ML.LightGBM;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
/// All trees of an ensemble in one table, laid out for speed. A step down a tree needs no branch that the processor
/// could guess wrong, and several trees are walked at the same time. The leaves are the same as those of
/// <see cref="RegressionTree.Predict"/>.
/// </summary>
internal sealed class FlatTrees
{
    private const int Together = 8;
    private const int MostOnStack = 512;

    /// <summary>
    /// The two children are next to each other, the left one first. A leaf is its own left child, and every value goes
    /// left there, so that a walk may go on when it has arrived.
    /// </summary>
    private readonly record struct Node(float Threshold, int Feature, int Left, bool MissingLeft);

    private readonly Node[] _nodes;
    private readonly double[] _values; // of the leaves, at their nodes
    private readonly int[] _roots;     // of the trees that are in the table
    private readonly int[] _places;    // of those trees in the ensemble
    private readonly (int Place, RegressionTree Tree)[] _others;
    private readonly int _trees, _features;

    public FlatTrees(IReadOnlyList<RegressionTree> trees)
    {
        var nodes = new List<Node>();
        var values = new List<double>();
        var roots = new List<int>();
        var places = new List<int>();
        var others = new List<(int, RegressionTree)>();
        for (int i = 0; i < trees.Count; i++)
        {
            if (!CanAdd(trees[i]))
            {
                others.Add((i, trees[i]));
                continue;
            }
            roots.Add(nodes.Count);
            places.Add(i);
            Add(trees[i], nodes, values);
        }
        (_nodes, _values, _roots, _places, _others) = ([.. nodes], [.. values], [.. roots], [.. places], [.. others]);
        _trees = trees.Count;
        _features = _nodes.Length == 0 ? 0 : _nodes.Max(n => n.Feature) + 1;
    }

    /// <summary>Adds the leaf that every tree gives, in the order of the trees, to the score of its class.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void AddTo(Span<double> scores, ReadOnlySpan<float> features)
    {
        Span<double> leaves = _trees <= MostOnStack ? stackalloc double[_trees] : new double[_trees];
        Span<float> row = _features <= MostOnStack ? stackalloc float[Math.Max(_features, 1)] : new float[_features];
        for (int i = 0; i < _features; i++)
        {
            float value = i < features.Length ? features[i] : 0f;
            // LightGBM treats values this close to 0 as 0, and has thresholds just beside it.
            row[i] = MathF.Abs(value) <= 1e-35f ? 0f : value;
        }

        // The constructor made sure that every index is inside its array.
        ref var nodes = ref MemoryMarshal.GetArrayDataReference(_nodes);
        ref float x = ref MemoryMarshal.GetReference(row);
        int tree = 0;
        for (; tree + Together <= _roots.Length; tree += Together)
        {
            var roots = _roots.AsSpan(tree, Together);
            int a = roots[0], b = roots[1], c = roots[2], d = roots[3], e = roots[4], f = roots[5], g = roots[6], h = roots[7];
            int moved;
            do
            {
                int a1 = Next(ref nodes, ref x, a), b1 = Next(ref nodes, ref x, b);
                int c1 = Next(ref nodes, ref x, c), d1 = Next(ref nodes, ref x, d);
                int e1 = Next(ref nodes, ref x, e), f1 = Next(ref nodes, ref x, f);
                int g1 = Next(ref nodes, ref x, g), h1 = Next(ref nodes, ref x, h);
                moved = (a ^ a1) | (b ^ b1) | (c ^ c1) | (d ^ d1) | (e ^ e1) | (f ^ f1) | (g ^ g1) | (h ^ h1);
                (a, b, c, d) = (a1, b1, c1, d1);
                (e, f, g, h) = (e1, f1, g1, h1);
            } while (moved != 0);

            var places = _places.AsSpan(tree, Together);
            leaves[places[0]] = _values[a];
            leaves[places[1]] = _values[b];
            leaves[places[2]] = _values[c];
            leaves[places[3]] = _values[d];
            leaves[places[4]] = _values[e];
            leaves[places[5]] = _values[f];
            leaves[places[6]] = _values[g];
            leaves[places[7]] = _values[h];
        }
        for (; tree < _roots.Length; tree++)
        {
            int node = _roots[tree];
            for (int next; (next = Next(ref nodes, ref x, node)) != node;)
                node = next;
            leaves[_places[tree]] = _values[node];
        }
        foreach (var (place, other) in _others)
            leaves[place] = other.Predict(features);

        for (int i = 0, k = 0; i < leaves.Length; i++)
        {
            scores[k] += leaves[i];
            if (++k == scores.Length)
                k = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Next(ref Node nodes, ref float row, int at)
    {
        ref var node = ref Unsafe.Add(ref nodes, (nint)(uint)at);
        float value = Unsafe.Add(ref row, (nint)(uint)node.Feature);
        // Not && and ||, which are branches.
        bool left = value <= node.Threshold | (float.IsNaN(value) & node.MissingLeft);
        return node.Left + (left ? 0 : 1);
    }

    /// <summary>Splits by category, or with zero as a missing value, are rare, and those trees are walked as they are.</summary>
    private static bool CanAdd(RegressionTree tree)
        => tree.NumLeaves == 1 || (!tree.IsCategoricalSplit.Contains(true) && !tree.MissingValues.Any(
            m => m is MissingValueRoute.ZeroAndNaNLeft or MissingValueRoute.ZeroAndNaNRight));

    private static void Add(RegressionTree tree, List<Node> nodes, List<double> values)
    {
        int first = nodes.Count;
        var waiting = new Queue<(int Child, int At)>();
        Reserve(1);
        waiting.Enqueue((tree.NumLeaves == 1 ? ~0 : 0, first));
        while (waiting.TryDequeue(out var next))
        {
            var (child, at) = next;
            if (child < 0)
            {
                nodes[at] = new(float.PositiveInfinity, 0, at, true);
                values[at] = tree.LeafValues[~child];
                continue;
            }
            if (nodes.Count - first >= 2 * tree.NumLeaves)
                throw new InvalidOperationException("The model holds a tree in which a split leads back to itself or to the split of another.");
            int feature = tree.SplitFeatures[child];
            ArgumentOutOfRangeException.ThrowIfNegative(feature);
            double threshold = tree.Thresholds[child];
            nodes[at] = new(RoundDown(threshold), feature, nodes.Count, tree.MissingValues[child] switch
            {
                MissingValueRoute.NaNLeft => true,
                MissingValueRoute.NaNRight => false,
                _ => 0 <= threshold // as if it were 0
            });
            waiting.Enqueue((tree.LeftChild[child], nodes.Count));
            waiting.Enqueue((tree.RightChild[child], nodes.Count + 1));
            Reserve(2);
        }

        void Reserve(int count)
        {
            for (int i = 0; i < count; i++)
            {
                nodes.Add(default);
                values.Add(0);
            }
        }
    }

    /// <summary>The largest float that is not above the number. A float is at most the one exactly if it is at most the other.</summary>
    internal static float RoundDown(double number)
    {
        float near = (float)number;
        return near > number ? MathF.BitDecrement(near) : near;
    }
}
