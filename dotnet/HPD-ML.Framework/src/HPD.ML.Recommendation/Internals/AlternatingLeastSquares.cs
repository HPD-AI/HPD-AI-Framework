namespace HPD.ML.Recommendation;

/// <summary>
/// Finds the factors of users and items. If one side is held still, the best numbers of each one on the other side are an
/// ordinary least squares problem of its own rows. So the sides take turns, and all of one side is solved at the same time.
/// The loss never goes up.
/// </summary>
internal static class AlternatingLeastSquares
{
    private const int RowsInBlock = 512, MostBlocks = 64;

    /// <summary>
    /// For ratings: only the pairs that are there count. The numbers of a side are its factors and its bias.
    /// </summary>
    /// <returns>The loss, with the penalty of this side.</returns>
    public static double SolveRatings(Side side, Side still, CancellationToken ct)
    {
        int factors = side.FactorCount;
        var starts = side.Pairs.Starts;
        return Solve(side, ct, () => new NormalEquations(side.Width), (equations, one, pairs) =>
        {
            equations.Clear();
            for (int i = starts[one] - pairs.Base; i < starts[one + 1] - pairs.Base; i++)
            {
                var other = still[pairs.Others[i]];
                var row = equations.NextRow;
                other[..factors].CopyTo(row);
                row[factors] = 1;
                row[factors + 1] = pairs.Values[i] - other[factors];
                row.CopyTo(equations.NextWeighted);
                equations.Add();
            }
        });
    }

    /// <summary>
    /// For pairs without ratings (Hu, Koren and Volinsky, 2008). Every user goes with every item: the wanted value is 1
    /// if the pair is there and 0 if not, and a pair that is there weighs 1 more for each unit of its value.
    /// </summary>
    /// <returns>The loss, with the penalty of this side.</returns>
    public static double SolveChoices(Side side, Side still, CancellationToken ct)
    {
        // The rows of the pairs that are not there are the same for all, and are added up once. The pairs that are
        // there only add what they weigh more.
        var all = Everything(still, ct);
        int factors = side.FactorCount;
        var starts = side.Pairs.Starts;
        return Solve(side, ct, () => new NormalEquations(factors), (equations, one, pairs) =>
        {
            equations.Clear(all);
            for (int i = starts[one] - pairs.Base; i < starts[one + 1] - pairs.Base; i++)
            {
                double more = pairs.Values[i];
                Span<double> row = equations.NextRow, weighted = equations.NextWeighted;
                still[pairs.Others[i]].CopyTo(row);
                for (int j = 0; j < factors; j++)
                    weighted[j] = row[j] * more;
                // The matrix gets more x row x row, but the right side the whole weight x row x 1.
                row[factors] = (1 + more) / more;
                weighted[factors] = more;
                equations.Add();
            }
        });
    }

    /// <summary>The sum of the products of all rows. It is added up in blocks that do not depend on the number of cores.</summary>
    private static NormalEquations Everything(Side still, CancellationToken ct)
    {
        int rowsInBlock = Math.Max(RowsInBlock, (still.Count + MostBlocks - 1) / MostBlocks);
        var blocks = new NormalEquations[(still.Count + rowsInBlock - 1) / rowsInBlock];
        Parallel.For(0, blocks.Length, new ParallelOptions { CancellationToken = ct }, block =>
        {
            var sum = new NormalEquations(still.FactorCount);
            int to = (int)Math.Min(still.Count, (block + 1L) * rowsInBlock);
            for (int one = block * rowsInBlock; one < to; one++)
            {
                var row = sum.NextRow;
                still[one].CopyTo(row);
                row[^1] = 0;
                row.CopyTo(sum.NextWeighted);
                sum.Add();
            }
            sum.Finish();
            blocks[block] = sum;
        });

        for (int block = 1; block < blocks.Length; block++)
            blocks[0].Add(blocks[block]);
        return blocks[0];
    }

    private static double Solve(
        Side side, CancellationToken ct, Func<NormalEquations> create, Action<NormalEquations, int, PairChunk> collect)
    {
        var losses = new double[side.Count];
        side.Pairs.Chunks(pairs => Parallel.For(
            pairs.From, pairs.To, new ParallelOptions { CancellationToken = ct }, create, (one, _, equations) =>
            {
                collect(equations, one, pairs);
                losses[one] = equations.Solve(side.Ridge[one], side[one]);
                return equations;
            }, _ => { }), ct);

        double sum = 0;
        foreach (double loss in losses)
            sum += loss;
        return sum;
    }
}
