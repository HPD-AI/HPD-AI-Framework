namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// What the learners of a pipeline learned: one entry per learner step, in pipeline order.
/// A transform step learns nothing and has no entry. A nested pipeline is one entry, itself a
/// <see cref="PipelineParameters"/>.
/// </summary>
public sealed record PipelineParameters(IReadOnlyList<ILearnedParameters> Learners) : ILearnedParameters;
