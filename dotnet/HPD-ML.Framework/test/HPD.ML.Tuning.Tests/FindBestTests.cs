namespace TuningTests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Evaluation;
using HPD.ML.Tuning;

/// <summary>The rules of the search, with learners whose scores are made up.</summary>
public class FindBestTests
{
    private static TuningResult Find(Func<Trial, ILearner> build, TuningOptions? options = null, string metric = "RMSE", CancellationToken ct = default)
        => Tuning.FindBest(Data.Hundred, build, new Metrics(), metric, options ?? new() { MaxTrials = 20, Seed = 1 }, ct);

    [Fact]
    public void TheFirstTry_IsTheStart()
    {
        var seen = new List<(double, float, int, string)>();
        Find(t =>
        {
            seen.Add((t.Number("Rate", 0.001, 1, log: true, start: 0.1), t.Number("L2", 0f, 9f, start: 1f), t.Whole("Leaves", 2, 300, log: true, start: 31), t.OneOf("Kind", "linear", "trees")));
            return Fake.Always(1);
        });
        Assert.Equal((0.1, 1f, 31, "linear"), seen[0]);
        Assert.Equal(20, seen.Distinct().Count());
    }

    [Fact]
    public void TheBest_IsTrainedOnceMore_OnAllRows()
    {
        var learners = new List<(double X, Fake Learner)>();
        var result = Find(t =>
        {
            double x = t.Number("x", 0.0, 1);
            var learner = Fake.Always(x);
            learners.Add((x, learner));
            return learner;
        });

        var (best, winner) = learners.MinBy(l => l.X);
        Assert.Same(winner, result.Learner);
        Assert.Equal(best, result.BestOnSearchFolds.Score);
        Assert.Equal(best, result.BestOnSearchFolds.Settings["x"]);
        // Five folds of the 80 rows that are not held back, those 80 for the held back score, then all.
        Assert.Equal(7, winner.Seen.Count);
        Assert.Equal(Data.Xs(Data.Hundred), winner.Seen[6]);
        Assert.Equal(80, winner.Seen[5].Length);
        Assert.All(winner.Seen.Take(5), fold => Assert.Equal(64, fold.Length));
        Assert.Same(result.BestOnSearchFolds, result.Trials[0]);
        Assert.Equal(20, result.Trials.Count);
    }

    [Fact]
    public void EveryTry_HasTheSameFolds()
    {
        var learners = new List<Fake>();
        Find(t => { t.Number("x", 0.0, 1); learners.Add(Fake.Always(1)); return learners[^1]; });
        for (int fold = 0; fold < 5; fold++)
            Assert.Single(learners.Select(l => string.Join(" ", l.Seen[fold])).Distinct());
    }

    [Fact]
    public void ATry_WorseOnBothFirstFolds_IsStopped_AndOthersAreNot()
    {
        // The best so far is always the first: 10 on every fold.
        double[][] scores = [[10, 10, 10, 10, 10], [11, 13, 0, 0, 0], [11, 9, 12, 12, 12], [10, 11, 20, 20, 20], [50, 60, 0, 0, 0]];
        int next = 0;
        var result = Find(t =>
        {
            t.Number("x", 0.0, 1);
            var mine = scores[next++];
            return new Fake(fold => mine[Math.Min(fold, 5) - 1]);
        }, new() { MaxTrials = 5, Seed = 1 });

        Assert.Equal([TrialOutcome.Finished, TrialOutcome.StoppedEarly, TrialOutcome.Finished, TrialOutcome.Finished, TrialOutcome.StoppedEarly],
            result.Trials.OrderBy(t => t.Number).Select(t => t.Outcome));
        // The second counts as 10 + (1 + 3) / 2 = 12, and so comes after the third with 11.2.
        Assert.Equal([1, 3, 2, 4, 5], result.Trials.Select(t => t.Number));
        var stopped = result.Trials[2];
        Assert.True(double.IsNaN(stopped.Score));
        Assert.Equal([11.0, 13], stopped.FoldScores);
        Assert.StartsWith("Try 2: stopped early (x = ", stopped.ToString());
    }

