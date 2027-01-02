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
        Assert.Equal(6, result.HeldBackScore); // that of the model of the 80
        Assert.Equal(3, result.BestOnSearchFolds.Score);
    }

    [Fact]
    public void WithoutIt_NothingIsHeldBack()
    {
        var learner = new Fake(fit => fit);

        Assert.Equal(double.NaN, Find(learner, 0).HeldBackScore);
        Assert.Equal(6, learner.Seen.Count);
    }

    [Fact]
    public void InTheOrderOfTime_TheLatestRowsAreHeldBack()
    {
        var learner = new Fake(fit => fit);

        Find(learner, 0.2, SplitBy.Time("X"));

        Assert.Equal(Data.Xs(Data.Hundred)[..80], learner.Seen[^2]);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1)]
    public void APartThatIsNoPart_IsRefused(double heldBack)
        => Assert.Throws<ArgumentException>(() => Find(Fake.Always(1), heldBack));
}
