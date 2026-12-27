namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using Xunit.Abstractions;

public class CompareTests(ITestOutputHelper output)
{
    // ── Made-up models ──

    /// <summary>A model whose predictions are columns that the test data already has, under other names.</summary>
    private sealed class Model(params (string From, string To)[] columns) : IModel, ITransform
    {
        public ITransform Transform => this;
        public ILearnedParameters Parameters => null!;
        public ModelContract? Contract => null;
        public TransformProperties Properties => new() { PreservesRowCount = true };
        public ISchema GetOutputSchema(ISchema inputSchema) => throw new NotSupportedException();

        public IDataHandle Apply(IDataHandle input)
        {
            var all = input.Materialize();
            var result = input.Schema.Columns
                .Where(c => columns.All(x => x.To != c.Name))
                .Select(c => (c.Name, Column(all, c.Name)))
                .Concat(columns.Select(x => (x.To, Column(all, x.From))))
                .ToArray();
            return InMemoryDataHandle.FromColumns(result);
        }

        private static Array Column(IDataHandle rows, string name)
        {
            var values = new List<object>();
            using var cursor = rows.GetCursor([name]);
            while (cursor.MoveNext())
                values.Add(cursor.Current.GetValue<object>(name));
            var array = Array.CreateInstance(rows.Schema.FindByName(name)!.Type.ClrType, values.Count);
            for (int i = 0; i < values.Count; i++)
                array.SetValue(values[i], i);
            return array;
        }
    }

    private static readonly Model BinaryA = new(("ScoreA", "Score"), ("ProbabilityA", "Probability"), ("PredictedA", "PredictedLabel"));
    private static readonly Model BinaryB = new(("ScoreB", "Score"), ("ProbabilityB", "Probability"), ("PredictedB", "PredictedLabel"));
    private static readonly Model NumberA = new(("ScoreA", "Score"));
    private static readonly Model NumberB = new(("ScoreB", "Score"));

    private static double Normal(Random random)
        => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(Math.Tau * random.NextDouble());

    private static IDataHandle Binary(int rows, int seed, int groups = 20)
    {
        var random = new Random(seed);
        var label = new bool[rows];
        double[] a = new double[rows], b = new double[rows];
        for (int i = 0; i < rows; i++)
        {
            label[i] = random.Next(3) == 0;
            // Rounded, so that many rows have the same score.
            a[i] = Math.Round((label[i] ? 0.7 : 0) + Normal(random), 1);
            b[i] = Math.Round((label[i] ? 1.1 : 0) + Normal(random), 1);
        }
        static double Probability(double score) => 1 / (1 + Math.Exp(-score));
        return InMemoryDataHandle.FromColumns(
            ("Label", label),
            ("Customer", Enumerable.Range(0, rows).Select(i => i % groups).ToArray()),
            ("ScoreA", a), ("ProbabilityA", a.Select(Probability).ToArray()), ("PredictedA", a.Select(s => s > 0.5).ToArray()),
            ("ScoreB", b), ("ProbabilityB", b.Select(Probability).ToArray()), ("PredictedB", b.Select(s => s > 0.5).ToArray()));
    }

    private static IDataHandle Numbers(int rows, int seed)
    {
        var random = new Random(seed);
        double[] y = new double[rows], a = new double[rows], b = new double[rows];
        for (int i = 0; i < rows; i++)
        {
            y[i] = random.Next(5);
            a[i] = y[i] + Normal(random);
            b[i] = y[i] + 0.7 * Normal(random);
        }
        return InMemoryDataHandle.FromColumns(("Label", y), ("ScoreA", a), ("ScoreB", b));
    }

    private static IDataHandle Classes(int rows, int seed)
    {
        var random = new Random(seed);
        int[] y = new int[rows], a = new int[rows], b = new int[rows];
        float[][] pa = new float[rows][], pb = new float[rows][];
        for (int i = 0; i < rows; i++)
        {
            y[i] = random.Next(10) == 0 ? 7 : random.Next(3); // one class is rare
            a[i] = random.Next(3) == 0 ? random.Next(4) : y[i];
            b[i] = random.Next(4) == 0 ? random.Next(4) : y[i];
            pa[i] = [random.NextSingle(), random.NextSingle(), random.NextSingle()];
            pb[i] = [random.NextSingle(), random.NextSingle(), random.NextSingle()];
        }
        return InMemoryDataHandle.FromColumns(("Label", y), ("GuessA", a), ("GuessB", b), ("ScoresA", pa), ("ScoresB", pb));
    }