    [Theory]
    [InlineData("RMSE", null, false)]
    [InlineData("Accuracy", null, true)]
    [InlineData("Mine", MetricGoal.Maximize, true)]
    [InlineData("Mine", MetricGoal.Minimize, false)]
    [InlineData("RMSE", MetricGoal.Maximize, true)]
    public void TheMetric_SaysWhatIsBetter(string metric, MetricGoal? goal, bool highest)
    {
        var result = Find(t => Fake.Always(t.Number("x", 0.0, 1)), new() { MaxTrials = 30, Seed = 1, Goal = goal }, metric);
        var all = result.Trials.Select(t => (double)t.Settings["x"]!).ToList();
        Assert.Equal(highest ? all.Max() : all.Min(), result.BestOnSearchFolds.Score);
        Assert.Contains(result.Trials, t => t.Outcome == TrialOutcome.StoppedEarly);
    }

    [Fact]
    public void AnUnknownMetric_OrGoal_IsAnError_BeforeAnyTraining()
    {
        static ILearner Never(Trial t) => throw new InvalidOperationException("Built.");
        Assert.StartsWith("There is no metric 'MAE'. There are: RMSE, Accuracy, Mine.", Assert.Throws<ArgumentException>(() => Find(Never, metric: "MAE")).Message);
        Assert.StartsWith("It is not known whether a higher or a lower 'Mine' is better.", Assert.Throws<ArgumentException>(() => Find(Never, metric: "Mine")).Message);
        foreach (var options in new TuningOptions[] { new() { MaxTrials = 0 }, new() { TimeLimit = TimeSpan.Zero }, new() { Folds = 1 } })
            Assert.Contains("must be", Assert.Throws<ArgumentException>(() => Find(Never, options)).Message);
    }

    // ── Failures ───────────────────────────────────────────────

    [Theory]
    [InlineData("build")]
    [InlineData("fit")]
    [InlineData("NaN")]
    [InlineData("infinite")]
    [InlineData("cancelled by itself")]
    public void AFailedTry_IsKept_AndTheSearchGoesOn(string how)
    {
        int number = 0;
        var result = Find(t =>
        {
            double x = t.Number("x", 0.0, 1);
            if (++number is not (1 or 5))
                return Fake.Always(x);
            return how switch
            {
                "build" => throw new FormatException("bad"),
                "fit" => new Fake(_ => throw new FormatException("bad")),
                "NaN" => new Fake(fold => fold == 2 ? double.NaN : -1),
                "infinite" => new Fake(_ => double.NegativeInfinity),
                _ => new Fake(_ => throw new OperationCanceledException("bad"))
            };
        });

        Assert.Equal(20, result.Trials.Count);
        Assert.Equal([1, 5], result.Trials.TakeLast(2).Select(t => t.Number).Order());
        Assert.All(result.Trials.TakeLast(2), t => Assert.Equal((TrialOutcome.Failed, true, 1), (t.Outcome, t.Error is not null, t.Settings.Count)));
        Assert.Equal(how switch { "NaN" => "'RMSE' is NaN for fold 2, so this try cannot be compared with others.", "infinite" => "'RMSE' is -Infinity for fold 1, so this try cannot be compared with others.", _ => "bad" },
            result.Trials[^1].Error!.Message);
        Assert.Equal(TrialOutcome.Finished, result.BestOnSearchFolds.Outcome);
    }

    [Fact]
    public void IfTheFirstThreeFail_TheSearchEnds()
    {
        int built = 0;
        var error = Assert.Throws<InvalidOperationException>(() => Find(t =>
        {
            t.Whole("x", 1, 1000);
            return new Fake(_ => throw new FormatException($"bad {++built}"));
        }));
        Assert.Equal(3, built);
        Assert.StartsWith("All of the first 3 tries failed, so the search ended. bad 1 (with x = ", error.Message);
        Assert.Contains("bad 3", error.Message);
        Assert.IsType<FormatException>(error.InnerException);

        Assert.StartsWith("The only try failed, so the search ended. bad (with no settings)",
            Assert.Throws<InvalidOperationException>(() => Find(_ => throw new FormatException("bad"))).Message);
    }

    [Fact]
    public void AMistakeInTheProgram_IsNotAFailedTry()
    {
        Assert.StartsWith("'x' goes from 2 to 1", Assert.Throws<ArgumentException>(() => Find(t => Fake.Always(t.Number("x", 2.0, 1)))).Message);
        // Also if it only shows while training.
        Assert.StartsWith("'x' goes from 2 to 1", Assert.Throws<ArgumentException>(() => Find(t => new Fake(_ => t.Number("x", 2.0, 1)))).Message);
        Assert.StartsWith("The function that makes the learner gave null.", Assert.Throws<ArgumentException>(() => Find(_ => null!)).Message);
    }

