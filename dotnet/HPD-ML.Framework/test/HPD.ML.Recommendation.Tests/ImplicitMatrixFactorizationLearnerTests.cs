namespace HPD.ML.Recommendation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class ImplicitMatrixFactorizationLearnerTests
{
    private static ILearner Learner(ImplicitMatrixFactorizationOptions? options = null, string? amount = null)
        => ILearner.ImplicitMatrixFactorization("User", "Item", amount, options ?? new() { Seed = 1 });

    private static IDataHandle Table(int[] users, int[] items) => TestHelper.Data(("User", users), ("Item", items));

    private static IDataHandle Table(int[] users, int[] items, double[] amounts)
        => TestHelper.Data(("User", users), ("Item", items), ("Amount", amounts));

    /// <summary>
    /// Two groups of people. Each buys most of what its group buys, and now and then something else. One thing that each
    /// person bought of their own group is held out.
    /// </summary>
    private static (IDataHandle Train, int[] HeldOut) Groups(int people, int things, int seed)
    {
        var random = new Random(seed);
        List<int> users = [], items = [];
        var heldOut = new int[people];
        for (int u = 0; u < people; u++)
        {
            var mine = Enumerable.Range(0, things).Where(i => random.NextDouble() < (i % 2 == u % 2 ? 0.7 : 0.05)).ToList();
            var own = mine.Where(i => i % 2 == u % 2).ToArray();
            heldOut[u] = own[random.Next(own.Length)];
            mine.Remove(heldOut[u]);
            users.AddRange(mine.Select(_ => u));
            items.AddRange(mine);
        }
        return (Table([.. users], [.. items]), heldOut);
    }

    [Fact]
    public void WhatSuitsAPerson_IsRecommended()
    {
        var (train, heldOut) = Groups(200, 40, seed: 1);
        var model = Learner().Fit(train);
        int hits = 0;
        for (int user = 0; user < heldOut.Length; user++)
        {
            var best = model.Recommend(user, count: 8);
            hits += best.Any(b => (int)b.Item == heldOut[user]) ? 1 : 0;
        }
        // About 6 of the 20 things of their group are left for each person. Without any learning, 8 of 34 would be hit.
        Assert.InRange(hits / 200.0, 0.85, 1);

        Assert.All(model.Similar(0, 15), s => Assert.True((int)s.Item % 2 == 0 && s.Score > 0.3, s.ToString()));
    }

    [Fact]
    public void RowsOfTheSamePair_AddUp_AndSoDoAmounts()
    {
        int[] users = [0, 0, 0, 1, 1, 2, 2, 2], items = [0, 0, 1, 0, 2, 1, 2, 2];
        var pairs = Table([0, 1, 2], [2, 1, 0]);
        var rows = Learner().Fit(Table(users, items)).Scores(pairs);
        var amounts = Learner(amount: "Amount").Fit(Table([0, 0, 1, 1, 2, 2], [0, 1, 0, 2, 1, 2], [2, 1, 1, 1, 1, 2])).Scores(pairs);
        var parts = Learner(amount: "Amount").Fit(Table(users, items, [0.5, 1.5, 1, 1, 1, 1, 0.25, 1.75])).Scores(pairs);
        Assert.Equal(rows, amounts);
        Assert.Equal(rows, parts);
        Assert.NotEqual(rows, Learner().Fit(Table([0, 0, 1, 1, 2, 2], [0, 1, 0, 2, 1, 2])).Scores(pairs));
    }

    [Fact]
    public void TheUnitOfTheAmount_DoesNotMatter()
    {
        int[] users = [0, 0, 1, 1, 2, 2], items = [0, 1, 0, 2, 1, 2];
        double[] hours = [1, 2, 3, 1, 5, 1];
        var pairs = Table([0, 1, 2], [2, 1, 0]);
        float[] Fitted(double unit) => Learner(amount: "Amount").Fit(Table(users, items, [.. hours.Select(h => h * unit)])).Scores(pairs);
        Assert.Equal(Fitted(1), Fitted(3600));
        Assert.Equal(Fitted(1), Fitted(Math.Pow(2, -100)));
        Assert.Equal(Fitted(1), Fitted(Math.Pow(2, 100)));
    }

    [Fact]
    public void AnAmountOfZero_IsLikeNoRow()
    {
        var with = Learner(amount: "Amount").Fit(Table([0, 0, 1, 9, 1], [0, 1, 0, 0, 7], [1, 2, 3, 0, 0]));
        var without = Learner(amount: "Amount").Fit(Table([0, 0, 1], [0, 1, 0], [1, 2, 3]));
        var pairs = Table([0, 1], [0, 1]);
        Assert.Equal(without.Scores(pairs), with.Scores(pairs));
        Assert.False(with.Recommender.KnowsUser(9));
        Assert.False(with.Recommender.KnowsItem(7));
    }

    [Fact]
    public void WrongAmounts_AreErrors()
    {
        static string Error(params double[] amounts)
            => Assert.Throws<InvalidOperationException>(() => Learner(amount: "Amount").Fit(Table([0, 1], [0, 1], amounts))).Message;
        Assert.StartsWith("Row 1 of 'Amount' is -2, but an amount says how often", Error(1, -2));
        Assert.StartsWith("Row 0 of 'Amount' is missing.", Error(double.NaN, 1));
        Assert.StartsWith("Row 0 of 'Amount' is infinite.", Error(double.PositiveInfinity, 1));
        Assert.StartsWith("Every row of 'Amount' is 0", Error(0, 0));
        Assert.Contains("has no rows", Assert.Throws<InvalidOperationException>(() => Learner().Fit(Table([], []))).Message);
        Assert.StartsWith("ConfidenceWeight must be above 0", Assert.Throws<ArgumentOutOfRangeException>(() => Learner(new() { ConfidenceWeight = 0 })).Message);
        Assert.Contains("'Item' is named twice", Assert.Throws<ArgumentException>(() => Learner(amount: "Item")).Message);
    }

    [Fact]
    public void AnUnknownUser_GetsWhatMostPeopleHave()
    {
        var model = Learner().Fit(Table([0, 0, 1, 1, 2, 2, 3], [5, 6, 6, 7, 6, 5, 6]));
        Assert.Equal([new RecommendedItem(6, 1), new(5, 0.5f), new(7, 0.25f)], model.Recommend(99));
        var output = model.Apply(Table([99, 0, 99], [5, 8, 8]));
        Assert.Equal([0.5f, 0, 0], TestHelper.Column<float>(output, "Score"));
        Assert.Equal([false, false, false], TestHelper.Column<bool>(output, "Known"));
    }

    /// <summary>The loss over every user with every item, added up one by one, and with the penalty.</summary>
    private static double Loss(RecommendationParameters p, Dictionary<(int User, int Item), double> weights, double l2)
    {
        double loss = 0;
        int users = p.Users.Count, items = p.Items.Count, k = p.FactorCount;
        for (int u = 0; u < users; u++)
            for (int i = 0; i < items; i++)
            {
                double score = Enumerable.Range(0, k).Sum(f => (double)p.UserFactors[u * k + f] * p.ItemFactors[i * k + f]);
                loss += weights.TryGetValue((u, i), out double more) ? (1 + more) * (1 - score) * (1 - score) : score * score;
            }
        for (int u = 0; u < users; u++)
            loss += l2 * Math.Sqrt(items + weights.Sum(w => w.Key.User == u ? w.Value : 0)) * Enumerable.Range(0, k).Sum(f => Math.Pow(p.UserFactors[u * k + f], 2));
        for (int i = 0; i < items; i++)
            loss += l2 * Math.Sqrt(users + weights.Sum(w => w.Key.Item == i ? w.Value : 0)) * Enumerable.Range(0, k).Sum(f => Math.Pow(p.ItemFactors[i * k + f], 2));
        return loss;
    }

    [Fact]
    public void AwkwardTables_HaveTheLossThatIsReported_AndItNeverGoesUp()
    {
        for (int seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            int rows = random.Next(1, 60), userCount = random.Next(1, 12), itemCount = random.Next(1, 12);
            int[] users = [.. Enumerable.Range(0, rows).Select(_ => random.Next(userCount))], items = [.. Enumerable.Range(0, rows).Select(_ => random.Next(itemCount))];
            double[] amounts = [.. Enumerable.Range(0, rows).Select(_ => Math.Pow(10, random.Next(-30, 31) * (seed % 3) * 0.5))];
            var options = new ImplicitMatrixFactorizationOptions
            {
                Factors = random.Next(1, 20), L2Regularization = Math.Pow(10, random.Next(-5, 1)), Seed = seed,
                ConfidenceWeight = Math.Pow(10, random.Next(-2, 5)), ConvergenceTolerance = 0
            };
            var learner = Learner(options, "Amount");
            var losses = new List<double>();
            learner.Progress.Subscribe(new Losses(losses));

            var p = learner.Fit(Table(users, items, amounts)).Recommender;

            var pairs = Enumerable.Range(0, rows).GroupBy(i => (p.Users.IndexOf(users[i]), p.Items.IndexOf(items[i])), i => amounts[i]).ToArray();
            double average = pairs.Average(pair => pair.Sum());
            double loss = Loss(p, pairs.ToDictionary(pair => pair.Key, pair => pair.Sum() / average * options.ConfidenceWeight), options.L2Regularization);
            Assert.True(Math.Abs(loss / pairs.Length - losses[^1]) < 1e-4 * losses[^1] + 1e-6, $"Seed {seed}: {loss / pairs.Length} {losses[^1]}");
            for (int i = 1; i < losses.Count; i++)
                Assert.True(losses[i] <= losses[i - 1] * (1 + 1e-9), $"Seed {seed}: {losses[i - 1]} {losses[i]}");
        }
    }

    [Fact]
    public void TheSameSeed_GivesTheSameModel()
    {
        var (train, _) = Groups(700, 600, seed: 2);
        var first = Learner().Fit(train).Recommender;
        var again = Learner().Fit(train).Recommender;
        Assert.Equal(first.UserFactors, again.UserFactors);
        Assert.Equal(first.ItemFactors, again.ItemFactors);
    }

    private sealed class Losses(List<double> losses) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => losses.Add(value.MetricValue!.Value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