    private static readonly Model ClassA = new(("GuessA", "PredictedLabel"), ("ScoresA", "Score"));
    private static readonly Model ClassB = new(("GuessB", "PredictedLabel"), ("ScoresB", "Score"));

    /// <summary>Searches of 1 to 8 results, with the searches' rows mixed.</summary>
    private static IDataHandle Searches(int searches, int seed)
    {
        var random = new Random(seed);
        var rows = Enumerable.Range(0, searches)
            .SelectMany(q => Enumerable.Range(0, random.Next(1, 9)).Select(_ => q))
            .OrderBy(_ => random.Next()).ToArray();
        var label = rows.Select(_ => (double)random.Next(3)).ToArray();
        return InMemoryDataHandle.FromColumns(
            ("Label", label), ("GroupId", rows), ("Customer", rows.Select(q => q / 3).ToArray()),
            ("ScoreA", label.Select(l => l + 2 * Normal(random)).ToArray()),
            ("ScoreB", label.Select(l => l + Normal(random)).ToArray()));
    }

    // ── The redraws compute what the transforms compute ──

    public static TheoryData<string> BinaryNames => ["AUC", "Accuracy", "F1Score", "Precision", "Recall", "LogLoss",
        "LogLossReduction", "PositivePrecision", "PositiveRecall", "NegativePrecision", "NegativeRecall"];

    private static void SameAsTransform(ITransform metrics, string metric, IDataHandle predictions, string? searches = null)
    {
        var redrawn = ((IRedrawable)metrics).Prepare(predictions, metric);
        var random = new Random(3);
        for (int trial = 0; trial < 20; trial++)
        {
            var counts = new int[redrawn.Rows];
            if (searches is null)
                for (int i = 0; i < counts.Length; i++)
                    counts[random.Next(counts.Length)]++;
            else
            {
                var ids = Read<int>(predictions, searches);
                var of = ids.Distinct().ToDictionary(id => id, _ => trial == 0 ? 1 : random.Next(3));
                counts = [.. ids.Select(id => of[id])];
            }
            if (trial == 0)
                Array.Fill(counts, 1);

            // The rows that the counts say, one after another, a copy of a search under a name of its own.
            var columns = predictions.Schema.Columns.Select(c =>
            {
                var all = Read<object>(predictions, c.Name);
                var taken = new List<object>();
                for (int copy = 0; copy < counts.Max(); copy++)
                    for (int row = 0; row < counts.Length; row++)
                        if (copy < counts[row])
                            taken.Add(c.Name == searches ? (int)all[row] + copy * 1_000_000 : all[row]);
                var array = Array.CreateInstance(c.Type.ClrType, taken.Count);
                for (int i = 0; i < taken.Count; i++)
                    array.SetValue(taken[i], i);
                return (c.Name, array);
            }).ToArray();
            var expected = MetricHelpers.ReadMetric(metrics.Apply(InMemoryDataHandle.FromColumns(columns)), metric);

            Assert.Equal(expected, redrawn.Compute(counts), 1e-9);
        }
    }

    private static T[] Read<T>(IDataHandle rows, string column)
    {
        var values = new List<T>();
        using var cursor = rows.GetCursor([column]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(column));
        return [.. values];
    }

    [Theory]
    [MemberData(nameof(BinaryNames))]
    public void RedrawnBinaryMetricsAreThoseOfTheTransform(string metric)
        => SameAsTransform(ITransform.BinaryClassificationMetrics(), metric, BinaryA.Apply(Binary(300, 1)));

    [Fact]
    public void AScoreThatIsNaNCountsInNoPair()
    {
        var data = InMemoryDataHandle.FromColumns(
            ("Label", new[] { true, false, true, false, true }),
            ("Score", new[] { double.NaN, 1, 2, 2, 3 }),
            ("Probability", new[] { .5, .5, .5, .5, .5 }),
            ("PredictedLabel", new[] { true, false, true, false, true }));
        SameAsTransform(ITransform.BinaryClassificationMetrics(), "AUC", data);
    }

    [Theory]
    [InlineData("MAE"), InlineData("MSE"), InlineData("RMSE"), InlineData("RSquared"), InlineData("AdjustedRSquared")]
    public void RedrawnRegressionMetricsAreThoseOfTheTransform(string metric)
        => SameAsTransform(ITransform.RegressionMetrics(featureCount: 4), metric, NumberA.Apply(Numbers(200, 2)));

