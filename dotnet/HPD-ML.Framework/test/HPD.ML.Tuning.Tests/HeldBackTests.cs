namespace TuningTests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tuning;

public sealed class HeldBackTests
{
    private static TuningResult Find(Fake learner, double heldBack, SplitBy? by = null)
        => Tuning.FindBest(Data.Hundred, _ => learner, new Metrics(), "RMSE",
            new() { MaxTrials = 1, Seed = 1, HeldBack = heldBack, SplitBy = by });

    [Fact]
    public void HeldBackRows_AreNotSearched_AndScoreTheChoiceOnce()
    {
        var learner = new Fake(fit => fit);

        var result = Find(learner, 0.2);

        // Five folds of 80 rows, the choice on those 80, then all rows.
        Assert.Equal([64, 64, 64, 64, 64, 80, 100], learner.Seen.Select(rows => rows.Length));
        var searched = learner.Seen[5];
        Assert.All(learner.Seen.Take(5), fold => Assert.Subset(searched.ToHashSet(), fold.ToHashSet()));
        Assert.Equal(6, result.HeldBackScore!.Value); // that of the model of the 80
        Assert.Null(result.NoHeldBackScoreReason);
        Assert.Equal(3, result.BestOnSearchFolds.Score);
    }

    [Fact]
    public void WithoutIt_NothingIsHeldBack()
    {
        var learner = new Fake(fit => fit);

        var result = Find(learner, 0);

        Assert.Null(result.HeldBackScore);
        Assert.Equal("TuningOptions.HeldBack is 0, so no row was held back.", result.NoHeldBackScoreReason);
        Assert.Equal([80, 80, 80, 80, 80, 100], learner.Seen.Select(rows => rows.Length));
    }

    [Fact]
    public void InTheOrderOfTime_TheLatestRowsAreHeldBack()
    {
        var learner = new Fake(fit => fit);

        Find(learner, 0.2, SplitBy.Time("X"));

        Assert.Equal(Data.Xs(Data.Hundred)[..80], learner.Seen[^2]);
    }

    private static Table Rows(int count, int customers = 10)
        => Table.From(
            ("X", Enumerable.Range(0, count).Select(i => (float)i).ToArray()),
            ("Customer", Enumerable.Range(0, count).Select(i => $"c{i % customers}").ToArray()),
            ("Label", Enumerable.Range(0, count).Select(i => i % 10 == 0 ? "rare" : "usual").ToArray()));

    private static TuningResult Default(IDataHandle data, Fake learner, SplitBy? by = null, int folds = 5)
        => Tuning.FindBest(data, _ => learner, new Metrics(), "RMSE", new() { MaxTrials = 1, Seed = 1, SplitBy = by, Folds = folds });

    [Fact]
    public void ByDefault_AFifthIsHeldBack_TheSameForTheSameSeed()
    {
        Fake first = new(fit => fit), second = new(fit => fit);

        Assert.NotNull(Default(Rows(100), first).HeldBackScore);
        Default(Rows(100), second);

        Assert.Equal(80, first.Seen[5].Length);
        Assert.Equal(first.Seen, second.Seen);
    }

    [Fact]
    public void WholeGroups_AndTheShareOfEachLabel_AreHeldBack()
    {
        var data = Rows(200);
        Fake grouped = new(fit => fit), stratified = new(fit => fit);

        Default(data, grouped, SplitBy.Group("Customer"));
        Default(data, stratified, SplitBy.Label("Label"));

        // The searched rows have each customer whole, or not at all.
        Assert.All(grouped.Seen[5].GroupBy(x => (int)x % 10), customer => Assert.Equal(20, customer.Count()));
        Assert.Equal(8, grouped.Seen[5].GroupBy(x => (int)x % 10).Count());
        Assert.Equal(16, stratified.Seen[5].Count(x => (int)x % 10 == 0)); // of 20 rare ones
        Assert.Equal(160, stratified.Seen[5].Length);
    }

    [Theory]
    [InlineData(99, 10, null, "Only 19 of the 99 rows would be held back")]
    [InlineData(200, 5, "group", "of one group of 'Customer' only")]
    [InlineData(200, 5, "time", "No rows could be held back and the others still be split into 5 folds")]
    public void WhereTheDataIsTooSmall_AllRowsAreSearched_AndTheResultSaysWhy(int count, int customers, string? kind, string reason)
    {
        // Five customers give five folds only if none is held back. The same for six times in the order of time.
        var data = kind == "time"
            ? Table.From(("X", Enumerable.Range(0, count).Select(i => (float)(i % 6)).ToArray()))
            : Rows(count, customers);
        var by = kind switch { "group" => SplitBy.Group("Customer"), "time" => SplitBy.Time("X"), _ => null };
        var learner = new Fake(fit => fit);

        var result = Default(data, learner, by);

        Assert.Null(result.HeldBackScore);
        Assert.Contains(reason, result.NoHeldBackScoreReason);
        Assert.Equal(6, learner.Seen.Count);
        Assert.Equal(count, learner.Seen[5].Length);
    }

    [Fact]
    public void AChoiceThatCannotBeMeasured_IsStillReturned()
    {
        foreach (var (score, reason) in new (Func<int, double>, string)[]
        {
            (fit => fit == 6 ? double.NaN : 1, "'RMSE' is NaN on the 20 rows held back."),
            (fit => fit == 6 ? throw new InvalidOperationException("One class only.") : 1, "One class only."),
        })
        {
            var result = Default(Data.Hundred, new Fake(score));

            Assert.Null(result.HeldBackScore);
            Assert.EndsWith(reason, result.NoHeldBackScoreReason);
            Assert.NotNull(result.Model);
        }
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1)]
    public void APartThatIsNoPart_IsRefused(double heldBack)
        => Assert.Throws<ArgumentException>(() => Find(Fake.Always(1), heldBack));
}
