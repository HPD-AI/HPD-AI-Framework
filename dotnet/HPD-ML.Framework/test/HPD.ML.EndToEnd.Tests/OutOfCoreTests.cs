namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.AnomalyDetection;
using HPD.ML.Clustering;
using HPD.ML.Core;
using HPD.ML.Transforms;

/// <summary>
/// What needs the order of all values, or all pairs of rows, is found the same to the last bit where the rows do not fit
/// the memory budget, whatever the batches and threads.
/// </summary>
public sealed class OutOfCoreTests : IDisposable
{
    public void Dispose() => PassLimits.Current = new();

    private static int Bits(float value) => BitConverter.SingleToInt32Bits(value);

    /// <summary>Runs with one thread for the parallel loops, which take the scheduler they are started on.</summary>
    private static T OneThread<T>(Func<T> run)
        => new TaskFactory(new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, 1).ConcurrentScheduler)
            .StartNew(run).GetAwaiter().GetResult();

    // Random, few different values, one value, skewed, zeros of both signs, and NaN and infinities among numbers.
    private static float Hard(Random random, int kind) => kind switch
    {
        0 => (float)(random.NextDouble() * 2000 - 1000),
        1 => random.Next(4),
        2 => 7.5f,
        3 => (float)Math.Pow(random.NextDouble(), 20) * 1e30f,
        4 => random.Next(3) switch { 0 => 0f, 1 => -0f, _ => random.Next(-1, 2) },
        _ => random.Next(10) switch
        {
            0 => float.NaN, 1 => float.PositiveInfinity, 2 => float.NegativeInfinity, 3 => float.Epsilon,
            4 => -float.Epsilon, _ => BitConverter.Int32BitsToSingle(random.Next())
        }
    };

    private const int Kinds = 6;

    // The order of float.CompareTo, with -0 before 0.
    private static int Order(float a, float b)
        => a.CompareTo(b) is var order and not 0 ? order : a == 0 ? float.IsNegative(b).CompareTo(float.IsNegative(a)) : 0;

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 7)]
    [InlineData(999, 100)]
    [InlineData(20_000, 4_096)]
    public void Ranks_AreThoseOfSortedColumns_HoweverTheyAreFound(int rows, int batch)
    {
        var random = new Random(rows);
        var columns = Enumerable.Range(0, Kinds).Select(k => Enumerable.Range(0, rows).Select(_ => Hard(random, k)).ToArray()).ToArray();
        var sorted = columns.Select(c => c.Order(Comparer<float>.Create(Order)).ToArray()).ToArray();
        long[] places = [0, rows - 1, rows / 2, rows / 3, Math.Max(rows / 2 - 1, 0), .. Enumerable.Range(0, 20).Select(_ => (long)random.Next(rows))];

        // Held, and counted 16, 4 or fewer bits at a time.
        foreach (var limits in new PassLimits[]
                 {
                     new(), new() { HeldBytes = 0 }, new() { HeldBytes = rows * 8L }, new() { HeldBytes = 0, WorkBytes = 20_000 },
                     new() { HeldBytes = 0, WorkBytes = 2_000 }
                 })
        {
            PassLimits.Current = limits;
            using var ranks = Ranks.Find("test", sink =>
            {
                sink.Begin(Kinds);
                for (int first = 0; first < rows; first += batch)
                    for (int c = 0; c < Kinds; c++)
                        sink.Add(c, columns[c].AsSpan(first, Math.Min(batch, rows - first)));
            }, (_, _) => places);

            for (int c = 0; c < Kinds; c++)
                Assert.Equal(
                    places.Select(p => float.IsNaN(sorted[c][p]) ? Bits(float.NaN) : Bits(sorted[c][p])),
                    ranks.Of(c).Select(Bits));
            if (limits.HeldBytes == 0)
                Assert.True(ranks.Passes > 1);
        }
    }

    [Fact]
    public void Ranks_ThatAreGivenOtherValuesTheSecondTime_SaySo()
    {
        PassLimits.Current = new() { HeldBytes = 0 };
        int pass = 0;
        Assert.Throws<InvalidOperationException>(() => Ranks.Find("test", sink =>
        {
            sink.Begin(1);
            sink.Add(0, pass++ == 0 ? [1f, 2f, 3f] : [1f, 2f]);
        }, (_, _) => [2]));
    }

    private const int Rows = 30_000;

    private static IDataHandle Table(int batch)
    {
        var random = new Random(5);
        var features = new float[Rows * Kinds];
        var columns = new float[Kinds][];
        for (int k = 0; k < Kinds; k++)
            columns[k] = new float[Rows];
        var many = new float[Rows];
        var label = new int[Rows];
        var amount = new float[Rows];
        for (int i = 0; i < Rows; i++)
        {
            for (int k = 0; k < Kinds; k++)
                features[i * Kinds + k] = columns[k][i] = Hard(random, k);
            // Many different values, most of them as often as each other, and zeros of both signs.
            many[i] = i % 7 == 0 ? (i % 14 == 0 ? -0f : 0f) * 1f : random.Next(9_000);
            label[i] = random.Next(100);
            amount[i] = (float)random.NextDouble();
        }
        return Core.Table.From(
            [("Features", ColumnData.From<float>(features, DataType.Vector(DataType.Float32, Kinds))),
             ("Many", ColumnData.From<float>(many)), ("Label", ColumnData.From<int>(label)),
             ("Amount", ColumnData.From<float>(amount)),
             .. columns.Select((c, k) => ($"C{k}", ColumnData.From<float>(c)))]).ToTable(new() { BatchRows = batch });
    }

    private static int[] Fit(string name, IDataHandle data)
    {
        var input = new LearnerInput(data);
        string[] features = [.. Enumerable.Range(0, Kinds).Select(k => $"C{k}")];
        ILearner learner = name switch
        {
            "median" => new MissingValueReplaceLearner("C5", ReplacementStrategy.Median),
            "median-zeros" => new MissingValueReplaceLearner("C4", ReplacementStrategy.Median),
            "mode" => new MissingValueReplaceLearner("Many", ReplacementStrategy.Mode),
            "mode-zeros" => new MissingValueReplaceLearner("C4", ReplacementStrategy.Mode),
            "bin" => new BinNormalizeLearner("Features", 7),
            "mutual-classes" => new MutualInfoFeatureSelectionLearner("Label", features, 6),
            "mutual-numbers" => new MutualInfoFeatureSelectionLearner("Amount", features, 6),
            _ => new IsolationForestLearner("Amount", new() { Seed = 3, ExpectedShare = 0.07, NumberOfTrees = 10 })
        };
        return learner.Fit(input).Parameters switch
        {
            MissingValueParameters p => [Bits(p.Replacement)],
            BinParameters p => [.. p.Edges.SelectMany(e => e).Select(Bits)],
            MutualInfoParameters p => [.. p.FeatureScores.SelectMany(s => BitConverter.GetBytes(s.Value)).Select(b => (int)b)],
            IsolationForestParameters p => [.. BitConverter.GetBytes(p.Threshold).Select(b => (int)b)],
            _ => throw new InvalidOperationException()
        };
    }

    [Theory]
    [InlineData("median")]
    [InlineData("median-zeros")]
    [InlineData("mode")]
    [InlineData("mode-zeros")]
    [InlineData("bin")]
    [InlineData("mutual-classes")]
    [InlineData("mutual-numbers")]
    [InlineData("isolation-share")]
    public void AFit_OnRowsThatDoNotFit_LearnsTheSame(string name)
    {
        var held = Fit(name, Table(65_536));
        foreach (int batch in new[] { 65_536, 997 })
        {
            foreach (var limits in new PassLimits[] { new() { HeldBytes = 0 }, new() { HeldBytes = 100_000, WorkBytes = 30_000 } })
            {
                PassLimits.Current = limits;
                Assert.Equal(held, Fit(name, Table(batch)));
                Assert.Equal(held, OneThread(() => Fit(name, Table(batch))));
            }
            PassLimits.Current = new();
            Assert.Equal(held, OneThread(() => Fit(name, Table(batch))));
        }
    }

    [Fact]
    public void Parameters_SayHowManyRowsAndPassesWereUsed()
    {
        var learner = new MissingValueReplaceLearner("Amount", ReplacementStrategy.Median);
        var held = (MissingValueParameters)learner.Fit(new LearnerInput(Table(65_536))).Parameters;
        PassLimits.Current = new() { HeldBytes = 0 };
        var counted = (MissingValueParameters)learner.Fit(new LearnerInput(Table(65_536))).Parameters;
        Assert.Equal((Rows, 1, Rows, 2), ((int)held.Rows, held.Passes, (int)counted.Rows, counted.Passes));
    }

    /// <param name="step">Values are rounded to a multiple of it, so that many rows are equally near.</param>
    private static IDataHandle Points(int rows, int width, int seed, float step, int batch)
    {
        var random = new Random(seed);
        var centres = Enumerable.Range(0, 5).Select(_ => Enumerable.Range(0, width).Select(_ => (float)(random.NextDouble() * 20)).ToArray()).ToArray();
        var values = new float[rows * width];
        for (int i = 0; i < rows; i++)
        {
            var centre = centres[random.Next(centres.Length)];
            bool stray = random.Next(20) == 0;
            for (int f = 0; f < width; f++)
            {
                double value = stray ? random.NextDouble() * 20 : centre[f] + Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()) * 0.7;
                if (step > 0)
                    value = Math.Round(value / step) * step;
                values[i * width + f] = value == 0 && random.Next(2) == 0 ? -0f : (float)value;
            }
        }
        return Core.Table.From(("Features", ColumnData.From<float>(values, DataType.Vector(DataType.Float32, width))))
            .ToTable(new() { BatchRows = batch });
    }

    private static (int[] Labels, int[] Cores, int[] Clusters, int Count, int Noise) Dbscan(IDataHandle data, double radius, int neighbors)
    {
        using var found = new DbscanLearner(radius, options: new() { MinimumNeighbors = neighbors }).Cluster(data);
        var model = (DbscanParameters)found.Model.Parameters;
        var labels = new List<int>();
        foreach (var batch in found.Labels.Batches())
            using (batch)
                foreach (uint label in batch["PredictedLabel"].Column<uint>().Values)
                    labels.Add((int)label);
        // The labels are what the model says of the training rows.
        Assert.Equal(labels, found.Model.Transform.Apply(data).ReadSingles("PredictedLabel", MissingNumbers.NaN).Select(v => (int)v));
        Assert.Equal((found.ClusterCount, found.NoiseRowCount, found.CoreCount), (model.ClusterCount, model.NoiseRowCount, model.CoreClusters.Length));
        return ([.. labels], [.. model.CorePoints.ToArray().Select(Bits)], [.. model.CoreClusters.ToArray().Select(c => (int)c)],
            found.ClusterCount, found.NoiseRowCount);
    }

    [Theory]
    [InlineData(1, 0f, 0.01, 5)]
    [InlineData(2, 0f, 0.3, 5)]
    [InlineData(2, 0.5f, 0.5, 4)]          // lattice: many equal rows, ties and distances that are just the radius
    [InlineData(2, 0.5f, 1, 12)]
    [InlineData(3, 0f, 0.6, 1)]
    [InlineData(8, 0f, 2, 6)]
    [InlineData(40, 0f, 6, 5)]
    [InlineData(200, 0f, 14, 5)]
    [InlineData(2, 100f, 1, 5)]            // very few different rows
    [InlineData(2, 0f, 100, 5)]            // one cluster
    [InlineData(2, 0f, 1e-6, 3)]           // all noise
    public void Dbscan_OnRowsThatDoNotFit_FindsTheSame(int width, float step, double radius, int neighbors)
    {
        var held = Dbscan(Points(3_000, width, 11, step, 4_096), radius, neighbors);
        foreach (var (bytes, batch) in new[] { (0L, 4_096), (0L, 101), (300_000L, 333) })
        {
            PassLimits.Current = new() { HeldBytes = bytes };
            var data = Points(3_000, width, 11, step, batch);
            foreach (var found in new[] { Dbscan(data, radius, neighbors), OneThread(() => Dbscan(data, radius, neighbors)) })
            {
                Assert.Equal(held.Labels, found.Labels);
                Assert.Equal(held.Cores, found.Cores);
                Assert.Equal(held.Clusters, found.Clusters);
                Assert.Equal((held.Count, held.Noise), (found.Count, found.Noise));
            }
        }
    }

    [Theory]
    [InlineData(1, 0f, 5)]
    [InlineData(3, 0.5f, 40)]
    [InlineData(50, 0f, 2)]
    [InlineData(2, 100f, 100)]
    public void NeighborDistances_OnRowsThatDoNotFit_AreTheSame(int width, float step, int neighbors)
    {
        var held = Points(3_000, width, 3, step, 4_096).NeighborDistances(minimumNeighbors: neighbors);
        PassLimits.Current = new() { HeldBytes = 0 };
        Assert.Equal(held, Points(3_000, width, 3, step, 101).NeighborDistances(minimumNeighbors: neighbors));
    }

    [Fact]
    public void Dbscan_WhoseCorePointsDoNotFit_StillLabelsTheRows()
    {
        var data = Points(3_000, 3, 11, 0, 4_096);
        var held = Dbscan(data, 0.8, 5);
        PassLimits.Current = new() { HeldBytes = 0, WorkBytes = 1_000 };
        var learner = new DbscanLearner(0.8);
        using var found = learner.Cluster(data);
        Assert.Equal((held.Count, held.Noise), (found.ClusterCount, found.NoiseRowCount));
        Assert.Equal(held.Labels, found.Labels.ReadSingles("PredictedLabel", MissingNumbers.NaN).Select(v => (int)v));
        Assert.Contains("DbscanLearner.Cluster", Assert.Throws<MemoryBudgetException>(() => found.Model).Message);
        Assert.Throws<MemoryBudgetException>(() => learner.Fit(new LearnerInput(data)));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void Dbscan_RefusesTheSameRows_WhetherTheyFitOrNot(float bad)
    {
        var values = Enumerable.Range(0, 2_000).Select(i => (float)i).ToArray();
        values[1_501] = bad;
        var data = Core.Table.From(("Features", ColumnData.From<float>(values)));
        string Error() => Assert.ThrowsAny<Exception>(() => new DbscanLearner(1).Fit(new LearnerInput(data))).Message;
        var held = Error();
        PassLimits.Current = new() { HeldBytes = 0 };
        Assert.Equal(held, Error());
    }
}
