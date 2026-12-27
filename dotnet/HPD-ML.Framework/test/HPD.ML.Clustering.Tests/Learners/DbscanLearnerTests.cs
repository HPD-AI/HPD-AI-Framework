namespace HPD.ML.Clustering.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class DbscanLearnerTests
{
    private static IDataHandle Table(params float[][] rows) => TestHelper.Data(("Features", rows));
    private static IDataHandle Line(params float[] numbers) => TestHelper.Data(("X", numbers));

    private static IModel Fit(IDataHandle data, double radius, int minimumNeighbors = 5, string column = "Features")
        => new DbscanLearner(radius, column, new() { MinimumNeighbors = minimumNeighbors }).Fit(new LearnerInput(data));

    private static uint[] Clusters(IModel model, IDataHandle data)
        => [.. TestHelper.CollectUInt(model.Transform.Apply(data), "PredictedLabel")];

    private static uint[] Clusters(IDataHandle data, double radius, int minimumNeighbors, string column = "Features")
        => Clusters(Fit(data, radius, minimumNeighbors, column), data);

    [Fact]
    public void Clusters_AreNumberedByTheirFirstRow_AndNoiseIsZero()
    {
        // 20 is only a border point, but it is the first row of its cluster.
        var data = Line(50, 20, 1, 21, 2, 22, 3);
        var model = Fit(data, radius: 1, minimumNeighbors: 3, "X");

        Assert.Equal([0u, 1u, 2u, 1u, 2u, 1u, 2u], Clusters(model, data));
        var parameters = (DbscanParameters)model.Parameters;
        Assert.Equal((2, 1, 7), (parameters.ClusterCount, parameters.NoiseRowCount, parameters.TrainingRowCount));
        Assert.Equal([21f, 2f], parameters.CorePoints.ToArray());
        Assert.Equal([1u, 2u], parameters.CoreClusters.ToArray());
    }

    [Fact]
    public void TheRadius_IsInclusive_AndTheRowItselfCounts()
    {
        Assert.Equal([1u, 1u, 0u], Clusters(Table([0, 0], [3, 4], [30, 40]), radius: 5, minimumNeighbors: 2));
        Assert.Equal([0u, 0u, 0u], Clusters(Table([0, 0], [3, 4], [30, 40]), radius: 5, minimumNeighbors: 3));
        Assert.Equal([0u, 0u, 0u], Clusters(Table([0, 0], [3, 4], [30, 40]), Math.BitDecrement(5.0), minimumNeighbors: 2));
        Assert.Equal([1u, 2u, 3u], Clusters(Table([0, 0], [3, 4], [30, 40]), radius: 1, minimumNeighbors: 1));
    }

    [Fact]
    public void NewRows_JoinTheNearestCorePoint_IfItIsWithinTheRadius()
    {
        var model = Fit(Line(0, 1, 2, 3, 6, 7, 8, 9), radius: 1.5, minimumNeighbors: 3, "X"); // the core points are 1, 2, 7, 8

        Assert.Equal([1u, 1u, 0u, 2u, 2u, 0u, 0u], Clusters(model, Line(-0.5f, 3.5f, 4.5f, 5.5f, 9.5f, 9.6f, float.PositiveInfinity)));
    }

    /// <summary>scikit-learn gives this row to the cluster that it happens to find first.</summary>
    [Fact]
    public void ARowBetweenTwoClusters_DoesNotDependOnTheOrderOfTheRows()
    {
        float[] rows = [-1.5f, -1.5f, -1.5f, -1, 0, 1, 1.5f, 1.5f, 1.5f];
        Assert.Equal([1u, 1u, 1u, 1u, 1u, 2u, 2u, 2u, 2u], Clusters(Line(rows), 1.125, 4, "X"));
        Assert.Equal([1u, 1u, 1u, 1u, 2u, 2u, 2u, 2u, 2u], Clusters(Line([.. rows.Reverse()]), 1.125, 4, "X"));
        // Nearer counts more than lower.
        rows[4] = 0.125f;
        Assert.Equal([1u, 1u, 1u, 1u, 2u, 2u, 2u, 2u, 2u], Clusters(Line(rows), 1.125, 4, "X"));
    }

    [Fact]
    public void AllNoise_OrOneCluster_IsNotAnError_AndCanBeSeen()
    {
        var data = TestHelper.RandomData(200);
        var events = new Dictionary<string, double?>();
        DbscanParameters Seen(double radius)
        {
            var learner = ILearner.Dbscan(radius);
            learner.Progress.Subscribe(new Observer<ProgressEvent>(e => events[e.MetricName!] = e.MetricValue));
            return (DbscanParameters)learner.Fit(new LearnerInput(data)).Parameters;
        }

        var nothing = Seen(1e-6);
        Assert.Equal((0, 200, 0), (nothing.ClusterCount, nothing.NoiseRowCount, nothing.CorePoints.Length));
        Assert.Equal((0, 200, 200), (events["Clusters"], events["NoiseRows"], events["RowsSearched"]));
        Assert.Equal(0u, nothing.ClusterOf([1, 1]));

        var everything = Seen(100);
        Assert.Equal((1, 0, 400), (everything.ClusterCount, everything.NoiseRowCount, everything.CorePoints.Length));
        Assert.Equal((1, 0), (events["Clusters"], events["NoiseRows"]));
    }

    [Fact]
    public void OneRow_DuplicatesAndConstants_Work()
    {
        Assert.Equal([0u], Clusters(Table([1, 2]), 1, 5));
        Assert.Equal([1u], Clusters(Table([1, 2]), 1, 1));
        var same = Enumerable.Repeat(new float[] { 3, 3 }, 1000).ToArray();
        Assert.All(Clusters(Table(same), 1e-300, 1000), c => Assert.Equal(1u, c));
        Assert.All(Clusters(Table(same), 1e-300, 1001), c => Assert.Equal(0u, c));
    }

    /// <summary>In float, the squares of the first would be infinite and those of the last zero.</summary>
    [Theory]
    [InlineData(1e38)]
    [InlineData(1e25)]
    [InlineData(1)]
    [InlineData(1e-25)]
    [InlineData(1e-43)]
    public void HugeAndTinyNumbers_AreClusteredAsOthers(double unit)
    {
        float[] rows = [.. new[] { 0.0, 0.1, 0.2, 1.0, 1.1, 1.2, 3.0 }.Select(v => (float)(v * unit))];
        Assert.Equal([1u, 1u, 1u, 2u, 2u, 2u, 0u], Clusters(Line(rows), 0.25 * unit, 3, "X"));
    }

    [Fact]
    public void TheTrainingRows_KeepTheirClusters_AndTheResultHasNoOrder()
    {
        // The seed gives several clusters that touch, so that rows between them are common.
        var rows = TestHelper.RandomData(3000, seed: 5);
        var features = TestHelper.CollectFloatArray(rows, "Features").ToArray();
        var model = Fit(rows, 0.19, 7);
        var clusters = Clusters(model, rows);
        var parameters = (DbscanParameters)model.Parameters;
        Assert.InRange(parameters.ClusterCount, 5, 200);
        Assert.Equal(parameters.NoiseRowCount, clusters.Count(c => c == 0));

        var order = Enumerable.Range(0, features.Length).ToArray();
        new Random(1).Shuffle(order);
        var shuffled = Clusters(Table([.. order.Select(i => features[i])]), 0.19, 7);
        var pairs = order.Select((row, i) => (clusters[row], shuffled[i])).Distinct().ToList();
        Assert.Equal(parameters.ClusterCount + 1, pairs.Count);
        Assert.Equal(pairs.Count, pairs.Select(p => p.Item2).Distinct().Count());
        Assert.Contains((0u, 0u), pairs);
    }

    /// <summary>Against the definition, on small tables of every awkward kind.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(40)]
    public void RandomTables_AgreeWithAPlainSearch(int features)
    {
        for (int seed = 0; seed < 40; seed++)
        {
            var random = new Random(1000 * features + seed);
            double unit = (seed % 4) switch { 0 => 1e37, 1 => 1e-42, _ => 1 };
            var middles = Enumerable.Range(0, 3).Select(_ => Enumerable.Range(0, features).Select(_ => random.Next(4)).ToArray()).ToArray();
            var rows = Enumerable.Range(0, random.Next(1, 300)).Select(_ => middles[random.Next(3)]
                .Select(m => (float)(unit * (m + (seed % 2 == 0 ? random.Next(3) : random.NextDouble())))).ToArray()).ToArray();
            var others = rows.Select(r => Distance(rows[0], r)).Where(d => d > 0).Order().ToArray();
            double radius = others.Length == 0 ? unit : Math.Sqrt(others[others.Length / 5]);
            int enough = random.Next(1, 12);

            var model = Fit(Table(rows), radius, enough);

            Assert.Equal(PlainSearch(rows, radius * radius, enough), Clusters(model, Table(rows)));
        }
    }

    private static uint[] PlainSearch(float[][] rows, double limit, int enough)
    {
        var core = rows.Select(a => rows.Count(b => Distance(a, b) <= limit) >= enough).ToArray();
        var group = Enumerable.Range(0, rows.Length).ToArray();
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = 0; i < rows.Length; i++)
                for (int j = 0; j < rows.Length; j++)
                    if (core[i] && core[j] && group[j] < group[i] && Distance(rows[i], rows[j]) <= limit)
                        (group[i], changed) = (group[j], true);
        }
        int?[] found = [.. rows.Select((x, i) => core[i] ? group[i] : Enumerable.Range(0, rows.Length)
            .Where(j => core[j] && Distance(x, rows[j]) <= limit)
            .OrderBy(j => Distance(x, rows[j])).ThenBy(j => rows[j], Comparer<float[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b)))
            .Select(j => (int?)group[j]).FirstOrDefault())];
        var numbers = found.OfType<int>().Distinct().ToList();
        return [.. found.Select(f => f is { } g ? (uint)numbers.IndexOf(g) + 1 : 0)];
    }

    private static double Distance(float[] a, float[] b) => a.Zip(b).Sum(p => ((double)p.First - p.Second) * ((double)p.First - p.Second));

    [Fact]
    public void Predictions_KnowThatZeroIsNoise_AndTheSchemaIsKnownBefore()
    {
        var data = Line(1, 2, 3);
        var learner = ILearner.Dbscan(1, "X");
        var before = learner.GetOutputSchema(data.Schema);
        var after = learner.Fit(new LearnerInput(data)).Transform.Apply(data).Schema;

        Assert.Equal(["X", "PredictedLabel"], after.Columns.Select(c => c.Name));
        Assert.Equal(before.Columns.Select(c => (c.Name, c.Type.ClrType)), after.Columns.Select(c => (c.Name, c.Type.ClrType)));
        Assert.True(after.FindByName("PredictedLabel")!.Annotations.TryGetValue("role:NoiseLabel", out int noise));
        Assert.Equal(0, noise);
    }

    [Fact]
    public void BadData_IsAnErrorThatSaysWhatToDo()
    {
        static string Error(IDataHandle data) => Assert.Throws<InvalidOperationException>(() => Fit(data, 1)).Message;

        Assert.Contains("no rows to cluster: column 'Features' is empty", Error(Table()));
        Assert.Contains("row 0 has 2 and row 1 has 1", Error(Table([1, 2], [1])));
        Assert.Contains("needs at least one number", Error(Table([], [])));
        Assert.Contains("Row 1: Column 'Features' has a missing value (NaN)", Error(Table([1, 2], [1, float.NaN])));
        Assert.Contains("ILearner.ReplaceMissing", Error(Table([1, 2], [1, float.NaN])));
        Assert.Contains("Row 0: column 'Features' holds an infinite value", Error(Table([float.NegativeInfinity])));
        Assert.Contains("Row 2: Column 'X' has a missing value", Assert.Throws<InvalidOperationException>(() => Fit(Line(1, 2, float.NaN), 1, column: "X")).Message);

        var model = Fit(Table([1, 2], [1, 2]), 1, 1);
        Assert.Contains("missing value", Assert.Throws<InvalidOperationException>(() => Clusters(model, Table([1, float.NaN]))).Message);
        Assert.Contains("found with 2 features, but 'Features' has 3", Assert.Throws<InvalidOperationException>(() => Clusters(model, Table([1, 2, 3]))).Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void AnImpossibleRadius_IsAnError(double radius)
        => Assert.Contains("above 0", Assert.Throws<ArgumentOutOfRangeException>(() => ILearner.Dbscan(radius)).Message);

    [Fact]
    public void ImpossibleOptionsAndParameters_AreErrors()
    {
        Assert.Contains("at least 1", Assert.Throws<ArgumentOutOfRangeException>(() => ILearner.Dbscan(1, options: new() { MinimumNeighbors = 0 })).Message);

        Assert.Throws<ArgumentException>(() => new DbscanParameters([1, 2, 3], [1u], 2, 1, 5, 0));
        Assert.Throws<ArgumentException>(() => new DbscanParameters([1, 2], [1u, 3u], 1, 1, 5, 0));
        Assert.Throws<ArgumentException>(() => new DbscanParameters([1, 2], [0u, 1u], 1, 1, 5, 0));
        Assert.Throws<ArgumentException>(() => new DbscanParameters([float.NaN], [1u], 1, 1, 5, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DbscanParameters([1], [1u], 1, 0, 5, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DbscanParameters([1], [1u], 1, 1, 5, 5));
        Assert.Throws<ArgumentException>(() => new DbscanParameters([1], [1u], 1, 1, 5, 0).ClusterOf([1, 2]));
    }

    [Fact]
    public async Task ACancelledFit_Stops()
    {
        using var stop = new CancellationTokenSource();
        var learner = ILearner.Dbscan(0.05);
        learner.Progress.Subscribe(new Observer<ProgressEvent>(_ => stop.Cancel()));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => learner.FitAsync(new LearnerInput(TestHelper.RandomData(20_000)), stop.Token));
    }

    [Fact]
    public void NeighborDistances_GiveTheShareOfRowsInDensePlaces()
    {
        Assert.Equal([1, 1, 1, 1, 3], Line(0, 1, 2, 3, 6).NeighborDistances("X", minimumNeighbors: 2));
        Assert.Equal([0, 0, 0, 0, 0], Line(0, 1, 2, 3, 6).NeighborDistances("X", minimumNeighbors: 1));

        var data = TestHelper.RandomData(2000, dim: 3);
        var distances = data.NeighborDistances(minimumNeighbors: 6);
        foreach (int place in new[] { 0, 700, 1500, 1999 })
        {
            var parameters = (DbscanParameters)Fit(data, distances[place], 6).Parameters;
            Assert.Equal(place + 1, parameters.CoreClusters.Length);
        }

        Assert.Contains("only 5 rows", Assert.Throws<InvalidOperationException>(() => Line(0, 1, 2, 3, 6).NeighborDistances("X", 6)).Message);
    }
}
