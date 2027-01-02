namespace HPD.ML.Abstractions;

/// <summary>
/// A learner whose answer to a row that it was trained on depends on that row's label, such as a target encoding. Its
/// model would show such rows their own answers, so the learner gives the output of its training rows itself, each
/// computed without that row's label. A pipeline trains the steps after it on that output, and does not cross-fit the
/// step unless <c>CrossFit</c> asks for it.
/// </summary>
/// <remarks>
/// A learner that wraps another one passes this on. It is not used when continuing from a model: an earlier step's model
/// is then applied, so continue on rows that it has not seen.
/// </remarks>
public interface IFitTransform : ILearner
{
    /// <summary>Trains as <see cref="ILearner.Fit"/> does, and also gives the training rows' output.</summary>
    /// <inheritdoc cref="ILearner.Fit" path="/param"/>
    FitTransformResult FitTransform(LearnerInput input, CancellationToken ct = default);
}

/// <param name="Model">The model for rows that were not trained on.</param>
/// <param name="TrainOutput">
/// The training rows, in their order, with the columns that the model's transform would give them.
/// </param>
public sealed record FitTransformResult(IModel Model, IDataHandle TrainOutput);
