namespace HPD.ML.Clustering;

/// <summary>
/// DBSCAN over <see cref="Boxes"/>: count core points, join the core points that are near each other, give every other
/// row to the cluster of the nearest core point. In memory it keeps an int and a byte for each row, and gives the same
/// clusters as <see cref="DensityClusters"/> does.
/// </summary>
internal static class BoxedDbscan
{
    /// <summary>
    /// For each row, the place of a core point of its cluster, which is the same for all rows of a cluster, or -1 for
    /// noise; and which rows are core points.
    /// </summary>
    public static (int[] Clusters, bool[] Cores) Run(
        Boxes boxes, int rows, int minimumNeighbors, DistanceLimit limit, Action<int> report, CancellationToken ct)
    {
        var cores = new bool[rows];
        var parents = new int[rows];
        for (int i = 0; i < parents.Length; i++)
            parents[i] = i;
        var parallel = new ParallelOptions { CancellationToken = ct };
        FindCores(boxes, cores, minimumNeighbors, limit, report, parallel);
        Connect(boxes, cores, parents, limit, ct);
        Assign(boxes, cores, parents, limit, parallel);
        return (parents, cores);
    }

    private static void FindCores(
        Boxes boxes, bool[] cores, int enough, DistanceLimit limit, Action<int> report, ParallelOptions parallel)
    {
        int done = 0, reported = 0;
        for (int a = 0; a < boxes.Count; a++)
        {
            var rows = boxes.Load(a);
            var counts = new int[rows.Ids.Length];
            foreach (int b in boxes.Near(a, limit.Exact))
            {
                var pending = Enumerable.Range(0, counts.Length)
                    .Where(i => counts[i] < enough && (b == a || boxes.ToPoint(b, rows[i]) <= limit.Exact))
                    .ToArray();
                if (pending.Length == 0)
                    continue;
                var tree = boxes.Load(b).Tree(parallel.CancellationToken);
                var within = limit;
                Parallel.ForEach(pending, parallel,
                    i => counts[i] += tree.CountNear(rows[i], within, enough - counts[i], int.MaxValue));
            }
            for (int i = 0; i < counts.Length; i++)
                cores[rows.Ids[i]] = counts[i] >= enough;
            done += counts.Length;
            while (reported < 10 && done >= (long)cores.Length * (reported + 1) / 10)
                report((int)((long)cores.Length * ++reported / 10));
        }
    }

    private static Boxes.Loaded CoresOf(Boxes boxes, int box, bool[] cores)
    {
        var rows = boxes.Load(box);
        if (rows.Cores is { } held)
            return held;
        var chosen = Enumerable.Range(0, rows.Ids.Length).Where(i => cores[rows.Ids[i]]).ToArray();
        return rows.Cores = Take(rows, chosen, boxes.Width);
    }

    private static Boxes.Loaded Take(Boxes.Loaded rows, int[] chosen, int width)
    {
        var ids = new int[chosen.Length];
        var values = new float[chosen.Length * width];
        for (int i = 0; i < chosen.Length; i++)
        {
            ids[i] = rows.Ids[chosen[i]];
            rows[chosen[i]].CopyTo(values.AsSpan(i * width));
        }
        return new(ids, values, width);
    }