    [Theory]
    [InlineData("MicroAccuracy"), InlineData("MacroAccuracy"), InlineData("LogLoss"), InlineData("LogLossReduction")]
    public void RedrawnMulticlassMetricsAreThoseOfTheTransform(string metric)
        => SameAsTransform(ITransform.MulticlassMetrics(), metric, ClassA.Apply(Classes(100, 4)));

    [Theory]
    [InlineData("NDCG@1"), InlineData("NDCG@5"), InlineData("DCG@3")]
    public void RedrawnRankingMetricsAreThoseOfTheTransform(string metric)
        => SameAsTransform(ITransform.RankingMetrics(), metric, NumberA.Apply(Searches(60, 5)), "GroupId");

    // ── Comparing ──

    [Fact]
    public void TheValuesAreThoseOfTheTransformAndTheSignIsBMinusA()
    {
        var data = Binary(2000, 6);
        var metrics = ITransform.BinaryClassificationMetrics();
        var result = Compare.Models(data, BinaryA, BinaryB, metrics, "AUC", seed: 1);

        Assert.Equal(metrics.Apply(BinaryA.Apply(data)).BinaryValue("AUC"), result.ValueA);
        Assert.Equal(metrics.Apply(BinaryB.Apply(data)).BinaryValue("AUC"), result.ValueB);
        Assert.Equal(result.ValueB - result.ValueA, result.Difference);
        Assert.True(0 < result.Low && result.Low < result.Difference && result.Difference < result.High);
        Assert.Equal((1000, 0, 1), (result.Redraws, result.UndefinedRedraws, result.Seed));
    }

    [Fact]
    public void EqualModelsDifferByNothing()
    {
        var binary = Binary(200, 7);
        var searches = Searches(40, 7);
        ModelComparison[] results =
        [
            Compare.Models(binary, BinaryA, BinaryA, ITransform.BinaryClassificationMetrics(), "AUC", seed: 1),
            Compare.Models(binary, BinaryA, BinaryA, ITransform.BinaryClassificationMetrics(), "LogLoss", SplitBy.Group("Customer"), seed: 1),
            Compare.Models(binary, BinaryA, BinaryA, new Own(), "Share", seed: 1, redraws: 100),
            Compare.Models(searches, NumberA, NumberA, ITransform.RankingMetrics(), "NDCG@3", seed: 1)
        ];
        Assert.All(results, r => Assert.Equal((0d, 0d, 0d), (r.Difference, r.Low, r.High)));
    }

    [Fact]
    public void ASeedGivesTheSameResultOnAnyNumberOfThreads()
    {
        var data = Binary(3000, 8);
        ModelComparison Run(int threads, int? seed, SplitBy? by = null) => Compare.Models(
            data, BinaryA, BinaryB, ITransform.BinaryClassificationMetrics(), "AUC", by, seed, 500, threads, default);

        foreach (var by in new[] { null, SplitBy.Group("Customer"), SplitBy.Label("Label") })
        {
            var one = Run(1, 5, by);
            Assert.Equal(one, Run(2, 5, by));
            Assert.Equal(one, Run(-1, 5, by));
            Assert.NotEqual(one.Low, Run(-1, 6, by).Low);
        }

        var unseeded = Run(-1, null);
        Assert.Equal(unseeded, Run(1, unseeded.Seed));
    }

    /// <summary>A metric that the library does not know: the share of rows that the model says yes to.</summary>
    private sealed class Own : ITransform
    {
        public TransformProperties Properties => new() { PreservesRowCount = false };
        public ISchema GetOutputSchema(ISchema inputSchema) => new SchemaBuilder().AddColumn<double>("Share").Build();

        public IDataHandle Apply(IDataHandle input)
            => InMemoryDataHandle.FromColumns(("Share", new[] { Read<bool>(input, "PredictedLabel").Average(p => p ? 1.0 : 0) }));
    }

    [Fact]
    public void AMetricOfYourOwnIsGivenTheDrawnRows()
    {
        var data = Binary(200, 9);
        var own = Compare.Models(data, BinaryA, BinaryB, new Own(), "Share", seed: 2);

        // The share of yes is the accuracy when every label is yes, so both ways must give the same interval.
        var same = InMemoryDataHandle.FromColumns(
            ("Label", Enumerable.Repeat(true, 200).ToArray()),
            ("ScoreA", Read<double>(data, "ScoreA")), ("ProbabilityA", Read<double>(data, "ProbabilityA")),
            ("PredictedA", Read<bool>(data, "PredictedA")),
            ("ScoreB", Read<double>(data, "ScoreB")), ("ProbabilityB", Read<double>(data, "ProbabilityB")),
            ("PredictedB", Read<bool>(data, "PredictedB")));
        var built = Compare.Models(same, BinaryA, BinaryB, ITransform.BinaryClassificationMetrics(), "Accuracy", seed: 2);

        Assert.Equal(built.Difference, own.Difference, 1e-12);
        Assert.Equal(built.Low, own.Low, 1e-12);
        Assert.Equal(built.High, own.High, 1e-12);
    }

