namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;

/// <summary>What a PCA learned. The most important component comes first.</summary>
/// <param name="Mean">The average of each input value, which is subtracted first.</param>
/// <param name="Components">
/// One array per component, with one weight per input value. Each has length 1 and stands at a right angle to the
/// others. Its largest weight is positive.
/// </param>
/// <param name="ExplainedVariance">How much the rows vary along each component.</param>
/// <param name="ExplainedVarianceRatio">The same as a share, from 0 to 1, of how much the rows vary in total.</param>
public sealed record PcaParameters(
    double[] Mean, double[][] Components, double[] ExplainedVariance, double[] ExplainedVarianceRatio) : ILearnedParameters;
