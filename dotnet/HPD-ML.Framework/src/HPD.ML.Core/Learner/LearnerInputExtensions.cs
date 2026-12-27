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

    /// <summary>
    /// For a learner with a label. A label named like a column that the learner adds, such as Score, would be
    /// hidden by the prediction, and metrics would compare the prediction with itself: a perfect result.
    /// </summary>
    /// <exception cref="InvalidOperationException">The learner adds a column with the name of the label.</exception>
    public static void RefuseLabelNamedLikeOutput(this LearnerInput input, ILearner learner, string labelColumn)
    {
        // Without the label in the input, a column with its name can only come from the learner.
        var others = new Schema([.. input.TrainData.Schema.Columns.Where(c => c.Name != labelColumn)]);
        if (learner.GetOutputSchema(others).FindByName(labelColumn) is not null)
            throw new InvalidOperationException(
                $"The label column '{labelColumn}' has the name of a column that {learner.GetType().Name} adds, so its " +
                "prediction would hide the label. Rename the label before this step, as in " +
                $"new ColumnRenameTransform(\"{labelColumn}\", \"Actual{labelColumn}\").");
    }
}