    // ── Ends ───────────────────────────────────────────────────

    [Fact]
    public void NoTry_IsRepeated_AndItEndsWhenAllAreDone()
    {
        var result = Find(t => Fake.Always(t.OneOf("a", 3, 1, 2) * (t.OneOf("b", true, false) ? 1 : 2)), new() { Seed = 1 });
        Assert.Equal(6, result.Trials.Count);
        Assert.Equal(6, result.Trials.Select(t => t.Settings.ToString()).Distinct().Count());
        Assert.Equal("a = 1, b = True", result.BestOnSearchFolds.Settings.ToString());

        Assert.Equal("no settings", Assert.Single(Find(_ => Fake.Always(1)).Trials).Settings.ToString());
    }

    [Fact]
    public void ThereAreFiftyTries_IfNothingIsSaid()
        => Assert.Equal(50, Find(t => Fake.Always(t.Number("x", 0.0, 1)), new()).Trials.Count);

    [Fact]
    public void TheTimeLimit_StopsATryThatIsRunning()
    {
        int built = 0;
        bool stopped = false;
        var result = Find(t =>
        {
            double x = t.Number("x", 0.0, 1);
            bool slow = ++built == 12;
            return new Fake(_ => x, (_, ct) =>
            {
                if (!slow)
                    return;
                stopped = ct.WaitHandle.WaitOne(TimeSpan.FromMinutes(1));
                ct.ThrowIfCancellationRequested();
            });
        }, new() { TimeLimit = TimeSpan.FromSeconds(2), Seed = 1 });

        Assert.True(stopped);
        Assert.Equal((12, 11), (built, result.Trials.Count));
    }

    [Fact]
    public void ATimeLimit_WithoutAFinishedTry_IsAnError()
    {
        var error = Assert.Throws<TimeoutException>(() => Find(_ => new Fake(_ => 1, (_, ct) => { ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); }),
            new() { TimeLimit = TimeSpan.FromMilliseconds(50) }));
        Assert.StartsWith("The time limit of 00:00:00.0500000 was over before the first try was finished.", error.Message);
        // A limit longer than a timer can wait.
        Assert.Single(Find(_ => Fake.Always(1), new() { TimeLimit = TimeSpan.MaxValue }).Trials);
    }

    [Fact]
    public async Task Cancelling_StopsIt_WithoutAResult()
    {
        foreach (int fits in new[] { 1, 7, 101, 102 }) // in the first try, in the second, and in each of the two trainings of the best
        {
            using var cancel = new CancellationTokenSource();
            int fitted = 0;
            var task = Tuning.FindBestAsync(Data.Hundred, t =>
            {
                t.Number("x", 0.0, 1);
                return new Fake(_ => 1, (_, ct) => { if (++fitted == fits) cancel.Cancel(); ct.ThrowIfCancellationRequested(); });
            }, new Metrics(), "RMSE", new() { MaxTrials = 20, Seed = 1 }, cancel.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal(fits, fitted);
        }
    }

    [Fact]
    public void Progress_IsToldOfEachTry()
    {
        var told = new List<TrialResult>();
        var result = Find(t => Fake.Always(t.Number("x", 0.0, 1)), new() { MaxTrials = 12, Seed = 1, Progress = new Direct(told.Add) });
        Assert.Equal(Enumerable.Range(1, 12), told.Select(t => t.Number));
        Assert.Contains(result.BestOnSearchFolds, told);
    }

    private sealed class Direct(Action<TrialResult> report) : IProgress<TrialResult>
    {
        public void Report(TrialResult value) => report(value);
    }

    [Fact]
    public void Settings_AreReadByName()
    {
        var settings = Find(t => { t.Number("Rate", 0.0, 1, start: 0.25); t.OneOf<string?>("Kind", [null, "a"]); return Fake.Always(1); }, new() { MaxTrials = 1 }).BestOnSearchFolds.Settings;
        Assert.Equal("Rate = 0.25, Kind = null", settings.ToString());
        Assert.Equal("This try did not ask for 'Rat'. It asked for: Rate, Kind.", Assert.Throws<KeyNotFoundException>(() => settings["Rat"]).Message);
    }
}
