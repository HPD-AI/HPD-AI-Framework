namespace HPD.ML.LightGBM.Tests;

/// <summary>The table that all trees share gives the leaves that walking each tree gives.</summary>
public class FlatTreesTests
{
    private static readonly float[] Edges =
        [float.NaN, 0f, -0f, 1e-36f, -1e-36f, 1.1e-35f, 0.1f, -0.1f, 1f, 3f, float.MaxValue, float.PositiveInfinity, float.NegativeInfinity, float.Epsilon];

    private static readonly double[] Thresholds =
        [0, 1e-35, -1e-35, 1.0000000180025095e-35, 0.1, (double)0.1f, -0.1, 1, 0.99999999999, 2.5, double.PositiveInfinity, double.NegativeInfinity, 1e300, -1e300, 4e-46];

    private static RegressionTree Tree(Random random, bool special)
    {
        int leaves = random.Next(1, 20), splits = leaves - 1;
        var left = new int[splits];
        var right = new int[splits];
        // Every new split takes the place of a leaf, as LightGBM grows them.
        for (int split = 1; split < splits; split++)
        {
            (int[] side, int at) = Enumerable.Range(0, split).SelectMany(n => new[] { (left, n), (right, n) })
                .Where(p => p.Item1[p.n] == 0).OrderBy(_ => random.Next()).First();
            side[at] = split;
        }
        int next = 0;
        for (int split = 0; split < splits; split++)
        {
            if (left[split] == 0) left[split] = ~next++;
            if (right[split] == 0) right[split] = ~next++;
        }
        bool[] categorical = [.. left.Select(_ => special && random.Next(4) == 0)];
        return new RegressionTree(leaves,
            [.. left.Select(_ => random.Next(6))], [.. left.Select(_ => Thresholds[random.Next(Thresholds.Length)])], left, right,
            categorical, [.. categorical.Select(c => c ? new HashSet<int> { 0, 3 } : null)],
            [.. left.Select(_ => (MissingValueRoute)random.Next(special ? 5 : 3))],
            [.. Enumerable.Range(0, leaves).Select(_ => random.NextDouble() - 0.5)]);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 3)]
    public void Score_IsTheSumOfTheTrees_ToTheLastBit(bool special, int classes)
    {
        var random = new Random(1);
        for (int model = 0; model < 200; model++)
        {
            RegressionTree[] trees = [.. Enumerable.Range(0, random.Next(0, 30)).Select(_ => Tree(random, special))];
            var ensemble = new TreeEnsemble(trees, 0.25, classes);
            for (int row = 0; row < 30; row++)
            {
                // Some rows are shorter than the trees expect, and some longer.
                float[] features = [.. Enumerable.Range(0, random.Next(9)).Select(_ => Edges[random.Next(Edges.Length)])];
                var expected = new double[classes];
                for (int i = 0; i < trees.Length; i++)
                    expected[i % classes] += trees[i].Predict(features);
                Assert.Equal(expected.Select(e => e + 0.25), ensemble.Score(features));
            }
        }
    }

    [Theory]
    [InlineData(0.1)]
    [InlineData(-0.1)]
    [InlineData(1e300)]
    [InlineData(-1e300)]
    [InlineData(1.5)]
    [InlineData(1e-60)]
    [InlineData(-1e-60)]
    public void RoundDown_GivesTheLargestFloatThatIsNotAbove(double number)
    {
        float rounded = FlatTrees.RoundDown(number);
        Assert.True(rounded <= number);
        Assert.True(MathF.BitIncrement(rounded) > number);
    }

    [Fact]
    public void ATreeThatLeadsInACircle_IsAnError()
    {
        var tree = new RegressionTree(3, [0, 0], [1, 1], [1, 0], [~0, ~1], [false, false], [null, null],
            [MissingValueRoute.NaNRight, MissingValueRoute.NaNRight], [1, 2, 3]);

        Assert.Contains("back to itself", Assert.Throws<InvalidOperationException>(
            () => new TreeEnsemble([tree], 0).Score([0f])).Message);
    }
}
