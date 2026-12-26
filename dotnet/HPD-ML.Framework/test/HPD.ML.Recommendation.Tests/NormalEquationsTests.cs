namespace HPD.ML.Recommendation.Tests;

using HPD.ML.Recommendation;

public class NormalEquationsTests
{
    /// <summary>Gauss with pivoting on the matrix as a whole, one number at a time.</summary>
    private static double[] Slow(double[][] rows, double[] targets, double[] weights, double ridge)
    {
        int n = rows[0].Length;
        var m = new double[n][];
        for (int i = 0; i < n; i++)
        {
            m[i] = new double[n + 1];
            for (int j = 0; j < n; j++)
                m[i][j] = rows.Select((r, k) => weights[k] * r[i] * r[j]).Sum() + (i == j ? ridge : 0);
            m[i][n] = rows.Select((r, k) => weights[k] * r[i] * targets[k]).Sum();
        }
        for (int c = 0; c < n; c++)
        {
            int best = Enumerable.Range(c, n - c).MaxBy(r => Math.Abs(m[r][c]));
            (m[c], m[best]) = (m[best], m[c]);
            for (int r = 0; r < n; r++)
                if (r != c)
                {
                    double f = m[r][c] / m[c][c];
                    for (int j = c; j <= n; j++)
                        m[r][j] -= f * m[c][j];
                }
        }
        return [.. m.Select((r, i) => r[n] / r[i])];
    }

    [Fact]
    public void AnySize_SolvesLikeGauss_AndGivesTheLoss()
    {
        var random = new Random(1);
        for (int run = 0; run < 400; run++)
        {
            int n = 1 + run % 21, count = random.Next(0, 40);
            double ridge = Math.Pow(10, random.Next(-3, 3));
            double[][] rows = [.. Enumerable.Range(0, count).Select(_ => Enumerable.Range(0, n).Select(_ => random.Normal()).ToArray())];
            double[] targets = [.. rows.Select(_ => random.Normal())], weights = [.. rows.Select(_ => random.NextDouble() + 0.1)];

            var equations = new NormalEquations(n);
            equations.Clear();
            for (int k = 0; k < count; k++)
            {
                var row = equations.NextRow;
                rows[k].CopyTo(row);
                row[n] = targets[k];
                var weighted = equations.NextWeighted;
                for (int j = 0; j <= n; j++)
                    weighted[j] = weights[k] * row[j];
                equations.Add();
            }
            var solution = new double[n];
            double loss = equations.Solve(ridge, solution);

            var expected = count == 0 ? new double[n] : Slow(rows, targets, weights, ridge);
            for (int i = 0; i < n; i++)
                Assert.Equal(expected[i], solution[i], 1e-9 * (1 + Math.Abs(expected[i])));
            double expectedLoss = ridge * expected.Sum(x => x * x)
                + rows.Select((r, k) => weights[k] * Math.Pow(targets[k] - r.Zip(expected, (a, b) => a * b).Sum(), 2)).Sum();
            Assert.Equal(expectedLoss, loss, 1e-9 * (1 + expectedLoss));
        }
    }

    [Fact]
    public void ARidgeThatIsLostInRounding_StillGivesFiniteNumbers()
    {
        var equations = new NormalEquations(6);
        equations.Clear();
        equations.NextRow.Fill(3); // one row for six unknowns: 3 * (x1 + ... + x6) = 3
        equations.NextRow.CopyTo(equations.NextWeighted);
        equations.Add();
        var solution = new double[6];
        double loss = equations.Solve(1e-300, solution);
        Assert.Equal(1, solution.Sum(), 1e-9);
        Assert.Equal(0, loss, 1e-9);
    }

    [Fact]
    public void ClearAfterAnother_StartsWithWhatItCollected()
    {
        NormalEquations first = new(2), second = new(2), both = new(2);
        foreach (var (equations, value) in new[] { (first, 1.0), (both, 1.0), (both, 2.0) })
        {
            equations.NextRow.Fill(value);
            equations.NextRow[0] = 5;
            equations.NextRow.CopyTo(equations.NextWeighted);
            equations.Add();
        }
        first.Finish();
        second.Clear(first);
        second.NextRow.Fill(2);
        second.NextRow[0] = 5;
        second.NextRow.CopyTo(second.NextWeighted);
        second.Add();
        double[] x = new double[2], y = new double[2];
        Assert.Equal(both.Solve(1, x), second.Solve(1, y), 1e-12);
        Assert.Equal(x[0], y[0], 1e-12);
        Assert.Equal(x[1], y[1], 1e-12);
    }
}
