namespace HPD.ML.Recommendation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Evaluation;

public class MatrixFactorizationLearnerTests
{
    private static ILearner Learner(MatrixFactorizationOptions? options = null)
        => ILearner.MatrixFactorization("User", "Item", "Stars", options ?? new() { Seed = 1 });

    private static MatrixFactorizationParameters Parameters(IModel model) => (MatrixFactorizationParameters)model.Recommender;

    /// <summary>
    /// The derivative of the loss for each number of each user or item, on standardized ratings and with the numbers that
    /// come out of the model. It is divided by the count of rows.
    /// </summary>
    private static double LargestGradient(
        MatrixFactorizationParameters p, int[] users, int[] items, float[] ratings, double l2, bool forUsers)
    {
        double average = ratings.Average(r => (double)r), spread = Math.Sqrt(ratings.Average(r => Math.Pow(r - average, 2)));
        spread = spread == 0 ? 1 : spread;
        double root = Math.Sqrt(spread);
        int k = p.FactorCount;
        double[] Numbers(ReadOnlySpan<float> factors, ReadOnlySpan<float> biases, int one)
            => [.. factors.Slice(one * k, k).ToArray().Select(f => f / root), biases[one] / spread];

        var own = forUsers ? users : items;
        double largest = 0;
        foreach (var rows in Enumerable.Range(0, ratings.Length).GroupBy(i => own[i]))
        {
            double[] mine = forUsers
                ? Numbers(p.UserFactors, p.UserBiases, p.Users.IndexOf(rows.Key)) : Numbers(p.ItemFactors, p.ItemBiases, p.Items.IndexOf(rows.Key));
            var gradient = Array.ConvertAll(mine, x => l2 * Math.Sqrt(rows.Count()) * x);
            foreach (int row in rows)
            {
                double[] other = forUsers
                    ? Numbers(p.ItemFactors, p.ItemBiases, p.Items.IndexOf(items[row])) : Numbers(p.UserFactors, p.UserBiases, p.Users.IndexOf(users[row]));
                double miss = (ratings[row] - average) / spread - mine[k] - other[k] - Enumerable.Range(0, k).Sum(i => mine[i] * other[i]);
                for (int i = 0; i < k; i++)
                    gradient[i] -= miss * other[i];
                gradient[k] -= miss;
            }
            largest = Math.Max(largest, gradient.Max(Math.Abs) / rows.Count());
        }
        return largest;
    }

    [Fact]
    public void AtTheEnd_NoNumberCanBeBetter()
    {
        var (users, items, ratings) = TestHelper.Planted(40, 25, rank: 2, noise: 0.3, share: 0.6, seed: 1);
        var model = Learner(new() { Factors = 3, L2Regularization = 0.5, Iterations = 1000, ConvergenceTolerance = 0, Seed = 1 })
            .Fit(TestHelper.Table((users, items, ratings)));

        Assert.InRange(LargestGradient(Parameters(model), users, items, ratings, 0.5, forUsers: true), 0, 1e-6);
        Assert.InRange(LargestGradient(Parameters(model), users, items, ratings, 0.5, forUsers: false), 0, 1e-6);
    }

    /// <summary>Items are solved last, so after any round none of their numbers can be better for these users.</summary>
    [Fact]
    public void AwkwardTables_AreSolvedToo()
    {
        for (int seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            int rows = random.Next(1, 60), userCount = random.Next(1, 12), itemCount = random.Next(1, 12);
            double unit = Math.Pow(10, random.Next(-12, 13)), offset = random.Next(3) * unit * 10;
            int[] users = [.. Enumerable.Range(0, rows).Select(_ => random.Next(userCount) * 1000 - 5)];
            int[] items = [.. Enumerable.Range(0, rows).Select(_ => random.Next(itemCount))];
            float[] ratings = [.. Enumerable.Range(0, rows).Select(_ => (float)(offset + unit * (seed % 5) * random.Next(6)))];
            var options = new MatrixFactorizationOptions
            {
                Factors = random.Next(1, 20), L2Regularization = Math.Pow(10, random.Next(-3, 3)), Iterations = random.Next(1, 40), Seed = seed
            };
            var table = TestHelper.Table((users, items, ratings));

            var learner = Learner(options);
            var model = learner.Fit(table);
            double gradient = LargestGradient(Parameters(model), users, items, ratings, options.L2Regularization, forUsers: false);
            Assert.True(gradient < 1e-4 * (1 + options.L2Regularization), $"Seed {seed}: {gradient}");
            Assert.All(model.Scores(table), score => Assert.True(float.IsFinite(score), $"Seed {seed}"));
        }
    }

