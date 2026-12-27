namespace TuningTests;

using System.Globalization;
using HPD.ML.Tuning;

public class TrialTests
{
    private static Trial At(double place) => new(_ => place);

    [Fact]
    public void Numbers_GoFromMinToMax()
    {
        Assert.Equal((2.0, 3.5, 5.0), (At(0).Number("a", 2.0, 5), At(0.5).Number("a", 2.0, 5), At(1).Number("a", 2.0, 5)));
        Assert.Equal(0.1, At(0.5).Number("a", 0.01, 1, log: true), 1e-12);
        Assert.Equal((0.1f, 0.7f), (At(0).Number("a", 0.1f, 0.7f), At(1).Number("a", 0.1f, 0.7f)));
        Assert.Equal(0.001, At(0).Number("a", 0.001, 0.3, log: true), 1e-15);
        Assert.Equal(0.3, At(1).Number("a", 0.001, 0.3, log: true), 1e-15);
        Assert.Equal(3.0, At(0.4).Number("a", 3.0, 3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WholeNumbers_IncludeBothEnds(bool log)
    {
        var random = new Random(1);
        var counts = Enumerable.Range(0, 60_000).Select(_ => At(random.NextDouble()).Whole("a", 1, 6, log)).CountBy(v => v).ToDictionary();
        Assert.Equal([1, 2, 3, 4, 5, 6], counts.Keys.Order());
        for (int value = 1; value <= 6; value++)
        {
            double share = log ? Math.Log((value + 0.5) / (value - 0.5)) / Math.Log(6.5 / 0.5) : 1 / 6.0;
            Assert.Equal(share, counts[value] / 60_000.0, 0.01);
        }
        Assert.Equal((1, 6), (At(0).Whole("a", 1, 6, log), At(1).Whole("a", 1, 6, log)));
    }

    [Fact]
    public void TheWidestRanges_Work()
        => Assert.Equal((int.MinValue, int.MaxValue), (At(0).Whole("a", int.MinValue, int.MaxValue), At(1).Whole("a", int.MinValue, int.MaxValue)));

    [Fact]
    public void TheSameName_GivesTheSameValue()
    {
        var random = new Random(1);
        var trial = new Trial(q => q.ChoiceCount > 0 ? random.Next(q.ChoiceCount) : random.NextDouble());
        Assert.Equal(trial.Number("a", 0.0, 1), trial.Number("a", 0.0, 1));
        Assert.Equal(trial.Whole("b", 0, 1_000_000), trial.Whole("b", 0, 1_000_000));
        Assert.Equal(trial.OneOf("c", [.. Enumerable.Range(0, 1000)]), trial.OneOf("c", [.. Enumerable.Range(0, 1000)]));
        Assert.Null(At(1).OneOf("d", "x", null));
        Assert.Equal(["a", "b", "c"], trial.Settings().Keys);
    }

    [Fact]
    public void TheSameName_ForSomethingElse_IsAnError()
    {
        foreach (var second in new Action<Trial>[]
        {
            t => t.Number("a", 0.0, 2), t => t.Number("a", 0.0, 1, log: false, start: 3), t => t.Whole("a", 0, 1),
            t => t.Number("a", 0f, 1f), t => t.OneOf("a", 1, 2)
        })
        {
            var trial = At(0);
            trial.Number("a", 0.0, 1);
            Assert.Contains("'a'", Assert.Throws<ArgumentException>(() => second(trial)).Message);
            Assert.Throws<ArgumentException>(trial.ThrowIfMisused);
        }
        var nulls = At(1);
        nulls.OneOf("a", "x", null);
        Assert.Throws<ArgumentException>(() => nulls.OneOf("a", 1, 2));
    }

    [Fact]
    public void WrongRanges_SayWhatIsWrong()
    {
        void Says(string message, Action<Trial> ask) => Assert.Equal(message, Assert.Throws<ArgumentException>(() => ask(At(0))).Message);
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new("de-DE");
            Says("'a' goes from 0.5 to 0.1, but the lowest value comes first.", t => t.Number("a", 0.5, 0.1));
            Says("'a' goes from 0 to Infinity, but both must be finite numbers.", t => t.Number("a", 0, double.PositiveInfinity));
            Says("'a' goes from NaN to 1, but both must be finite numbers.", t => t.Number("a", double.NaN, 1));
            Says("'a' starts at 0, but with log: true it must start above 0.", t => t.Whole("a", 0, 5, log: true));
            Says("'a' has the start 0.5, but it goes from 1 to 2.", t => t.Number("a", 1.0, 2, start: 0.5));
            Says("'a' has no values to choose from.", t => t.OneOf<int>("a"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
