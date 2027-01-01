namespace HPD.ML.MulticlassClassification.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class MissingValueTests
{
    [Fact]
    public void AGapInAFeature_IsRefused_InTrainingAndScoring()
    {
        int[] labels = [0, 1, 0, 1];
        var whole = Table.From(("Features", new float[][] { [1, 0], [0, 1], [1, 0.5f], [0.5f, 1] }), ("Label", labels));
        var gap = Table.From(("Features", new float?[][] { [1, 0], [0, 1], [1, null], [0.5f, 1] }), ("Label", labels));

        foreach (var learner in new[] { ILearner.NaiveBayes(), ILearner.MulticlassLogisticRegression() })
        {
            const string message = "Row 2 of 'Features' has no value at place 1.";
            Assert.StartsWith(message, Assert.Throws<InvalidOperationException>(() => learner.Fit(new LearnerInput(gap))).Message);
            var model = learner.Fit(new LearnerInput(whole));
            Assert.StartsWith(message, Assert.Throws<InvalidOperationException>(() => model.Transform.Apply(gap).ToTable()).Message);
        }
    }
}
