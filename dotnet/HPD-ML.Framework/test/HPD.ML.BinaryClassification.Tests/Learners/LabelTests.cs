namespace HPD.ML.BinaryClassification.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Every number but 0 once counted as yes, so that labels of -1 and 1 were all yes, and nobody was told.</summary>
public class LabelTests
{
    private static readonly ILearner[] Learners =
        [ILearner.LogisticRegression(), ILearner.Sdca(), ILearner.LinearSvm(), ILearner.AveragedPerceptron()];

    private static IDataHandle Rows(Array labels)
        => Table.From(("Features", Enumerable.Range(0, labels.Length).Select(i => new[] { i / 10f }).ToArray()), ("Label", labels));

    public static TheoryData<Array, int, string> Wrong() => new()
    {
        { new[] { 1, 0, -1, 1 }, 2, "-1" },
        { new[] { 1, 0, 2, 1 }, 2, "2" },
        { new[] { 1, 0, 0.5f, 1 }, 2, "0.5" },
        { new[] { 1, 0, double.NaN, 1 }, 2, "NaN" },
        { new bool?[] { true, false, null, true }, 2, "missing" },
        { new[] { "true", "false", "true", "true" }, 0, "the text 'true'" },
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    public void OtherLabels_AreAnErrorThatNamesTheRow(Array labels, int row, string shown)
    {
        string expected = $"Row {row} of 'Label' is {shown}, but yes or no is true or false, or 1 or 0.";
        Assert.All(Learners, l => Assert.StartsWith(expected, Assert.Throws<InvalidOperationException>(() => l.Fit(Rows(labels))).Message));

        var scored = Table.From(("Score", new[] { 1f, 2, 3, 4 }), ("Label", labels));
        Assert.StartsWith(expected, Assert.Throws<InvalidOperationException>(() => CalibratorTransform.Fit(scored)).Message);
    }

    [Theory]
    [InlineData(true, "yes")]
    [InlineData(false, "no")]
    public void OnlyOneKindOfRows_IsAnError(bool label, string shown)
        => Assert.All(Learners, l => Assert.StartsWith($"Every row of the label 'Label' is {shown}.",
            Assert.Throws<InvalidOperationException>(() => l.Fit(Rows(new[] { label, label, label }))).Message));

    [Fact]
    public void EveryWayToWriteYesAndNo_GivesTheSameModel()
    {
        bool[] yes = [.. Enumerable.Range(0, 20).Select(i => i > 9)];
        Array[] ways = [yes, Array.ConvertAll(yes, y => y ? 1 : 0), Array.ConvertAll(yes, y => y ? 1f : 0), Array.ConvertAll(yes, y => y ? 1L : 0),
            Array.ConvertAll(yes, y => (byte)(y ? 1 : 0)), Array.ConvertAll(yes, y => y ? 1m : 0)];

        double[] weights = [.. ways.Select(w => ((LinearModelParameters)ILearner.LogisticRegression().Fit(Rows(w)).Parameters).Weights[0])];
        Assert.True(weights[0] > 0);
        Assert.All(weights, w => Assert.Equal(weights[0], w));
    }
}
