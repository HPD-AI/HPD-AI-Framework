namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;

/// <summary>
/// What a network learned: the numbers of every weight and state, by name, such as <c>hidden.weights</c>. A matrix is
/// one row after another.
/// </summary>
public sealed record NetworkParameters(IReadOnlyDictionary<string, float[]> Weights) : ILearnedParameters;