    private static void Connect(Boxes boxes, bool[] cores, int[] parents, DistanceLimit limit, CancellationToken ct)
    {
        int width = boxes.Width;
        for (int a = 0; a < boxes.Count; a++)
        {
            ct.ThrowIfCancellationRequested();
            var own = CoresOf(boxes, a, cores);
            if (own.Ids.Length == 0)
                continue;
            Join(own.Ids, own.Tree(ct));
            foreach (int b in boxes.Near(a, limit.Exact))
            {
                if (b <= a)
                    continue;
                // Only a core point near the other box can have a neighbour in it.
                var left = Enumerable.Range(0, own.Ids.Length).Where(i => boxes.ToPoint(b, own[i]) <= limit.Exact).ToArray();
                if (left.Length == 0)
                    continue;
                var other = CoresOf(boxes, b, cores);
                var right = Enumerable.Range(0, other.Ids.Length).Where(i => boxes.ToPoint(a, other[i]) <= limit.Exact).ToArray();
                if (right.Length == 0)
                    continue;
                int one = First(own.Ids[left[0]]);
                if (left.All(i => First(own.Ids[i]) == one) && right.All(i => First(other.Ids[i]) == one))
                    continue;

                var x = Take(own, left, width);
                var y = Take(other, right, width);
                int[] ids = [.. x.Ids, .. y.Ids];
                Join(ids, new PointTree(new FeatureRows([.. x.Values, .. y.Values], width), ct));
            }
        }

        // Joins the rows whose points are connected, as all of them are core points.
        void Join(int[] ids, PointTree tree)
        {
            var clusters = new DensityClusters(tree, width, limit, ct);
            clusters.FindCores(1, _ => { });
            clusters.Connect();
            for (int position = 0; position < tree.Count; position++)
            {
                int a = First(ids[tree.RowAt(position)]), b = First(ids[tree.RowAt(clusters.First(position))]);
                if (a != b)
                    parents[Math.Max(a, b)] = Math.Min(a, b);
            }
        }

        int First(int row) => Root(parents, row);
    }

    private static int Root(int[] parents, int row)
    {
        while (parents[row] != row)
            row = parents[row] = parents[parents[row]];
        return row;
    }

    private static void Assign(
        Boxes boxes, bool[] cores, int[] parents, DistanceLimit limit, ParallelOptions parallel)
    {
        int width = boxes.Width;
        var ct = parallel.CancellationToken;
        for (int row = 0; row < parents.Length; row++)
            if (cores[row])
                parents[row] = Root(parents, row);
        for (int a = 0; a < boxes.Count; a++)
        {
            ct.ThrowIfCancellationRequested();
            var rows = boxes.Load(a);
            var others = Enumerable.Range(0, rows.Ids.Length).Where(i => !cores[rows.Ids[i]]).ToArray();
            if (others.Length == 0)
                continue;
            var least = new double[others.Length];
            var nearest = new int[others.Length];
            var points = new float[others.Length * width];
            Array.Fill(least, limit.Exact);
            Array.Fill(nearest, -1);
            foreach (int b in boxes.Near(a, limit.Exact))
            {
                var pending = Enumerable.Range(0, others.Length)
                    .Where(i => boxes.ToPoint(b, rows[others[i]]) <= least[i]).ToArray();
                if (pending.Length == 0)
                    continue;
                var core = CoresOf(boxes, b, cores);
                if (core.Ids.Length == 0)
                    continue;
                var tree = core.Tree(ct);
                Parallel.ForEach(pending, parallel, i =>
                {
                    var x = rows[others[i]];
                    int position = tree.Nearest(x, new DistanceLimit(least[i], width));
                    if (position < 0)
                        return;
                    double distance = tree.DistanceSquared(x, position);
                    var point = core[tree.RowAt(position)];
                    // Of equally near ones, the one whose first different number is the least, as the model decides.
                    if (distance < least[i] || nearest[i] < 0 || (distance == least[i] && IsBefore(point, points.AsSpan(i * width, width))))
                    {
                        (least[i], nearest[i]) = (distance, core.Ids[tree.RowAt(position)]);
                        point.CopyTo(points.AsSpan(i * width));
                    }
                });
            }
            for (int i = 0; i < others.Length; i++)
                parents[rows.Ids[others[i]]] = nearest[i] < 0 ? -1 : parents[nearest[i]];
        }

        static bool IsBefore(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
        {
            for (int f = 0; f < a.Length; f++)
                if (a[f] != b[f])
                    return a[f] < b[f];
            return false;
        }
    }
}
