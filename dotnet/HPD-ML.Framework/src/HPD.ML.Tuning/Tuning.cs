namespace HPD.ML.Tuning;

using System.Diagnostics;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Evaluation;

/// <summary>Finds good settings for a learner, or the best of several learners, by trying many.</summary>
public static class Tuning
{
    private const int FailuresToGiveUp = 3;
    private const int FoldsToJudge = 2;
    private const int UsualTrials = 50;

    /// <summary>
    /// Tries many settings and returns the best, trained on all rows. Every try is measured by cross-validation on the
    /// same folds, one try at a time. They are split as <see cref="TuningOptions.SplitBy"/> says, and otherwise at
    /// random, or by the groups of the learner if it has some. The first try uses what is given as the start of each setting, the next ones are
    /// random, and from the eleventh on they stay near those that did well. A try that is worse than the best one on
    /// each of its first two folds is stopped there.
    /// </summary>
    /// <param name="data">
    /// The training rows. The score of the best try is too good, as it is the best of many:
    /// <see cref="TuningOptions.HeldBack"/> says how good the choice really is.
    /// </param>
    /// <param name="build">
    /// Makes the learner of one try. It asks the <see cref="Trial"/> for each value that may change. Which values it asks
    /// for may depend on those it got before.
    /// </param>
    /// <param name="metrics">What measures a try, such as ITransform.RegressionMetrics("Price").</param>
    /// <param name="metricName">The metric that decides, such as "RMSE".</param>
    /// <param name="options">How many tries, how long, and so on.</param>
    /// <param name="ct">Stops the search with an <see cref="OperationCanceledException"/>. Nothing is returned then.</param>
    /// <exception cref="ArgumentException">There is no such metric, an option is wrong, or a setting is asked for in a way that cannot work.</exception>
    /// <exception cref="InvalidOperationException">The first three tries all failed, or all tries did.</exception>
    /// <exception cref="TimeoutException">The time was up before one try was finished.</exception>
    public static TuningResult FindBest(
        IDataHandle data,
        Func<Trial, ILearner> build,
        ITransform metrics,
        string metricName,
        TuningOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentException.ThrowIfNullOrEmpty(metricName);
        options ??= new();
        options.Check();
        CheckMetric(data, metrics, metricName);
        var goal = options.Goal ?? MetricGoals.Find(metricName) ?? throw new ArgumentException(
            $"It is not known whether a higher or a lower '{metricName}' is better. Say it in the options, as in new() {{ Goal = MetricGoal.Minimize }}.",
            nameof(options));

        var rows = data.ToTable(ct: ct);
        // Made for the first learner, as only it says which rows belong together. All tries have the same ones.
        int foldSeed = options.Seed ?? Random.Shared.Next();
        IReadOnlyList<(TableView Train, TableView Test)>? folds = null;
        IReadOnlyList<string> foldGroups = [];
        Table searched = rows;
        TableView? held = null;
        var environment = options.Seed is { } seed ? new DefaultExecutionEnvironment(seed: seed) : null;
        var proposer = new TrialProposer(options.Seed);
        int most = options.MaxTrials ?? (options.TimeLimit is null ? UsualTrials : int.MaxValue);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (options.TimeLimit is { } time && time.TotalMilliseconds < int.MaxValue)
            limit.CancelAfter(time);

        var tries = new List<Attempt>();
        Attempt? best = null;
        while (tries.Count < most && !limit.IsCancellationRequested)
        {
            if (Next(proposer, build, tries.Count + 1) is not { } attempt)
                break; // every combination was tried
            if (attempt.Learner is { } learner)
            {
                var groups = (learner as IHasGroups)?.GroupColumns ?? [];
                if (folds is null)
                {
                    if (options.HeldBack > 0)
                    {
                        var split = rows.SplitFor(groups, options.HeldBack, options.SplitBy, foldSeed);
                        if (split.Test.RowCount == 0)
                            throw new InvalidOperationException(
                                $"TuningOptions.HeldBack of {options.HeldBack} leaves no row to hold back.");
                        (searched, held) = (split.Train.ToTable(ct: ct), split.Test);
                    }
                    folds = searched.FoldsFor(learner, options.Folds, options.SplitBy, foldSeed);
                    foldGroups = groups;
                }
                else if (groups.Except(foldGroups).Any())
                {
                    if (options.SplitBy is null)
                        throw new InvalidOperationException(
                            $"A later try has a learner that groups its rows by {string.Join(", ", groups)}, but the folds were " +
                            "made for the first one, which does not. Set TuningOptions.SplitBy to SplitBy.Group of that column.");
                    searched.FoldsFor(learner, options.Folds, options.SplitBy, foldSeed); // only to check the groups
                }
            }
            try
            {
                Measure(attempt, folds!, options.SplitBy, metrics, metricName, goal, best, environment, limit.Token);
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested)
            {
                break;
            }

            tries.Add(attempt);
            proposer.Learn(attempt.Trial, attempt.Loss);
            if (attempt.Outcome == TrialOutcome.Finished && (best is null || attempt.Loss < best.Loss))
                best = attempt;
            options.Progress?.Report(attempt.Result);
            if (best is null && tries.Count == FailuresToGiveUp)
                break;
        }

        ct.ThrowIfCancellationRequested();
        if (best is null)
            throw NothingFinished(tries, options);

        IModel Train(IDataHandle on)
            => CrossFitting.SplitAlike(best.Learner!, options.SplitBy).Fit(new LearnerInput(on, Environment: environment), ct);

        double heldScore = held is null ? double.NaN
            : MetricHelpers.Measure(metrics, Train(searched).Transform.Apply(held), metricName);
        var model = Train(rows).WithReference(rows, ct);
        return new TuningResult(model, best.Learner, best.Result, [.. tries.OrderBy(t => t.Loss).Select(t => t.Result)])
        {
            HeldBackScore = heldScore
        };
    }

