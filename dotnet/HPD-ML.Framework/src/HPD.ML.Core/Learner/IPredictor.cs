namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// A learner that predicts something that its training rows already show, such as their label. What its model says
/// about a row that it was trained on is therefore better than what it will say about a new one. A pipeline in which
/// a later learner reads such a prediction cross-fits the step (see <see cref="CrossFitExtensions"/>).
/// </summary>
/// <remarks>
/// Implement it on a learner of your own that learns from labels. A learner that does not learn from what it should
/// predict, such as a scaler or a clustering, does not implement it.
/// </remarks>
public interface IPredictor : ILearner
{
    /// <summary>The column of classes that folds should share alike, or null if there is none, as for amounts.</summary>
    string? ClassColumn(DataSchema inputSchema) => null;

    /// <summary>
    /// The learner that trains on the rows of one fold. It differs from this one only where a second fit would get in
    /// the way of the first, as with checkpoints on disk.
    /// </summary>
    ILearner ForFold() => this;
}