    // ── Groups and labels ──

    [Fact]
    public void RankingDrawsWholeSearchesWithoutBeingTold()
    {
        var data = Searches(80, 10);
        var metrics = ITransform.RankingMetrics();
        var told = Compare.Models(data, NumberA, NumberB, metrics, "NDCG@5", SplitBy.Group("GroupId"), seed: 1);
        Assert.Equal(told, Compare.Models(data, NumberA, NumberB, metrics, "NDCG@5", seed: 1));
        Assert.True(told.Difference > 0);
        Compare.Models(data, NumberA, NumberB, metrics, "NDCG@5", SplitBy.Group("Customer"), seed: 1);
    }

    [Fact]
    public void RankingRefusesToDrawTheRowsOfASearchApart()
    {
        var data = Searches(80, 11);
        var metrics = ITransform.RankingMetrics();
        var apart = Assert.Throws<ArgumentException>(
            () => Compare.Models(data, NumberA, NumberB, metrics, "NDCG@5", SplitBy.Group("ScoreA")));
        Assert.Contains("GroupId", apart.Message);
        Assert.Throws<ArgumentException>(
            () => Compare.Models(data, NumberA, NumberB, metrics, "NDCG@5", SplitBy.Label("Label")));
    }

    [Fact]
    public void WholeGroupsMakeTheIntervalWiderWhenRowsOfAGroupAreAlike()
    {
        var data = Grouped(20, 50, 12);
        ModelComparison Run(SplitBy? by) => Compare.Models(data, NumberA, NumberB, ITransform.RegressionMetrics(), "MSE", by, seed: 1);
        var rows = Run(null);
        var groups = Run(SplitBy.Group("Customer"));
        Assert.True(groups.High - groups.Low > 1.25 * (rows.High - rows.Low));
    }

    /// <summary>The errors of B have a spread of their own for each customer. The true difference of MSE is -0.5.</summary>
    private static IDataHandle Grouped(int groups, int each, int seed)
    {
        var random = new Random(seed);
        int rows = groups * each;
        double[] a = new double[rows], b = new double[rows];
        double shift = 0;
        for (int i = 0; i < rows; i++)
        {
            if (i % each == 0)
                shift = 0.5 * Normal(random);
            a[i] = Normal(random);
            // MSE of B is 0.25 of the shift plus 0.25 of its own, against 1 for A.
            b[i] = shift + 0.5 * Normal(random);
        }
        return InMemoryDataHandle.FromColumns(
            ("Label", new double[rows]), ("Customer", Enumerable.Range(0, rows).Select(i => i / each).ToArray()),
            ("ScoreA", a), ("ScoreB", b));
    }

    // ── What is not defined ──

    private static IDataHandle FewYes(int yes, int rows = 100)
    {
        var data = Binary(rows, 13);
        var label = Enumerable.Range(0, rows).Select(i => i < yes).ToArray();
        return InMemoryDataHandle.FromColumns(
            [("Label", label), .. data.Schema.Columns.Where(c => c.Name != "Label" && c.Name != "Customer")
                .Select(c => (c.Name, c.Type.ClrType == typeof(bool) ? (Array)Read<bool>(data, c.Name) : Read<double>(data, c.Name)))]);
    }

    [Fact]
    public void RedrawsOfOneAnswerAreLeftOutAndCounted()
    {
        // No yes is drawn with a chance of 0.96^100, about 17 in 1,000.
        var result = Compare.Models(FewYes(4), BinaryA, BinaryB, ITransform.BinaryClassificationMetrics(), "AUC", seed: 1);
        Assert.InRange(result.UndefinedRedraws, 1, 40);
        Assert.False(double.IsNaN(result.Low) || double.IsNaN(result.High));

        var byLabel = Compare.Models(
            FewYes(4), BinaryA, BinaryB, ITransform.BinaryClassificationMetrics(), "AUC", SplitBy.Label("Label"), seed: 1);
        Assert.Equal(0, byLabel.UndefinedRedraws);
    }

