namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;

/// <summary>
/// What a network learned: the numbers of every weight and state, by name, such as <c>hidden.weights</c>. A matrix is
/// one row after another. They are for reading: a model does not change after it was trained.
/// </summary>
public sealed record NetworkParameters(IReadOnlyDictionary<string, IReadOnlyList<float>> Weights) : ILearnedParameters;
