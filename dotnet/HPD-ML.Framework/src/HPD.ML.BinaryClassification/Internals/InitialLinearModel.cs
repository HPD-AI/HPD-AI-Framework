namespace HPD.ML.BinaryClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Checks the InitialModel of a linear learner that continues from it.</summary>
internal static class InitialLinearModel
{
    /// <summary>
    /// The weights to continue from, or null without an InitialModel. Classifiers and regressions have the same
    /// parameters type, so the model's scoring transform tells them apart.
    /// </summary>
    /// <exception cref="NotSupportedException">The model is of another kind.</exception>
    public static LinearModelParameters? Get<TScoring>(
        LearnerInput input, ILearner learner, string kind, Func<TScoring, bool>? accepts = null) where TScoring : ITransform
    {
        if (input.InitialModel is not { } model)
            return null;

        return model.Parameters is LinearModelParameters parameters
            && Steps(model.Transform).OfType<TScoring>().Any(accepts ?? (_ => true))
                ? parameters
                : throw new NotSupportedException(
                    $"{learner.GetType().Name} can only continue from {kind}, but the model given (InitialModel, or from:) has " +
                    $"{model.Parameters.GetType().Name} and scores with {string.Join(", ", Steps(model.Transform).Select(t => t.GetType().Name))}. " +
                    "Pass such a model, or fit without one.");
    }

    /// <exception cref="InvalidOperationException">The model was trained on another number of features.</exception>
    public static void CheckFeatureCount(LinearModelParameters? initial, int featureCount, string featureColumn)
    {
        if (initial is not null && initial.FeatureCount != featureCount)
            throw new InvalidOperationException(
                $"The model to continue from (InitialModel, or from:) was trained on {initial.FeatureCount} features, but '{featureColumn}' has {featureCount}. " +
                "Prepare the data as for that model, or fit without it.");
    }

    private static IEnumerable<ITransform> Steps(ITransform transform)
        => transform is ComposedTransform composed ? composed.Transforms.SelectMany(Steps) : [transform];
}
