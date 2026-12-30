namespace HPD.ML.Runtime;

using HPD.ML.Abstractions;

/// <summary>
/// How a served model learns from the true answers to what it was asked. The model that answers is never changed:
/// learning makes a new version, which is loaded as a shadow.
/// </summary>
public sealed record LearningOptions
{
    /// <summary>
    /// What the model was fitted with: the same learner or pipeline. A model file does not say it. It has to be able to
    /// train a model further (<see cref="IContinuableLearner"/>).
    /// </summary>
    public required ILearner Learner { get; init; }

    /// <summary>The column that holds the true answer.</summary>
    public required string Label { get; init; }

    /// <summary>Where the rows that were asked about and those with their answers are kept. Null for memory.</summary>
    public IFeedbackStore? Store { get; init; }

    /// <summary>How long a row is kept.</summary>
    public TimeSpan Keep { get; init; } = TimeSpan.FromDays(90);

    /// <summary>The most rows kept of each kind. The oldest leave first.</summary>
    public int MaxRows { get; init; } = 100_000;

    /// <summary>The share of calls whose rows are kept, so that their answers can be told later.</summary>
    public double Sample { get; init; } = 1;

    /// <summary>The share of the labelled rows, the newest, that an update is judged on and does not learn from.</summary>
    public double HoldOut { get; init; } = 0.2;

    /// <summary>An update needs at least this many labelled rows.</summary>
    public int MinRows { get; init; } = 20;

    /// <summary>Update by itself when this many rows were labelled since the last update. Null to update on request.</summary>
    public int? UpdateAfter { get; init; }

    /// <summary>Promote an update by itself when it is this much better. Null to leave it a shadow.</summary>
    public PromoteRule? Promote { get; init; }

    /// <summary>Where the new model files go. Null for the folder of the serving model's file.</summary>
    public string? Folder { get; init; }

    /// <summary>
    /// How wrong some answers are, lower for better, given the rows with their true answers. Null to take the share of
    /// wrong labels where the model gives a <c>PredictedLabel</c>, and else how far <c>Score</c> is off on average.
    /// </summary>
    public Func<IDataHandle, IDataHandle, double>? Error { get; init; }
}

/// <summary>When an update is good enough to serve.</summary>
/// <param name="BetterBy">The share by which its error is at least below the serving model's: 0.05 for 5 percent.</param>
/// <param name="MinRows">The least rows that both are judged on.</param>
public sealed record PromoteRule(double BetterBy = 0, int MinRows = 100);

/// <summary>What an update made.</summary>
/// <param name="Version">The new version.</param>
/// <param name="Path">Its file.</param>
/// <param name="FromVersion">The version that it continued from.</param>
/// <param name="LearnedRows">The rows that it learned from.</param>
/// <param name="JudgedRows">The rows held back, that neither version learned from in this update.</param>
/// <param name="ServingError">The serving version's error on them, or null if none were held back.</param>
/// <param name="NewError">The new version's.</param>
/// <param name="Promoted">True if it serves now.</param>
public sealed record ModelUpdate(
    string Version, string Path, string FromVersion, int LearnedRows, int JudgedRows, double? ServingError,
    double? NewError, bool Promoted);

/// <summary>Where a model stands with learning.</summary>
/// <param name="NewRows">The rows labelled since the last update.</param>
/// <param name="Updating">True while an update runs.</param>
/// <param name="Last">The last update since the runtime started.</param>
/// <param name="LastError">Why the last update failed, or null if it did not.</param>
public sealed record LearningStatus(int NewRows, bool Updating, ModelUpdate? Last, string? LastError);

/// <summary>Feedback names rows that are not kept: they were never kept, left with age or number, or were removed.</summary>
public sealed class FeedbackNotFoundException(string message) : KeyNotFoundException(message);
