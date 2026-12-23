namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>Checks for learners to make before they read any data.</summary>
public static class LearnerInputExtensions
{
    /// <summary>
    /// For a learner that always starts afresh. Ignoring an InitialModel would drop what it learned without a word.
    /// </summary>
    /// <exception cref="NotSupportedException">There is an InitialModel.</exception>
    public static void RefuseInitialModel(this LearnerInput input, ILearner learner)
    {
        if (input.InitialModel is not null)
            throw new NotSupportedException(
                $"{learner.GetType().Name} cannot continue training from an existing model (InitialModel, or from:). " +
                "Fit without one, on all the data.");
    }
}