    /// <summary>Does it in the background, on the thread pool.</summary>
    /// <inheritdoc cref="FindBest"/>
    public static Task<TuningResult> FindBestAsync(
        IDataHandle data,
        Func<Trial, ILearner> build,
        ITransform metrics,
        string metricName,
        TuningOptions? options = null,
        CancellationToken ct = default)
        => Task.Run(() => FindBest(data, build, metrics, metricName, options, ct), ct);

    /// <summary>One try while it is made and measured.</summary>
    private sealed class Attempt(int number, Trial trial)
    {
        public Trial Trial => trial;
        public ILearner? Learner { get; set; }
        public Exception? Error { get; set; }
        public List<double> Scores { get; } = [];
        public Stopwatch Clock { get; } = Stopwatch.StartNew();
        public TrialOutcome Outcome { get; private set; }

        /// <summary>The score, turned so that lower is better. An estimate if it was stopped, and infinite if it failed.</summary>
        public double Loss { get; private set; } = double.PositiveInfinity;

        public TrialResult Result { get; private set; } = null!;

        public void End(TrialOutcome outcome, double loss)
        {
            (Outcome, Loss) = (outcome, loss);
            Result = new TrialResult(
                number, trial.Settings(), outcome, outcome == TrialOutcome.Finished ? Scores.Average() : double.NaN,
                [.. Scores], Clock.Elapsed, Error);
        }
    }

    /// <summary>A try with settings that were not tried yet, or null if there seem to be none left.</summary>
    private static Attempt? Next(TrialProposer proposer, Func<Trial, ILearner> build, int number)
    {
        const int mostRepeats = 100;
        for (int repeats = 0; repeats < mostRepeats; repeats++)
        {
            var attempt = new Attempt(number, proposer.Propose(random: repeats > 0));
            try
            {
                attempt.Learner = build(attempt.Trial);
            }
            catch (Exception error)
            {
                attempt.Trial.ThrowIfMisused();
                attempt.Error = error;
            }
            if (attempt.Learner is null && attempt.Error is null)
                throw new ArgumentException("The function that makes the learner gave null.", nameof(build));
            if (!proposer.WasTried(attempt.Trial))
                return attempt;
        }
        return null;
    }

    private static void Measure(
        Attempt attempt, IReadOnlyList<(TableView Train, TableView Test)> folds, SplitBy? by, ITransform metrics, string metricName,
        MetricGoal goal, Attempt? best, IExecutionEnvironment? environment, CancellationToken ct)
    {
        if (attempt.Error is not null)
        {
            attempt.End(TrialOutcome.Failed, double.PositiveInfinity);
            return;
        }

        double Loss(double score) => goal == MetricGoal.Minimize ? score : -score;
        try
        {
            foreach (var (train, test) in folds)
            {
                ct.ThrowIfCancellationRequested();
                var model = CrossFitting.SplitAlike(attempt.Learner!, by).Fit(new LearnerInput(train, Environment: environment), ct);
                double score = MetricHelpers.Measure(metrics, model.Transform.Apply(test), metricName);
                if (!double.IsFinite(score))
                    throw new InvalidOperationException(FormattableString.Invariant(
                        $"'{metricName}' is {score} for fold {attempt.Scores.Count + 1}, so this try cannot be compared with others."));
                attempt.Scores.Add(score);

                if (best is not null && attempt.Scores.Count == FoldsToJudge && folds.Count > FoldsToJudge)
                {
                    var gaps = attempt.Scores.Zip(best.Scores, (mine, other) => Loss(mine) - Loss(other)).ToArray();
                    if (gaps.All(gap => gap > 0))
                    {
                        attempt.End(TrialOutcome.StoppedEarly, best.Loss + gaps.Average());
                        return;
                    }
                }
            }
            attempt.End(TrialOutcome.Finished, Loss(attempt.Scores.Average()));
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A network, for example, asks for its settings only now.
            attempt.Trial.ThrowIfMisused();
            attempt.Error = error;
            attempt.End(TrialOutcome.Failed, double.PositiveInfinity);
        }
    }

    private static void CheckMetric(IDataHandle data, ITransform metrics, string metricName)
    {
        var schema = metrics.GetOutputSchema(data.Schema);
        if (schema.Find(metricName) is null)
            throw new ArgumentException(
                $"There is no metric '{metricName}'. There are: {string.Join(", ", schema.Fields.Select(c => c.Name))}.",
                nameof(metricName));
    }

    private static Exception NothingFinished(List<Attempt> tries, TuningOptions options)
    {
        if (tries.Count == 0)
            return new TimeoutException(
                $"The time limit of {options.TimeLimit} was over before the first try was finished. Give it more time, fewer rows or fewer folds.");
        var errors = tries.Select(t => $"{t.Error!.Message} (with {t.Trial.Settings()})").Distinct().Take(FailuresToGiveUp);
        return new InvalidOperationException(
            $"{(tries.Count == 1 ? "The only try" : $"All of the first {tries.Count} tries")} failed, so the search ended. {string.Join(" | ", errors)}",
            tries[0].Error);
    }
}
