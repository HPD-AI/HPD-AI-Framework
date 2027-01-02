namespace HPD.ML.Clustering;

using HPD.ML.Abstractions;
using HPD.ML.Core;

internal static class NeighborSearch
{
    /// <summary>For each row, the least radius with which it has so many rows around it, itself included. Sorted.</summary>
    /// <remarks>
    /// Rows that do not fit in memory are searched in <see cref="Boxes"/>, with the same answer. The answer, 8 bytes for
    /// each row, must fit.
    /// </remarks>
    public static double[] Distances(IDataHandle data, string featureColumn, int minimumNeighbors)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumNeighbors, 1);
        // Beside the numbers, the search tree and the distance of each row.
        using var read = TrainingRows<byte>.Read(data, featureColumn, null, null, null, default, bytesPerRow: 32);
        var held = read.Features is { } features ? FeatureRows.Check(features, featureColumn) : null;
        if (held is null)
            foreach (var block in read.InOrder())
            {
                int bad = block.Values.IndexOfAnyExceptInRange(float.MinValue, float.MaxValue);
                if (bad >= 0)
                    FeatureRows.Check(
                        new(block.Values.Slice(bad / read.Width * read.Width, read.Width).ToArray(), 1, read.Width),
                        featureColumn, block.First + bad / read.Width);
            }
        if (read.Count == 0 || read.Width == 0)
            FeatureRows.Check(new([], read.Count, read.Width), featureColumn);
        if (read.Count < minimumNeighbors)
            throw new InvalidOperationException($"There are only {read.Count} rows, so none has {minimumNeighbors} rows around it, itself included.");

        var pool = BatchPool.Shared;
        using var room = pool.Reserve();
        if (held is null && !room.TryGrow(read.Count * (long)sizeof(double)))
            throw new MemoryBudgetException(
                $"The distances of {read.Count:N0} rows do not fit the memory budget of {pool.Budget:N0} bytes. " +
                "Ask about a part of the rows, or raise BatchPool.Shared.Budget.");
        var distances = new double[read.Count];
        if (held is not null)
        {
            var tree = new PointTree(held);
            Parallel.For(0, held.Count, () => new double[minimumNeighbors], (row, _, least) =>
            {
                tree.NearestDistances(held[row], least);
                distances[row] = Root(least[^1]);
                return least;
            }, _ => { });
        }
        else
        {
            using var boxes = Boxes.Build(read, pool, default, minimumNeighbors * (long)sizeof(double));
            InBoxes(boxes, minimumNeighbors, distances);
        }
        Array.Sort(distances);
        return distances;
    }

    private static void InBoxes(Boxes boxes, int neighbors, double[] distances)
    {
        for (int a = 0; a < boxes.Count; a++)
        {
            var rows = boxes.Load(a);
            var least = new double[checked(rows.Ids.Length * neighbors)];
            Array.Fill(least, double.PositiveInfinity);
            foreach (int b in boxes.Near(a, double.PositiveInfinity))
            {
                var pending = Enumerable.Range(0, rows.Ids.Length)
                    .Where(i => boxes.ToPoint(b, rows[i]) < least[(i + 1) * neighbors - 1]).ToArray();
                if (pending.Length == 0)
                    continue;
                var tree = boxes.Load(b).Tree(default);
                Parallel.ForEach(pending, i => tree.AddNearest(rows[i], least.AsSpan(i * neighbors, neighbors)));
            }
            for (int i = 0; i < rows.Ids.Length; i++)
                distances[rows.Ids[i]] = Root(least[(i + 1) * neighbors - 1]);
        }
    }

    /// <summary>Rounded up if it must be rounded: as a radius, it has to reach the point that it was measured to.</summary>
    private static double Root(double square)
    {
        double root = Math.Sqrt(square);
        return root * root < square ? Math.BitIncrement(root) : root;
    }
}
