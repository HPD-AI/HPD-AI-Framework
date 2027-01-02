namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// What a learner can say about how it is cross-fitted (see <see cref="CrossFitExtensions"/>). Whether it is cross-fitted
/// at all is decided by <see cref="ILearner.LearnsFromLabels"/>. Every member has a default that is safe.
/// </summary>
public interface IFoldAware : ILearner
{
    /// <summary>The column of classes that folds should share alike, or null if there is none, as for amounts.</summary>
    string? ClassColumn(DataSchema inputSchema) => null;

    /// <summary>
    /// The learner that trains on the rows of one fold. It differs from this one only where a second fit would get in
    /// the way of the first, as with checkpoints on disk.
    /// </summary>
    ILearner ForFold() => this;

    /// <summary>
    /// Whether what it gives means the same in the model of every fold. False for one whose columns hold something else in
    /// each, such as the features that a selection chose: putting the folds together would make no sense, so a pipeline
    /// then does not cross-fit it unless <c>CrossFit</c> asks for it.
    /// </summary>
    bool SameMeaningInEveryFold => true;

    /// <summary>
    /// How many folds this one instance may train at the same time. Above 1 only if <see cref="ILearner.Fit"/> writes
    /// nothing that its fits share, gives the same model whatever else runs, and reports to one
    /// <see cref="ProgressSubject"/>, which is <see cref="ILearner.Progress"/>. Each fold's events are then held until
    /// those of the folds before it are told, so observers hear them in the order of one fold at a time, though possibly
    /// on other threads and not all at once.
    /// </summary>
    int MostFoldsAtOnce => 1;
}
