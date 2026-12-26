namespace HPD.ML.Core;

/// <summary>
/// A learner whose rows belong together in groups, such as the results of one search for a ranker. Folds for
/// cross-validation and tuning then never put a group on both sides. A learner that wraps another one passes this on.
/// </summary>
public interface IHasGroups
{
    /// <summary>The columns that name the group of a row. Empty if the learner has no groups.</summary>
    IReadOnlyList<string> GroupColumns { get; }
}
