namespace HPD.ML.AnomalyDetection.Tests;

using HPD.ML.Core;

/// <summary>Path lengths and scores that can be computed by hand.</summary>
public class IsolationTreeTests
{
    /// <summary>2·H(n - 1) - 2·(n - 1)/n with H as a fraction. H(255) was summed with Python's fractions module.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 5.0 / 3)]
    [InlineData(4, 13.0 / 6)]
    [InlineData(5, 77.0 / 30)]
    [InlineData(256, 10.248689925634562)]
    public void AveragePathLength_IsExact(int rows, double expected)
        => Assert.Equal(expected, IsolationTree.AveragePathLength(rows), 1e-14);

    /// <summary>Above 100 rows the harmonic number comes from its series.</summary>
    [Theory]
    [InlineData(101)]
    [InlineData(102)]
    [InlineData(5000)]
    [InlineData(1_000_000)]
    public void AveragePathLength_OfManyRows_IsTheSum(int rows)
    {
        double harmonic = 0;
        for (int i = rows - 1; i > 0; i--)
            harmonic += 1.0 / i;
        Assert.Equal(2 * harmonic - 2.0 * (rows - 1) / rows, IsolationTree.AveragePathLength(rows), 1e-13);
    }

    /// <summary>x0 at most 0: alone after 1 split. Else x1 at most 2: alone after 2. Else 2 splits, and 3 rows left.</summary>
    private static readonly IsolationTree Two = new([0, 0, 1, 0, 0], [0, 0, 2, 0, 0], [1, 0, 3, 0, 0], [5, 1, 4, 1, 3]);

    /// <summary>One split: x1 at most 10, with 4 rows, or above.</summary>
    private static readonly IsolationTree One = new([1, 0, 0], [10, 0, 0], [1, 0, 0], [5, 4, 1]);

    [Theory]
    [InlineData(0f, 0f, 1)]
    [InlineData(0.1f, 2f, 2)]
    [InlineData(0.1f, 2.1f, 2 + 5.0 / 3)]
    public void PathLength_CountsTheSplits_AndTheRowsThatAreLeft(float a, float b, double expected)
        => Assert.Equal(expected, new FlatIsolationTrees([Two]).TotalPathLength([a, b]), 1e-12);

    [Fact]
    public void Score_IsTwoToTheMeanPathOverTheUsualOne()
    {
        var forest = new IsolationForestParameters([Two, One], featureCount: 2, rowsPerTree: 5, threshold: 0.5);
        double mean = (2 + 5.0 / 3 + 1) / 2;
        Assert.Equal((float)Math.Pow(2, -mean / (77.0 / 30)), forest.Score([1, 20]));
    }

    /// <summary>Eight trees are walked at once, and the rest one by one. All must take their own path.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(20)]
    public void ManyTrees_GiveTheSumOfTheSingleOnes(int trees)
    {
        var rows = TestHelper.Cloud(400, 3, seed: 1);
        var grown = Enumerable.Range(0, trees)
            .Select(i => IsolationTreeGrower.Grow(TestHelper.Rows(rows), 10 + 30 * i, new Random(i))).ToList();
        var together = new FlatIsolationTrees(grown);
        foreach (var row in rows)
            Assert.Equal(grown.Sum(tree => tree.PathLength(Leaf(tree, row))), together.TotalPathLength(row), 1e-10);

        static int Leaf(IsolationTree tree, float[] row)
        {
            int at = 0;
            while (tree.LeftChildren[at] != 0)
                at = tree.LeftChildren[at] + (row[tree.SplitFeatures[at]] <= tree.Thresholds[at] ? 0 : 1);
            return at;
        }
    }

    /// <summary>The walk has no bounds checks, so it must stay in the table whatever the numbers are.</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(16)]
    public void Score_OfNaN_IsThatOfAVerySmallNumber(int trees)
    {
        var rows = TestHelper.Cloud(300, 2, seed: 1);
        var forest = TestHelper.Table(rows).Fit(new() { NumberOfTrees = trees, Seed = 1 }).Forest();

        Assert.Equal(forest.Score([float.NegativeInfinity, float.NegativeInfinity]), forest.Score([float.NaN, float.NaN]));
        foreach (var row in rows)
            Assert.Equal(forest.Score([float.NegativeInfinity, row[1]]), forest.Score([float.NaN, row[1]]));
    }

