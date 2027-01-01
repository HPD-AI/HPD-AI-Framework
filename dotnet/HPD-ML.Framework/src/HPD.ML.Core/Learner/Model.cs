namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Default IModel implementation. Immutable bundle of a scoring transform,
/// the learned parameters that produced it and what it takes and gives.
/// </summary>
public sealed record Model(ITransform Transform, ILearnedParameters Parameters, ModelContract? Contract) : IModel
{
    /// <summary>A model as a learner makes it: the contract is worked out from the data it was trained on.</summary>
    /// <param name="transform">What predicts.</param>
    /// <param name="parameters">What was learned.</param>
    /// <param name="trainedOn">The columns of the training data.</param>
    /// <param name="trainingOnly">Columns that only training reads, such as the label, although a step of the transform names them.</param>
    public Model(
        ITransform transform, ILearnedParameters parameters, DataSchema trainedOn, IReadOnlySet<string>? trainingOnly = null)
        : this(transform, parameters, ContractBuilder.Build(transform, trainedOn, trainingOnly))
    {
    }
}