    [Fact]
    public void ALowRankTable_IsFoundFromAThirdOfIt()
    {
        var all = TestHelper.Planted(300, 100, rank: 3, noise: 0, share: 1, seed: 2);
        var model = Learner(new() { Factors = 5, L2Regularization = 0.01, Iterations = 300, ConvergenceTolerance = 1e-6, Seed = 1 })
            .Fit(TestHelper.Table(all, ..10000));
        var metrics = model.Apply(TestHelper.Table(all, 10000..)).RegressionMetrics("Stars");
        Assert.InRange(metrics.RMSE, 0, 0.02);
        Assert.InRange(metrics.RSquared, 0.9999, 1);
    }

    [Fact]
    public void OnOtherRatings_ItBeatsTheAverageAndTheBiases()
    {
        var all = TestHelper.Planted(400, 150, rank: 3, noise: 0.5, share: 0.3, seed: 3);
        int split = all.Ratings.Length * 9 / 10;
        IDataHandle train = TestHelper.Table(all, ..split), test = TestHelper.Table(all, split..);

        double average = all.Ratings[..split].Average();
        double[] userBias = new double[400], itemBias = new double[150];
        for (int round = 0; round < 20; round++)
        {
            foreach (var g in Enumerable.Range(0, split).GroupBy(i => all.Users[i]))
                userBias[g.Key] = g.Sum(i => all.Ratings[i] - average - itemBias[all.Items[i]]) / (g.Count() + 1);
            foreach (var g in Enumerable.Range(0, split).GroupBy(i => all.Items[i]))
                itemBias[g.Key] = g.Sum(i => all.Ratings[i] - average - userBias[all.Users[i]]) / (g.Count() + 1);
        }
        double biasesOnly = Math.Sqrt(Enumerable.Range(split, all.Ratings.Length - split)
            .Average(i => Math.Pow(all.Ratings[i] - average - userBias[all.Users[i]] - itemBias[all.Items[i]], 2)));

        double error = Learner().Fit(train).Apply(test).RegressionMetrics("Stars").RMSE;
        Assert.InRange(biasesOnly, 1.5, 2); // the tastes, which it cannot see, have a spread of the root of 3
        Assert.InRange(error, 0.5, 0.75); // the noise alone is 0.5
    }

    [Fact]
    public void TheUnitOfTheRating_DoesNotMatter()
    {
        var (users, items, stars) = TestHelper.Planted(30, 20, 2, 0.3, 0.5, seed: 4);
        // Without rounding, so that the standardized ratings are the same.
        double[] exact = [.. stars.Select(s => Math.Round(s * 1024))], percent = [.. exact.Select(s => s * 4 + 4096)];
        var one = Learner().Fit(TestHelper.Data(("User", users), ("Item", items), ("Stars", exact)));
        var other = Learner().Fit(TestHelper.Data(("User", users), ("Item", items), ("Stars", percent)));
        var pairs = TestHelper.Table((users, items, stars));
        Assert.All(one.Scores(pairs).Zip(other.Scores(pairs)), s => Assert.Equal(s.First * 4 + 4096, s.Second, 0.01));
    }

    [Fact]
    public void Unknown_GetsTheBiasOfTheOther_AndIsMarked()
    {
        var model = ILearner.MatrixFactorization("Who", "What", "Stars", new() { Seed = 1 }).Fit(TestHelper.Data(
            ("Who", new[] { "Anna", "Anna", "Ben", "Ben", "Cleo" }), ("What", new[] { "A", "B", "A", "C", "B" }), ("Stars", new[] { 5, 3, 4, 1, 3 })));
        var p = Parameters(model);
        var output = model.Apply(TestHelper.Data(
            ("Who", new[] { "Anna", "Zoe", "Anna", "Zoe", "", null! }), ("What", new[] { "A", "A", "Z", "Z", "A", "A" })));

        Assert.Equal([true, false, false, false, false, false], TestHelper.Column<bool>(output, "Known"));
        var scores = TestHelper.Column<float>(output, "Score");
        Assert.Equal(3.2, p.Average, 1e-12);
        float best = (float)(p.Average + p.ItemBiases[0]);
        Assert.Equal([best, (float)(p.Average + p.UserBiases[0]), (float)p.Average, best, best], scores[1..]);
        Assert.True(p.ItemBiases[0] > 0.1 && p.UserBiases[0] > 0.1);
        Assert.False(p.KnowsUser("Zoe"));
        Assert.True(p.KnowsItem("A"));
    }