    [Fact]
    public void AGrownTree_IsFullUpToItsHeight()
    {
        var rows = TestHelper.Cloud(1000, 4, seed: 2);
        var tree = IsolationTreeGrower.Grow(TestHelper.Rows(rows), 256, new Random(1));

        Assert.Equal(256, tree.RowCounts[0]);
        Assert.Equal(8, tree.Height); // log2(256)
        for (int i = 0; i < tree.RowCounts.Length; i++)
            if (tree.LeftChildren[i] == 0)
                Assert.True(tree.RowCounts[i] == 1 || tree.Depths[i] == 8);
        Assert.Contains(0, tree.SplitFeatures.ToArray());
        Assert.Contains(3, tree.SplitFeatures.ToArray());
    }

    /// <summary>
    /// Three numbers, 0, 1 and 10. The first split leaves 10 alone 9 times in 10, so its path is 0.9·1 + 0.1·2 on
    /// average; that of 0 is 0.1·1 + 0.9·2, and 1 is never alone before the second split.
    /// </summary>
    [Fact]
    public void GrownTrees_HaveTheExpectedPathLengths()
    {
        var model = TestHelper.Data(("X", new[] { 0f, 1f, 10f })).Fit(new() { NumberOfTrees = 20_000, Seed = 1 }, "X");
        var flat = new FlatIsolationTrees(model.Forest().Trees);

        Assert.Equal(1.9, flat.TotalPathLength([0]) / 20_000, 0.01);
        Assert.Equal(2.0, flat.TotalPathLength([1]) / 20_000, 1e-9);
        Assert.Equal(1.1, flat.TotalPathLength([10]) / 20_000, 0.01);
        Assert.Equal((float)Math.Pow(2, -1.1 / (5.0 / 3)), model.Forest().Score([10]), 0.003f);
    }

    [Fact]
    public void Sample_TakesEverySetOfRowsEquallyOften()
    {
        var random = new Random(3);
        var counts = new Dictionary<string, int>();
        for (int i = 0; i < 20_000; i++)
        {
            var sample = IsolationTreeGrower.Sample(5, 3, random).Order().ToArray();
            Assert.Equal(3, sample.Distinct().Count());
            string key = string.Join(",", sample);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        Assert.Equal(10, counts.Count);
        Assert.All(counts.Values, count => Assert.InRange(count, 1800, 2200)); // 2000 with a deviation of 42
    }

    /// <summary>Between two neighbouring numbers there is no other, and a sum of huge ones is not a float.</summary>
    [Theory]
    [InlineData(1f, 1.0000001f)]
    [InlineData(0f, float.Epsilon)]
    [InlineData(-float.Epsilon, 0f)]
    [InlineData(float.MinValue, float.MaxValue)]
    public void Between_LeavesARowOnBothSides(float least, float greatest)
    {
        var random = new Random(4);
        for (int i = 0; i < 1000; i++)
        {
            float place = IsolationTreeGrower.Between(least, greatest, random);
            Assert.True(place >= least && place < greatest);
        }
    }

    [Fact]
    public void AnImpossibleTree_IsRefused()
    {
        void Refused(string part, int[] features, float[] thresholds, int[] left, int[] rows)
            => Assert.Contains(part, Assert.Throws<ArgumentException>(() => new IsolationTree(features, thresholds, left, rows)).Message);

        Refused("at least one node", [], [], [], []);
        Refused("same number", [0], [0, 0], [0], [1]);
        Refused("both children", [0, 0, 0], [0, 0, 0], [1, 1, 0], [3, 2, 1]); // leads back to itself
        Refused("both children", [0, 0, 0], [0, 0, 0], [2, 0, 0], [3, 2, 1]); // the right child is missing
        Refused("both children", [0, 0, 0], [0, 0, 0], [-1, 0, 0], [3, 2, 1]);
        Refused("share", [0, 0, 0], [0, 0, 0], [1, 0, 0], [3, 2, 2]);
        Refused("at least one", [0], [0], [0], [0]);
        Refused("splits feature -1", [-1, 0, 0], [0, 0, 0], [1, 0, 0], [3, 2, 1]);
        Refused("at NaN", [0, 0, 0], [float.NaN, 0, 0], [1, 0, 0], [3, 2, 1]);

        Assert.Contains("trees split 2 features", Assert.Throws<ArgumentOutOfRangeException>(
            () => new IsolationForestParameters([Two], featureCount: 1, rowsPerTree: 5, 0.5)).Message);
        Assert.Contains("5 rows", Assert.Throws<ArgumentException>(
            () => new IsolationForestParameters([Two], featureCount: 2, rowsPerTree: 6, 0.5)).Message);
        Assert.Throws<ArgumentException>(() => new IsolationForestParameters([], 2, 5, 0.5));
    }
}
