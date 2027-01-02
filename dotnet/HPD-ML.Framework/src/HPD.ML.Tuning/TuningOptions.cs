namespace HPD.ML.Tuning;

using HPD.ML.Core;
using HPD.ML.Evaluation;

public sealed record TuningOptions
{
    /// <summary>
    /// The most tries. Without it, there are 50, or as many as fit if there is a <see cref="TimeLimit"/>. There are fewer
    /// if there are not that many different settings.
    /// </summary>
    public int? MaxTrials { get; init; }

    /// <summary>
    /// How long to search. A try that is running then is stopped and left out. Reading the rows before the search, and
    /// training the best after it, on all rows and for
    /// <see cref="TuningResult.HeldBackScore"/>, come on top.
    /// </summary>
    public TimeSpan? TimeLimit { get; init; }

    /// <summary>In how many parts the rows are split. Each part is predicted once by a model that was trained on the others.</summary>
    public int Folds { get; init; } = 5;

    /// <summary>
    /// How the folds are split. Default: at random, or by the learner's groups if it has some, such as the searches of
    /// a ranker.
    /// </summary>
    public SplitBy? SplitBy { get; init; }

    /// <summary>
    /// The part of the rows that the search does not see, to say how good its choice really is:
    /// <see cref="TuningResult.HeldBackScore"/>. The best try is trained on the other rows and measured on these, once;
    /// the model that is returned is then trained on all rows. It costs that one training, and the search chooses from
    /// fewer rows. They are split as <see cref="SplitBy"/> says, so in time order they are the latest. If the rows are
    /// too few for it, such as fewer than 20 to hold back, all are searched and there is no score.
    /// Default: 0.2. 0 turns it off.
    /// </summary>
    public double HeldBack { get; init; } = 0.2;

    /// <summary>
    /// The same seed gives the same folds and the same tries, unless there is a <see cref="TimeLimit"/>. Learners with
    /// a Seed of their own need theirs too.
    /// </summary>
    public int? Seed { get; init; }

    /// <summary>Which way the metric is better. Only needed for a metric that is not from this library.</summary>
    public MetricGoal? Goal { get; init; }

    /// <summary>Told of each try once it is over, as in new Progress&lt;TrialResult&gt;(Console.WriteLine).</summary>
    public IProgress<TrialResult>? Progress { get; init; }

    internal void Check()
    {
        if (MaxTrials < 1)
            throw new ArgumentException($"MaxTrials is {MaxTrials}, but it must be at least 1.", "options");
        if (TimeLimit <= TimeSpan.Zero)
            throw new ArgumentException($"TimeLimit is {TimeLimit}, but it must be more than 0.", "options");
        if (!(HeldBack is >= 0 and < 1))
            throw new ArgumentException($"HeldBack is {HeldBack}, but it must be at least 0 and less than 1.", "options");
        if (Folds < 2)
            throw new ArgumentException($"Folds is {Folds}, but it must be at least 2.", "options");
    }
}