    [Fact]
    public void AScoreCanGoBeyondTheRatings()
    {
        // Everybody who is generous gives 5 to what is good, and the scale has no room for both.
        int[] users = [0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2], items = [0, 1, 2, 3, 0, 1, 2, 3, 0, 1, 2, 4];
        float[] stars = [5, 5, 5, 5, 5, 1, 1, 1, 5, 1, 1, 1];
        var model = Learner(new() { L2Regularization = 0.1, Seed = 1 }).Fit(TestHelper.Table((users, items, stars)));
        Assert.Contains(model.Scores(TestHelper.Data(("User", users), ("Item", items))), s => s is > 5 or < 1);
    }

    [Fact]
    public void APairThatIsThereTwice_CountsTwice()
    {
        int[] users = [0, 0, 0, 1, 1, 2, 2], items = [0, 0, 1, 0, 1, 0, 1];
        IDataHandle twice = TestHelper.Table((users, items, [5, 5, 1, 2, 3, 1, 4])), different = TestHelper.Table((users, items, [5, 1, 1, 2, 3, 1, 4]));
        var pair = TestHelper.Table(([0], [0], [0]));
        float high = Learner().Fit(twice).Scores(pair)[0], middle = Learner().Fit(different).Scores(pair)[0];
        Assert.True(high > middle + 0.5, $"{high} {middle}");
        Assert.Equal([0, 2, 4, 6], Parameters(Learner().Fit(twice)).SeenStarts);
        Assert.Equal([0, 1, 0, 1, 0, 1], Parameters(Learner().Fit(twice)).SeenItems);
    }

    [Fact]
    public void OneRow_AndEqualRatings_GiveThatRating()
    {
        var model = Learner().Fit(TestHelper.Table(([7], [9], [4])));
        Assert.Equal([4f, 4f], model.Scores(TestHelper.Table(([7, 8], [9, 1], [0, 0]))));
        var equal = Learner().Fit(TestHelper.Table(([1, 1, 2, 3], [1, 2, 1, 3], [2.5f, 2.5f, 2.5f, 2.5f])));
        Assert.Equal([2.5f, 2.5f], equal.Scores(TestHelper.Table(([1, 3], [3, 1], [0, 0]))));
        Assert.All(equal.Similar(1), similar => Assert.Equal(0, similar.Score));
    }

    [Fact]
    public void ManyFactors_ForFewRatings_StaySensible()
    {
        var rows = TestHelper.Planted(20, 10, 1, 0.1, 0.5, seed: 6);
        var scores = Learner(new() { Factors = 50, Seed = 1 }).Fit(TestHelper.Table(rows)).Scores(TestHelper.Table(rows));
        Assert.All(scores, s => Assert.InRange(s, rows.Ratings.Min() - 1, rows.Ratings.Max() + 1));
    }

    [Fact]
    public void TheSameSeed_GivesTheSameModel_AlsoAsync_AndForALazyTable()
    {
        var rows = TestHelper.Planted(200, 80, 2, 0.3, 0.2, seed: 7);
        var table = TestHelper.Table(rows);
        var learner = Learner(new() { Seed = 5 });
        MatrixFactorizationParameters first = Parameters(learner.Fit(table)), other = Parameters(Learner(new() { Seed = 6 }).Fit(table));
        var lazy = new CursorDataHandle(table.Schema, table.GetCursor);
        foreach (var again in new[] { learner.Fit(table), learner.FitAsync(table).Result, learner.Fit(lazy) }.Select(Parameters))
        {
            Assert.Equal(first.UserFactors, again.UserFactors);
            Assert.Equal(first.ItemFactors, again.ItemFactors);
            Assert.Equal(first.ItemBiases, again.ItemBiases);
        }
        Assert.NotEqual(first.UserFactors.ToArray(), other.UserFactors.ToArray());
    }

    [Fact]
    public void EveryRound_LowersTheError_AndItStopsWhenThatIsOver()
    {
        var table = TestHelper.Table(TestHelper.Planted(100, 60, 2, 0.3, 0.5, seed: 8));
        var learner = Learner(new() { Iterations = 500, Seed = 1 });
        var events = new List<ProgressEvent>();
        bool completed = false;
        learner.Progress.Subscribe(new Watcher(events.Add, () => completed = true));
        var model = learner.Fit(table);

        Assert.True(completed);
        Assert.InRange(events.Count, 3, 100);
        Assert.Equal(Enumerable.Range(0, events.Count), events.Select(e => e.Epoch!.Value));
        Assert.All(events, e => Assert.Equal("RMSE", e.MetricName));
        Assert.Equal(model.Apply(table).RegressionMetrics("Stars").RMSE, events[^1].MetricValue!.Value, 1e-5);
        Assert.True(events[^1].MetricValue < events[0].MetricValue);
    }

