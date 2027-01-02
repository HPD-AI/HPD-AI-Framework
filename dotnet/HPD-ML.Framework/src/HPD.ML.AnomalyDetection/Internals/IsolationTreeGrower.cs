namespace HPD.ML.AnomalyDetection;

using System.Numerics;

/// <summary>Grows one tree on a sample of the rows.</summary>
internal static class IsolationTreeGrower
{
    /// <summary>
    /// A split takes a feature at random, and a place at random between its least and greatest value. It stops at the
    /// height that a tree of so many rows has on average, because only shorter paths tell odd rows from others.
    /// </summary>
    public static IsolationTree Grow(FeatureRows source, int rowsPerTree, Random random)
        => Grow(source, Sample(source.Count, rowsPerTree, random), random);

    /// <param name="rows">The sample: which rows of the source, which it takes.</param>
    /// <param name="random">Where drawing the sample left off.</param>
    public static IsolationTree Grow(FeatureRows source, int[] rows, Random random)
    {
        int count = rows.Length;
        int highest = BitOperations.Log2((uint)Math.Max(count, 2) - 1) + 1;

        // Feature after feature, because a split looks at one feature of many rows.
        var values = new float[(long)count * source.FeatureCount];
        for (int i = 0; i < count; i++)
        {
            var row = source[rows[i]];
            for (int f = 0; f < row.Length; f++)
                values[(long)f * count + i] = row[f];
            rows[i] = i;
        }

        // A feature that is the same in the whole sample can never split it.
        var features = new int[source.FeatureCount];
        int varying = 0;
        for (int f = 0; f < features.Length; f++)
        {
            var (least, greatest) = Range(values.AsSpan(f * count, count), rows);
            if (least < greatest)
                features[varying++] = f;
        }

        var splitFeatures = new List<int>();
        var thresholds = new List<float>();
        var leftChildren = new List<int>();
        var nodes = new List<(int From, int Count, int Depth)> { (0, count, 0) };
        for (int at = 0; at < nodes.Count; at++)
        {
            var (from, size, depth) = nodes[at];
            var inNode = rows.AsSpan(from, size);
            int feature = 0, left = 0;
            float threshold = 0;
            // A drawn feature may be the same in all these rows. It says nothing about them, so draw another one.
            for (int remaining = depth < highest && size > 1 ? varying : 0; remaining > 0; remaining--)
            {
                int drawn = random.Next(remaining);
                (features[drawn], features[remaining - 1]) = (features[remaining - 1], features[drawn]);
                var column = values.AsSpan(features[remaining - 1] * count, count);
                var (least, greatest) = Range(column, inNode);
                if (least == greatest)
                    continue;

                (feature, left, threshold) = (features[remaining - 1], nodes.Count, Between(least, greatest, random));
                int inLeft = Partition(column, inNode, threshold);
                nodes.Add((from, inLeft, depth + 1));
                nodes.Add((from + inLeft, size - inLeft, depth + 1));
                break;
            }
            splitFeatures.Add(feature);
            thresholds.Add(threshold);
            leftChildren.Add(left);
        }
        return new IsolationTree([.. splitFeatures], [.. thresholds], [.. leftChildren], [.. nodes.Select(n => n.Count)]);
    }

    /// <summary>Different rows, each set of them equally likely (Floyd's method). It costs no more for a table of many rows.</summary>
    internal static int[] Sample(int rows, int wanted, Random random)
    {
        if (wanted >= rows)
            return [.. Enumerable.Range(0, rows)];

        var drawn = new HashSet<int>(wanted);
        var sample = new int[wanted];
        for (int i = 0, last = rows - wanted; i < wanted; i++, last++)
        {
            int row = random.Next(last + 1);
            sample[i] = drawn.Add(row) ? row : last;
            if (sample[i] == last)
                drawn.Add(last);
        }
        return sample;
    }

    /// <summary>At least the least value and below the greatest, so that both sides get a row. Rounding could give the greatest.</summary>
    internal static float Between(float least, float greatest, Random random)
    {
        float place = (float)(least + random.NextDouble() * ((double)greatest - least));
        return place < greatest ? place : MathF.BitDecrement(greatest);
    }

    private static (float Least, float Greatest) Range(ReadOnlySpan<float> column, ReadOnlySpan<int> rows)
    {
        float least = column[rows[0]], greatest = least;
        foreach (int row in rows)
        {
            float value = column[row];
            least = value < least ? value : least;
            greatest = value > greatest ? value : greatest;
        }
        return (least, greatest);
    }

    /// <summary>Puts the rows that go left first, and gives their number.</summary>
    private static int Partition(ReadOnlySpan<float> column, Span<int> rows, float threshold)
    {
        int left = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            if (column[rows[i]] <= threshold)
            {
                (rows[i], rows[left]) = (rows[left], rows[i]);
                left++;
            }
        }
        return left;
    }
}
