namespace HPD.ML.Clustering;

using HPD.ML.Abstractions;

internal static class NeighborSearch
{
    /// <summary>For each row, the least radius with which it has so many rows around it, itself included. Sorted.</summary>
    public static double[] Distances(IDataHandle data, string featureColumn, int minimumNeighbors)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumNeighbors, 1);
        var rows = FeatureRows.Read(data, featureColumn, CancellationToken.None);
        if (rows.Count < minimumNeighbors)
            throw new InvalidOperationException($"There are only {rows.Count} rows, so none has {minimumNeighbors} rows around it, itself included.");

        var tree = new PointTree(rows);
        var distances = new double[rows.Count];
        Parallel.For(0, rows.Count, () => new double[minimumNeighbors], (row, _, least) =>
        {
            tree.NearestDistances(rows[row], least);
            distances[row] = Root(least[^1]);
            return least;
        }, _ => { });
        Array.Sort(distances);
        return distances;
    }

    /// <summary>Rounded up if it must be rounded: as a radius, it has to reach the point that it was measured to.</summary>
    private static double Root(double square)
    {
        double root = Math.Sqrt(square);
        return root * root < square ? Math.BitIncrement(root) : root;
    }
}