    [Fact]
    public void ValidationData_KeepsTheRoundThatIsBestOnIt()
    {
        var all = TestHelper.Planted(100, 60, 1, 1.5, 0.3, seed: 9);
        IDataHandle train = TestHelper.Table(all, ..1200), check = TestHelper.Table(all, 1200..);
        var options = new MatrixFactorizationOptions { Factors = 16, L2Regularization = 1, Iterations = 200, ConvergenceTolerance = 0, Seed = 1 };
        var learner = Learner(options);
        var errors = new List<double>();
        learner.Progress.Subscribe(new Watcher(e => { Assert.Equal("ValidationRMSE", e.MetricName); errors.Add(e.MetricValue!.Value); }));

        double kept = learner.Fit(train, check).Apply(check).RegressionMetrics("Stars").RMSE;

        Assert.Equal(errors.Min(), kept, 1e-5);
        Assert.InRange(errors.Count, 4, 199);
        Assert.Equal(errors.Count - 4, errors.IndexOf(errors.Min()));
        Assert.True(kept < Learner(options).Fit(train).Apply(check).RegressionMetrics("Stars").RMSE);
    }

    [Fact]
    public void CrossValidation_Measures()
    {
        var result = CrossValidator.Evaluate(
            TestHelper.Table(TestHelper.Planted(150, 60, 2, 0.3, 0.5, seed: 10)), Learner(), ITransform.RegressionMetrics("Stars"), folds: 3, seed: 1);
        Assert.All(result.Folds, fold => Assert.InRange(TestHelper.Column<double>(fold.Metrics, "RMSE").Single(), 0.3, 0.7));
    }

