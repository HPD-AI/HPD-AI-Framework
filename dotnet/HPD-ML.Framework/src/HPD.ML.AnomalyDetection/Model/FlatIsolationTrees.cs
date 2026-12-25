namespace HPD.ML.AnomalyDetection;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
/// All trees of a forest in one table, laid out for speed: eight are walked at the same time, and a step has no branch
/// that the processor could guess wrong. Isolation trees are low, so every walk takes as many steps as the highest of
/// the eight needs, and no step has to ask whether it has arrived.
/// </summary>
internal sealed class FlatIsolationTrees
{
    private const int Together = 8;

    /// <summary>
    /// The two children are next to each other, the left one first. A leaf is its own left child, and every value goes
    /// left there, so that a walk may go on when it has arrived.
    /// </summary>
    private readonly record struct Node(float Threshold, int Feature, int Left);

    private readonly Node[] _nodes;
    private readonly double[] _pathLengths; // of the leaves, at their nodes
    private readonly int[] _roots;
    private readonly int[] _heights;

    /// <summary>One more than the greatest place in the feature vector that a split looks at.</summary>
    public int FeaturesUsed { get; }

    public FlatIsolationTrees(IReadOnlyList<IsolationTree> trees)
    {
        _nodes = new Node[trees.Sum(t => t.RowCounts.Length)];
        _pathLengths = new double[_nodes.Length];
        _roots = new int[trees.Count];
        _heights = new int[trees.Count];
        FeaturesUsed = 1;
        for (int tree = 0, first = 0; tree < trees.Count; first += trees[tree].RowCounts.Length, tree++)
        {
            var from = trees[tree];
            (_roots[tree], _heights[tree]) = (first, from.Height);
            for (int i = 0; i < from.RowCounts.Length; i++)
            {
                if (from.LeftChildren[i] == 0)
                {
                    _nodes[first + i] = new(float.PositiveInfinity, 0, first + i);
                    _pathLengths[first + i] = from.PathLength(i);
                    continue;
                }
                _nodes[first + i] = new(from.Thresholds[i], from.SplitFeatures[i], first + from.LeftChildren[i]);
                FeaturesUsed = Math.Max(FeaturesUsed, from.SplitFeatures[i] + 1);
            }
        }
    }

    /// <summary>The sum over the trees, always in the same order. The caller checks the number of features.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public double TotalPathLength(ReadOnlySpan<float> features)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(features.Length, FeaturesUsed);

        // The constructors made sure that every other index is inside its array.
        ref var nodes = ref MemoryMarshal.GetArrayDataReference(_nodes);
        ref float x = ref MemoryMarshal.GetReference(features);
        double total = 0;
        int tree = 0;
        for (; tree + Together <= _roots.Length; tree += Together)
        {
            var roots = _roots.AsSpan(tree, Together);
            int a = roots[0], b = roots[1], c = roots[2], d = roots[3], e = roots[4], f = roots[5], g = roots[6], h = roots[7];
            int steps = 0;
            foreach (int height in _heights.AsSpan(tree, Together))
                steps = Math.Max(steps, height);
            for (; steps > 0; steps--)
            {
                a = Next(ref nodes, ref x, a);
                b = Next(ref nodes, ref x, b);
                c = Next(ref nodes, ref x, c);
                d = Next(ref nodes, ref x, d);
                e = Next(ref nodes, ref x, e);
                f = Next(ref nodes, ref x, f);
                g = Next(ref nodes, ref x, g);
                h = Next(ref nodes, ref x, h);
            }
            total += _pathLengths[a];
            total += _pathLengths[b];
            total += _pathLengths[c];
            total += _pathLengths[d];
            total += _pathLengths[e];
            total += _pathLengths[f];
            total += _pathLengths[g];
            total += _pathLengths[h];
        }
        for (; tree < _roots.Length; tree++)
        {
            int node = _roots[tree];
            for (int steps = _heights[tree]; steps > 0; steps--)
                node = Next(ref nodes, ref x, node);
            total += _pathLengths[node];
        }
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Next(ref Node nodes, ref float row, int at)
    {
        ref var node = ref Unsafe.Add(ref nodes, (nint)(uint)at);
        // Asked this way round, a NaN goes left as well. To the right, it would walk out of the table from a leaf.
        return node.Left + (Unsafe.Add(ref row, (nint)(uint)node.Feature) > node.Threshold ? 1 : 0);
    }
}
