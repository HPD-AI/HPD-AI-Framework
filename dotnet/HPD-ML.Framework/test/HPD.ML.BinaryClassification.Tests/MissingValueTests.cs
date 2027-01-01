namespace HPD.ML.BinaryClassification.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A gap in a feature or a score was once read as a number. Gaps in labels are in <see cref="LabelTests"/>.</summary>
public class MissingValueTests
{
    private static readonly ILearner[] Learners =
        [ILearner.LogisticRegression(), ILearner.Sdca(), ILearner.LinearSvm(), ILearner.AveragedPerceptron()];

    [Fact]
    public void AGapInAFeature_IsRefused_ByEveryLearner()
    {
        var data = Table.From(("Features", new float?[][] { [1], [null], [3] }), ("Label", new[] { true, false, true }));

        Assert.All(Learners, learner => Assert.StartsWith("Row 1 of 'Features' has no value",
            Assert.Throws<InvalidOperationException>(() => learner.Fit(new LearnerInput(data))).Message));
    }

    [Fact]
    public void AGapInAScoreOrARowToScore_IsRefused()
    {
        var scored = Table.From(("Score", new float?[] { 1, null }), ("Label", new[] { true, false }), ("Probability", new float[2]));

        Assert.StartsWith("Row 1 of 'Score' has no value.",
            Assert.Throws<InvalidOperationException>(() => CalibratorTransform.Fit(scored)).Message);
        Assert.StartsWith("Row 1 of 'Score' has no value.",
            Assert.Throws<InvalidOperationException>(() => new CalibratorTransform(-1, 0).Apply(scored).ToTable()).Message);
        var linear = new LinearScoringTransform(new LinearModelParameters([1], 0));
        Assert.StartsWith("Row 1 of 'Features' has no value.", Assert.Throws<InvalidOperationException>(
            () => linear.Apply(Table.From(("Features", new float?[] { 1, null }))).ToTable()).Message);
    }
}
