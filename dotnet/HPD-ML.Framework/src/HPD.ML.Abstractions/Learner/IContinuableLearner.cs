namespace HPD.ML.Abstractions;

/// <summary>
/// A learner that trains a model further: given an <see cref="LearnerInput.InitialModel"/>, it starts from what that model
/// learned instead of from nothing.
/// </summary>
public interface IContinuableLearner : ILearner
{
    /// <summary>False for a pipeline whose last learner cannot.</summary>
    bool CanContinue => true;
}
