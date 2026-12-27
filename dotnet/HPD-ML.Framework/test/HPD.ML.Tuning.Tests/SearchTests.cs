namespace TuningTests;

using HPD.ML.Tuning;

/// <summary>How near the search comes to the lowest point of functions where that is known, in 50 tries.</summary>
public class SearchTests
{
    private static readonly Dictionary<string, Func<Trial, double>> Problems = new()
    {
        ["bowl"] = t => Enumerable.Range(0, 5).Sum(i => Math.Pow(t.Number($"x{i}", -5.0, 5) - 1.3, 2)),
        ["branin"] = t =>
        {
            double x = t.Number("x", -5.0, 10), y = t.Number("y", 0.0, 15);
            return Math.Pow(y - 5.1 / (4 * Math.PI * Math.PI) * x * x + 5 / Math.PI * x - 6, 2)
                + 10 * (1 - 1 / (8 * Math.PI)) * Math.Cos(x) + 10 - 0.397887;
        },
        ["valley"] = t =>
        {
            double x = t.Number("x", -2.0, 2), y = t.Number("y", -1.0, 3);
            return Math.Log10(1 + 100 * Math.Pow(y - x * x, 2) + Math.Pow(1 - x, 2));
        },
        ["learners"] = t => t.OneOf("kind", "a", "b", "c") switch
        {
            "a" => 0.7 + Math.Pow(t.Number("p", 0.0, 1) - 0.2, 2),
            "b" => 4 * Math.Pow(t.Number("q", 0.0, 1) - 0.7, 2) + 4 * Math.Pow(t.Number("r", 0.0, 1) - 0.1, 2),
            _ => 0.2 + Math.Pow(t.Number("s", 0.0, 1) - 0.5, 2)
        },
        ["trees"] = t =>
        {
            double rate = Math.Log10(t.Number("rate", 1e-3, 1, log: true)), leaves = Math.Log2(t.Whole("leaves", 4, 512, log: true));
            double penalty = Math.Log10(t.Number("penalty", 1e-3, 1e3, log: true)), rows = Math.Log2(t.Whole("rows", 2, 200, log: true));
            t.Number("does nothing", 0.0, 1);
            return Math.Pow(rate + 1.2, 2) + 0.05 * Math.Pow(leaves - 5 + 1.5 * (rate + 1.2), 2) + 0.03 * Math.Pow(penalty - 0.5, 2)
                + 0.02 * Math.Pow(rows - 4, 2) + 0.3 * Math.Pow(t.Number("columns", 0.2, 1) - 0.7, 2);
        }
    };

    private static double Best(Func<Trial, double> problem, int seed, bool random)
    {
        var proposer = new TrialProposer(seed);
        double best = double.PositiveInfinity;
        for (int i = 0; i < 50; i++)
        {
            var trial = proposer.Propose(random);
            double loss = problem(trial);
            proposer.Learn(trial, loss);
            best = Math.Min(best, loss);
        }
        return best;
    }

    /// <summary>
    /// Medians. Optuna 5.1 reaches 0.98, 0.173, 0.161, 0.0034 and 0.029 on the same functions, when it proposes all
    /// settings together (multivariate and group), and this 1.08, 0.161, 0.143, 0.0032 and 0.028. The limits leave
    /// room for the chance of 200 seeds.
    /// </summary>
    [Theory]
    [InlineData("bowl", 1.3)]
    [InlineData("branin", 0.21)]
    [InlineData("valley", 0.19)]
    [InlineData("learners", 0.006)]
    [InlineData("trees", 0.034)]
    public void ItLearns(string name, double limit)
    {
        double Median(bool random)
        {
            var found = Enumerable.Range(0, 200).AsParallel().Select(seed => Best(Problems[name], seed, random)).Order().ToArray();
            return (found[99] + found[100]) / 2;
        }
        double learned = Median(random: false);
        Assert.InRange(learned, 0, limit);
        Assert.InRange(learned, 0, Median(random: true) * 0.8);
    }

    [Fact]
    public void TheSameSeed_GivesTheSameTries()
    {
        foreach (var problem in Problems.Values)
        {
            Assert.Equal(Best(problem, 5, false), Best(problem, 5, false));
            Assert.NotEqual(Best(problem, 5, false), Best(problem, 6, false));
        }
    }

    /// <summary>After tries that all failed, or that are all equal, there is nothing to learn from, and it still goes on.</summary>
    [Theory]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1.0)]
    public void NothingToLearn_IsNoProblem(double loss)
    {
        var proposer = new TrialProposer(1);
        for (int i = 0; i < 60; i++)
        {
            var trial = proposer.Propose(random: false);
            Problems["learners"](trial);
            proposer.Learn(trial, loss);
        }
    }
}
