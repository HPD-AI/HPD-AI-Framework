namespace HPD.ML.AnomalyDetection.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class IsolationForestLearnerTests
{
    private static readonly IDataHandle Cloud = TestHelper.Table(TestHelper.Cloud(1000, 3, seed: 1));

    [Fact]
    public void AFarRow_IsOdd_AndAUsualOneIsNot()
    {
        var model = ILearner.IsolationForest(options: new() { Seed = 1 }).Fit(new LearnerInput(Cloud));
        var test = TestHelper.Table([0, 0, 0], [6, -6, 6], [0, 0, 9]);
        var scores = model.Scores(test);

        Assert.Equal([false, true, true], model.Odd(test));
        Assert.True(scores[0] < 0.45 && scores[1] > 0.7 && scores[2] > 0.5, string.Join(", ", scores));
    }

    [Fact]
    public void Defaults_AreThoseOfThePaper()
    {
        var forest = Cloud.Fit().Forest();
        Assert.Equal((100, 256, 3, 0.5), (forest.Trees.Count, forest.RowsPerTree, forest.FeatureCount, forest.Threshold));
    }

    [Fact]
    public void TheOutputSchema_IsKnownBeforeFitting()
    {
        var learner = new IsolationForestLearner();
        var output = learner.Fit(new LearnerInput(Cloud)).Transform.Apply(Cloud);

        foreach (var schema in new[] { learner.GetOutputSchema(Cloud.Schema), output.Schema, output.Materialize().Schema })
            Assert.Equal([("Features", typeof(float[])), ("Score", typeof(float)), ("PredictedLabel", typeof(bool))],
                schema.Columns.Select(c => (c.Name, c.Type.ClrType)));
    }

    // ── The threshold ─────────────────────────────────────────

    [Theory]
    [InlineData(0.001, 1)]
    [InlineData(0.01, 10)]
    [InlineData(0.1, 100)]
    [InlineData(0.5, 500)]
    public void ExpectedShare_MakesThatShareOfTheTrainingRowsOdd(double share, int odd)
    {
        var model = Cloud.Fit(new() { ExpectedShare = share, Seed = 1, NumberOfTrees = 300 });
        var scores = model.Scores(Cloud);
        double threshold = model.Forest().Threshold;

        // Equal scores are possible, and are either all odd or none.
        int ties = scores.Count(s => s == scores.OrderDescending().ElementAt(odd)) - 1;
        Assert.InRange(model.Odd(Cloud).Count(o => o), odd - ties, odd);
        Assert.Equal(scores.Select(s => s > threshold), model.Odd(Cloud));
    }

    /// <summary>numpy.percentile([0.1, 0.2, 0.3, 0.4, 0.9], 100 * (1 - share)), as in scikit-learn.</summary>
    [Theory]
    [InlineData(0.1, 0.7)]
    [InlineData(0.2, 0.5)]
    [InlineData(0.25, 0.4)]
    [InlineData(0.5, 0.3)]
    public void ThresholdFor_IsThePercentileOfNumpy(double share, double expected)
        => Assert.Equal(expected, IsolationForestLearner.ThresholdFor(share, [0.9f, 0.1f, 0.4f, 0.2f, 0.3f]), 1e-7);

    [Fact]
    public void Threshold_IsUsedAsItIs()
    {
        Assert.All(Cloud.Fit(new() { Threshold = 0 }).Odd(Cloud), Assert.True);
        Assert.All(Cloud.Fit(new() { Threshold = 1 }).Odd(Cloud), Assert.False);
    }

    // ── Seeds ─────────────────────────────────────────────────

    /// <summary>The trees are the same as when one thread grows them one after another, so the cores do not matter.</summary>
    [Fact]
    public void TheSameSeed_GivesTheSameTrees_InAnyOrderOfWork()
    {
        var vectors = TestHelper.Cloud(1000, 3, seed: 1);
        var random = new Random(7);
        var seeds = Enumerable.Range(0, 50).Select(_ => random.Next()).ToArray();
        var alone = Array.ConvertAll(seeds, seed => IsolationTreeGrower.Grow(new(vectors, "X"), 256, new Random(seed)));

        for (int again = 0; again < 3; again++)
        {
            var trees = TestHelper.Table(vectors).Fit(new() { NumberOfTrees = 50, Seed = 7 }).Forest().Trees;
            for (int i = 0; i < alone.Length; i++)
                TestHelper.AssertSame(alone[i], trees[i]);
        }
    }

    [Fact]
    public void SeedsNextToEachOther_ShareNoTree()
    {
        static IEnumerable<string> Trees(int seed) => Cloud.Fit(new() { Seed = seed }).Forest().Trees.Select(t => string.Join(" ", t.Thresholds.ToArray()));
        Assert.Empty(Trees(1).Intersect(Trees(2)));
    }

    // ── Unusual tables ────────────────────────────────────────

    /// <summary>It can never split a row, and must not end a tree early either.</summary>
    [Fact]
    public void AConstantColumn_IsNotUsed()
    {
        var rows = TestHelper.Cloud(500, 2, seed: 3);
        var data = TestHelper.Table([.. rows.Select(r => new[] { 1f, r[0], 1f, 1f, r[1], 1f, 1f, 1f })]);
        var model = data.Fit(new() { Seed = 1 });

        Assert.All(model.Forest().Trees, tree =>
        {
            Assert.Equal(8, tree.Height);
            for (int i = 0; i < tree.LeftChildren.Length; i++)
                Assert.True(tree.LeftChildren[i] == 0 || tree.SplitFeatures[i] is 1 or 4);
        });
        Assert.Equal(model.Scores(TestHelper.Table([1, 0, 1, 1, 0, 1, 1, 1])), model.Scores(TestHelper.Table([9, 0, 1, 1, 0, 1, 1, 1])));
    }

    /// <summary>Nothing tells such rows apart, so every score is 0.5 and no row is odd.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(300)]
    public void EqualRows_AreNotOdd(int count)
    {
        var data = TestHelper.Table([.. Enumerable.Repeat(new[] { 3f, 4f }, count)]);
        foreach (var model in new[] { data.Fit(), data.Fit(new() { ExpectedShare = 0.1 }) })
        {
            Assert.All(model.Scores(data), score => Assert.Equal(0.5f, score));
            Assert.All(model.Odd(data), Assert.False);
            Assert.Equal(0.5f, model.Scores(TestHelper.Table([100, 100])).Single());
        }
    }

    [Fact]
    public void FewerRowsThanASample_AreAllUsed()
    {
        var model = TestHelper.Table([1], [2], [3], [4], [100]).Fit(new() { Seed = 1 });
        Assert.Equal(5, model.Forest().RowsPerTree);
        Assert.Equal([false, false, false, false, true], model.Odd(TestHelper.Table([1], [2], [3], [4], [100])));
    }

    /// <summary>Rows that are often the same end together, and are the least odd ones.</summary>
    [Fact]
    public void DuplicateRows_AreNotOdd()
    {
        var data = TestHelper.Table([.. Enumerable.Range(0, 200).Select(i => new[] { i < 190 ? 1f : i })]);
        var scores = data.Fit(new() { Seed = 1 }).Scores(data);
        Assert.Single(scores.Take(190).Distinct());
        Assert.True(scores[0] < 0.5 && scores.Skip(190).Min() > 0.6, $"{scores[0]}, {scores.Skip(190).Min()}");
    }

    [Theory]
    [InlineData("float")]
    [InlineData("double")]
    [InlineData("int")]
    public void AColumnWithOneNumber_IsAsGoodAsAVector(string type)
    {
        var numbers = Enumerable.Range(0, 400).Select(i => i == 77 ? 5000 : i * 37 % 400).ToArray();
        var options = new IsolationForestOptions { Seed = 1 };
        var asVector = TestHelper.Table(Array.ConvertAll(numbers, n => new float[] { n }));
        var asNumber = TestHelper.Data(("X", type switch
        {
            "float" => Array.ConvertAll(numbers, n => (float)n),
            "double" => Array.ConvertAll(numbers, n => (double)n),
            _ => numbers
        }));

        var scores = asNumber.Fit(options, "X").Scores(asNumber);
        Assert.Equal(asVector.Fit(options).Scores(asVector), scores);
        Assert.Equal(77, Array.IndexOf(scores, scores.Max()));
    }

    // ── Errors ────────────────────────────────────────────────

    [Fact]
    public void ImpossibleOptions_AreRefused()
    {
        static string Error(IsolationForestOptions options) => Assert.ThrowsAny<ArgumentException>(() => ILearner.IsolationForest("X", options)).Message;

        Assert.Contains("NumberOfTrees must be at least 1", Error(new() { NumberOfTrees = 0 }));
        Assert.Contains("RowsPerTree must be at least 2", Error(new() { RowsPerTree = 1 }));
        foreach (double share in new[] { 0, -0.1, 0.51, double.NaN })
            Assert.Contains("ExpectedShare must be above 0 and at most 0.5", Error(new() { ExpectedShare = share }));
        foreach (double threshold in new[] { -0.1, 1.1, double.NaN })
            Assert.Contains("Threshold must be between 0 and 1", Error(new() { Threshold = threshold }));
        Assert.Contains("not both", Error(new() { ExpectedShare = 0.1, Threshold = 0.6 }));
    }

    [Fact]
    public void TablesThatCannotBeLearned_AreRefused()
    {
        static string Error(Array column)
            => Assert.Throws<InvalidOperationException>(() => TestHelper.Data(("X", column)).Fit(column: "X")).Message;

        Assert.Contains("no rows to train on: column 'X'", Error(Array.Empty<float[]>()));
        Assert.Contains("no rows to train on: column 'X'", Error(Array.Empty<double>()));
        Assert.Contains("'X' are empty", Error(new float[][] { [], [] }));
        Assert.Contains("row 0 has 2 and row 1 has 1", Error(new float[][] { [1, 2], [1] }));
        Assert.Contains("no value in row 1", Error(new float[]?[] { [1, 2], null }));
        Assert.Contains("no value in row 0", Error(new float[]?[] { null, [1, 2] }));
        foreach (string message in new[] { Error(new float[][] { [1, 2], [1, float.NaN] }), Error(new[] { 1, float.NaN }), Error(new[] { 1, double.NaN }) })
        {
            Assert.StartsWith("Row 1: Column 'X' has a missing value", message);
            Assert.Contains("ReplaceMissing", message);
        }
        Assert.Contains("Row 1: column 'X' holds an infinite value", Error(new float[][] { [1, 2], [1, float.NegativeInfinity] }));
        Assert.Contains("Row 0: column 'X' holds an infinite value", Error(new[] { float.PositiveInfinity, 1 }));

        Assert.Contains("'X'", Assert.Throws<InvalidCastException>(() => TestHelper.Data(("X", new[] { "a" })).Fit(column: "X")).Message);
    }

    [Fact]
    public void RowsThatCannotBeScored_AreRefused()
    {
        var model = Cloud.Fit();
        string Error(float[] row) => Assert.Throws<InvalidOperationException>(() => model.Scores(TestHelper.Table(row))).Message;

        Assert.Contains("trained on 3 features, but 'Features' has 2", Error([1, 2]));
        Assert.Contains("trained on 3 features, but 'Features' has 4", Error([1, 2, 3, 4]));
        Assert.Contains("Column 'Features' has a missing value", Error([1, float.NaN, 3]));
        Assert.Throws<ArgumentException>(() => model.Forest().Score([1, 2]));
    }

    /// <summary>A sensor that says infinity is broken. Its row is as odd as one with the greatest number.</summary>
    [Fact]
    public void AnInfiniteValue_IsScored()
    {
        var scores = Cloud.Fit(new() { Seed = 1 }).Scores(TestHelper.Table([0, float.PositiveInfinity, 0], [0, float.MaxValue, 0], [0, 0, 0]));
        Assert.Equal(scores[1], scores[0]);
        Assert.True(scores[0] > scores[2]);
    }

    // ── Progress, and stopping ────────────────────────────────

    [Theory]
    [InlineData(100, 10)]
    [InlineData(3, 3)]
    [InlineData(25, 9)]
    public void Progress_CountsTheTrees(int trees, int reports)
    {
        var learner = new IsolationForestLearner(options: new() { NumberOfTrees = trees });
        var seen = new Observer();
        learner.Progress.Subscribe(seen);
        learner.Fit(new LearnerInput(Cloud));

        Assert.Equal(reports, seen.Events.Count);
        Assert.Equal(Enumerable.Range(0, reports), seen.Events.Select(e => e.Epoch!.Value));
        Assert.Equal(trees, seen.Events[^1].MetricValue);
        Assert.True(seen.Completed);
    }

    [Fact]
    public async Task FitAsync_GivesTheSameModel_AndStopsWhenCancelled()
    {
        var options = new IsolationForestOptions { Seed = 3, ExpectedShare = 0.05 };
        var learner = new IsolationForestLearner(options: options);
        var model = await learner.FitAsync(new LearnerInput(Cloud));
        Assert.Equal(Cloud.Fit(options).Scores(Cloud), model.Scores(Cloud));

        using var stop = new CancellationTokenSource();
        var seen = new Observer(stop.Cancel);
        learner.Progress.Subscribe(seen);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => learner.FitAsync(new LearnerInput(Cloud), stop.Token));
        Assert.Single(seen.Events);
    }

    private sealed class Observer(Action? then = null) : IObserver<ProgressEvent>
    {
        public List<ProgressEvent> Events { get; } = [];
        public bool Completed { get; private set; }
        public void OnNext(ProgressEvent value) { Events.Add(value); then?.Invoke(); }
        public void OnCompleted() => Completed = true;
        public void OnError(Exception error) { }
    }
}