    [Fact]
    public void TooManyRedrawsOfOneAnswerOrOnlyOneAnswerIsAnError()
    {
        var metrics = ITransform.BinaryClassificationMetrics();
        var often = Assert.Throws<InvalidOperationException>(
            () => Compare.Models(FewYes(1), BinaryA, BinaryB, metrics, "AUC", seed: 1));
        Assert.Contains("redraws", often.Message);
        var never = Assert.Throws<InvalidOperationException>(
            () => Compare.Models(FewYes(0), BinaryA, BinaryB, metrics, "AUC"));
        Assert.Contains("not defined", never.Message);
    }

    [Fact]
    public void AModelWithoutAProbabilityCanBeComparedByOtherColumns()
    {
        var data = Binary(200, 14);
        var bare = new Model(("ScoreB", "Score"), ("PredictedB", "PredictedLabel"));
        Assert.Throws<InvalidOperationException>(
            () => Compare.Models(data, BinaryA, bare, ITransform.BinaryClassificationMetrics(), "AUC"));
        var without = ITransform.BinaryClassificationMetrics(probabilityColumn: null);
        Assert.True(Compare.Models(data, BinaryA, bare, without, "AUC", seed: 1).Difference > 0);
        Assert.Throws<InvalidOperationException>(() => Compare.Models(data, BinaryA, bare, without, "LogLoss"));
    }

    [Fact]
    public void Refusals()
    {
        var data = Binary(50, 15, groups: 1);
        var metrics = ITransform.BinaryClassificationMetrics();
        var unknown = Assert.Throws<ArgumentException>(() => Compare.Models(data, BinaryA, BinaryB, metrics, "Auc"));
        Assert.Contains("AUC", unknown.Message);
        Assert.Throws<ArgumentException>(
            () => Compare.Models(data, BinaryA, BinaryB, metrics, "AUC", SplitBy.Time("Customer")));
        Assert.Throws<InvalidOperationException>(
            () => Compare.Models(data, BinaryA, BinaryB, metrics, "AUC", SplitBy.Group("Customer")));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => Compare.Models(data, BinaryA, BinaryB, metrics, "AUC", redraws: 10));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(
            () => Compare.Models(data, BinaryA, BinaryB, metrics, "AUC", ct: cancelled.Token));
    }

    // ── How often the interval holds the true difference ──

    private double Coverage(string name, double truth, Func<int, ModelComparison> compare, int sets = 1000)
    {
        int held = Enumerable.Range(0, sets).Count(seed =>
        {
            var result = compare(seed);
            return result.Low <= truth && truth <= result.High;
        });
        double coverage = (double)held / sets;
        output.WriteLine($"{name}: {coverage:P1}");
        return coverage;
    }

    [Fact]
    public void TheIntervalHoldsAKnownDifferenceOfMseAbout95TimesIn100()
    {
        // MSE of A is 1 and of B is 0.49.
        var coverage = Coverage("MSE, 500 rows", -0.51, seed => Compare.Models(
            Numbers(500, seed), NumberA, NumberB, ITransform.RegressionMetrics(), "MSE", seed: seed));
        Assert.InRange(coverage, 0.92, 0.97);
    }

    [Fact]
    public void TheIntervalHoldsAKnownDifferenceOfAucAbout95TimesIn100()
    {
        // Scores of yes rows are higher by d, and of the same spread, so AUC is Phi(d / sqrt 2): for d of 0.7 and 1.1,
        // rounding to a tenth aside (which moves AUC by less than 0.001 for both alike).
        const double truth = 0.781662 - 0.689691;
        var coverage = Coverage("AUC, 600 rows", truth, seed => Compare.Models(
            Binary(600, seed), BinaryA, BinaryB, ITransform.BinaryClassificationMetrics(), "AUC", seed: seed));
        Assert.InRange(coverage, 0.92, 0.97);
    }

    [Fact]
    public void WithGroupsTheIntervalNeedsTheGroupsToHold()
    {
        ModelComparison Run(int seed, SplitBy? by) => Compare.Models(
            Grouped(50, 20, seed), NumberA, NumberB, ITransform.RegressionMetrics(), "MSE", by, seed);

        var groups = Coverage("MSE, 50 groups", -0.5, seed => Run(seed, SplitBy.Group("Customer")));
        var rows = Coverage("MSE, rows of the same 50 groups", -0.5, seed => Run(seed, null));
        Assert.InRange(groups, 0.91, 0.97);
        Assert.True(rows < 0.89);
    }
}

file static class Values
{
    public static double BinaryValue(this IDataHandle metrics, string name) => MetricHelpers.ReadMetric(metrics, name);
}
