namespace HPD.ML.Regression.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A gap was once read as a number. Now it is refused, with the column and the row.</summary>
public class MissingValueTests
{
    private static readonly ILearner[] Learners =
        [ILearner.OrdinaryLeastSquares(), ILearner.SdcaRegression(), ILearner.OnlineGradientDescent(), ILearner.PoissonRegression()];

    private static readonly float[][] Whole = [[1, 2], [3, 4], [5, 6]];
    private static readonly float[] Labels = [1, 2, 3];

    public static TheoryData<Array, Array, string> Gaps() => new()
    {
        { new float[]?[] { [1, 2], null, [5, 6] }, Labels, "Row 1 of 'Features' has no value." },
        { new float?[][] { [1, 2], [3, 4], [5, null] }, Labels, "Row 2 of 'Features' has no value at place 1." },
        { new int?[] { 1, null, 3 }, Labels, "Row 1 of 'Features' has no value." },
        { Whole, new float?[] { 1, 2, null }, "Row 2 of 'Label' has no value." },
    };

    [Theory]
    [MemberData(nameof(Gaps))]
    public void AGap_IsRefused_ByEveryLearner(Array features, Array labels, string message)
        => Assert.All(Learners, learner => Assert.StartsWith(message, Assert.Throws<InvalidOperationException>(
            () => learner.Fit(new LearnerInput(Table.From(("Features", features), ("Label", labels))))).Message));

    [Fact]
    public void AGapInARowToScore_IsRefused()
    {
        var model = ILearner.OrdinaryLeastSquares().Fit(new LearnerInput(Table.From(("Features", Whole), ("Label", Labels))));
        var rows = Table.From(("Features", new float?[][] { [1, 2], [null, 4] }));

        Assert.StartsWith("Row 1 of 'Features' has no value at place 0.",
            Assert.Throws<InvalidOperationException>(() => model.Transform.Apply(rows).ToTable()).Message);
    }

    /// <summary>The row is named as it was where it came from, not as it is numbered in a batch or after a filter.</summary>
    [Fact]
    public void AGapFarDown_IsNamedByItsRow()
    {
        float?[] x = [.. Enumerable.Range(0, 10_000).Select(i => (float?)i)];
        x[9000] = null;
        var data = Table.From(("Features", x), ("Label", new float[10_000])).Where(new ColumnName<float>("Label") < 1f);

        Assert.StartsWith("Row 9000 of 'Features' has no value.", Assert.Throws<InvalidOperationException>(
            () => ILearner.OnlineGradientDescent().Fit(new LearnerInput(data))).Message);
    }
}