    [Fact]
    public async Task Cancelling_Stops()
    {
        var table = TestHelper.Table(TestHelper.Planted(100, 60, 2, 0.3, 0.5, seed: 8));
        var learner = Learner(new() { Iterations = 1_000_000, ConvergenceTolerance = 0, Seed = 1 });
        CancellationTokenSource source = new(), environment = new();
        using (learner.Progress.Subscribe(new Watcher(_ => source.Cancel())))
        {
            var task = learner.FitAsync(table, ct: source.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.True(task.IsCanceled);
        }

        learner.Progress.Subscribe(new Watcher(_ => environment.Cancel()));
        var input = new LearnerInput(table, Environment: new DefaultExecutionEnvironment(cancellationToken: environment.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => learner.Fit(input));
    }

    [Theory]
    [InlineData(float.NaN, "Row 1 of 'Stars' is missing. Leave out what was not rated before Fit: ITransform.DropMissing(\"Stars\").Apply(data).")]
    [InlineData(float.PositiveInfinity, "Row 1 of 'Stars' is infinite.")]
    public void ARatingThatIsNoNumber_IsAnError(float rating, string message)
    {
        var bad = TestHelper.Table(([1, 2], [1, 2], [3, rating]));
        Assert.StartsWith(message, Assert.Throws<InvalidOperationException>(() => Learner().Fit(bad)).Message);
        var good = TestHelper.Table(([1, 2], [1, 2], [3, 4]));
        Assert.StartsWith(message, Assert.Throws<InvalidOperationException>(() => Learner().Fit(good, validation: bad)).Message);
    }

    [Fact]
    public void WrongTables_AreErrorsThatNameTheColumn()
    {
        static string Error(params (string, Array)[] columns)
            => Assert.Throws<InvalidOperationException>(() => Learner().Fit(TestHelper.Data(columns))).Message;

        int[] ids = [1, 2];
        Assert.Contains("The training data has no rows", Error(("User", new int[0]), ("Item", new int[0]), ("Stars", new float[0])));
        Assert.Contains("column 'Item' is missing. The columns at this step are: User, Stars.", Error(("User", ids), ("Stars", ids)));
        Assert.Contains("column 'User' holds Double, but text or a whole number is needed", Error(("User", new[] { 1.0, 2 }), ("Item", ids), ("Stars", ids)));
        Assert.Contains("column 'Stars' holds String, but a number is needed", Error(("User", ids), ("Item", ids), ("Stars", new[] { "a", "b" })));
        Assert.StartsWith("Row 1 of 'User' is missing.", Error(("User", new[] { "a", "" }), ("Item", ids), ("Stars", ids)));
        Assert.StartsWith("Row 0 of 'User' is missing.", Error(("User", new[] { null, "a" }), ("Item", ids), ("Stars", ids)));
        Assert.StartsWith("Row 1 of 'Item' is missing.", Error(("User", ids), ("Item", new int?[] { 1, null }), ("Stars", ids)));
        Assert.StartsWith("Row 1 of 'Stars' is missing.", Error(("User", ids), ("Item", ids), ("Stars", new int?[] { 1, null })));
        Assert.StartsWith("Row 1 of 'User' is a String, but other rows are Int32.", Error(("User", new object[] { 1, "b" }), ("Item", ids), ("Stars", ids)));
        Assert.StartsWith("Row 0 of 'Stars' is 1E+300, which is too large", Error(("User", ids), ("Item", ids), ("Stars", new[] { 1e300, 1 })));
    }

    [Fact]
    public void ARowToScoreWithIdsOfAnotherKind_IsAnError()
    {
        var model = Learner().Fit(TestHelper.Table(([1, 2], [1, 2], [3, 4])));
        var error = Assert.Throws<InvalidOperationException>(
            () => model.Scores(TestHelper.Data(("User", new[] { "1" }), ("Item", new[] { 1 }))));
        Assert.Equal("Column 'User': the text '1' cannot be an id here, because the model was trained on Int32 ids. Prepare the data as for training.", error.Message);
        // Another whole number type is fine.
        Assert.Equal(model.Scores(TestHelper.Data(("User", new[] { 1 }), ("Item", new[] { 1 }))),
            model.Scores(TestHelper.Data(("User", new[] { 1L }), ("Item", new byte[] { 1 }))));
        Assert.Equal([false], TestHelper.Column<bool>(model.Apply(TestHelper.Data(("User", new[] { long.MaxValue }), ("Item", new[] { 1 }))), "Known"));
    }

    [Fact]
    public void ImpossibleOptions_AreRefusedAtOnce()
    {
        static void Refused(MatrixFactorizationOptions options, string message)
            => Assert.StartsWith(message, Assert.Throws<ArgumentOutOfRangeException>(() => Learner(options)).Message);
        Refused(new() { Factors = 0 }, "Factors must be at least 1");
        Refused(new() { Iterations = 0 }, "Iterations must be at least 1");
        Refused(new() { L2Regularization = 0 }, "L2Regularization must be above 0");
        Refused(new() { L2Regularization = double.NaN }, "L2Regularization must be above 0");
        Refused(new() { ConvergenceTolerance = -1 }, "ConvergenceTolerance must be 0 or above");
    }

    [Fact]
    public void ColumnsThatWouldHideEachOther_AreRefused()
    {
        Assert.Contains("'A' is named twice", Assert.Throws<ArgumentException>(() => ILearner.MatrixFactorization("A", "A", "B")).Message);
        Assert.Contains("'A' is named twice", Assert.Throws<ArgumentException>(() => ILearner.MatrixFactorization("B", "A", "A")).Message);
        Assert.Contains("new ColumnRenameTransform(\"Known\", \"MyKnown\")",
            Assert.Throws<ArgumentException>(() => ILearner.MatrixFactorization("A", "Known", "B")).Message);
        var table = TestHelper.Data(("User", new[] { 1 }), ("Item", new[] { 1 }), ("Score", new[] { 1 }));
        Assert.Contains("ActualScore", Assert.Throws<InvalidOperationException>(() => ILearner.MatrixFactorization("User", "Item", "Score").Fit(table)).Message);
        Assert.Throws<NotSupportedException>(() => Learner().Fit(TestHelper.Table(([1], [1], [1])), from: Learner().Fit(TestHelper.Table(([1], [1], [1])))));
    }

    [Fact]
    public void TheSchema_IsKnownBeforeFitting()
    {
        var table = TestHelper.Table(([1, 2], [1, 2], [3, 4]));
        var output = Learner().Fit(table).Apply(table);
        Assert.Equal(Learner().GetOutputSchema(table.Schema).Columns.Select(c => (c.Name, c.Type)), output.Schema.Columns.Select(c => (c.Name, c.Type)));
        Assert.Equal(["User", "Item", "Stars", "Score", "Known"], output.Schema.Columns.Select(c => c.Name));
    }

    private sealed class Watcher(Action<ProgressEvent> next, Action? completed = null) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => next(value);
        public void OnCompleted() => completed?.Invoke();
        public void OnError(Exception error) { }
    }
}
