namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A gap in a feature is missing to the trees. A gap in a label or a weight is refused.</summary>
public class MissingValueTests
{
    private static readonly LightGbmOptions Options = TrainingData.Options(LightGbmObjective.Regression, 20) with { MinDataInLeaf = 2 };

    private static readonly float?[][] Gaps = [.. Enumerable.Range(0, 200).Select(i => new float?[] { i % 5 == 0 ? null : i % 5, i % 3 })];
    private static readonly float[][] NaNs = [.. Gaps.Select(row => row.Select(v => v ?? float.NaN).ToArray())];
    private static readonly float[] Labels = [.. Enumerable.Range(0, 200).Select(i => i % 5 == 0 ? 20f : i % 3)];

    [NativeFact]
    public void AGapInAFeature_IsTheSameAsNaN_InTrainingAndScoring()
    {
        float[] Scores(Array features)
        {
            var data = Table.From(("Features", features), ("Label", Labels));
            var model = new LightGbmLearner(options: Options).Fit(new LearnerInput(data));
            return model.Transform.Apply(data).ReadSingles("Score");
        }

        var scores = Scores(Gaps);
        Assert.Equal(Scores(NaNs), scores);
        Assert.True(scores[0] > scores[1] + 5); // the trees learned what a gap says
    }

    [Theory]
    [InlineData("Label")]
    [InlineData("W")]
    public void AGapInALabelOrAWeight_IsRefused(string column)
    {
        float?[] gap = [1, null, 1];
        var data = Table.From(
            ("Features", new float[][] { [1], [2], [3] }),
            ("Label", column == "Label" ? gap : [1, 2, 3]),
            ("W", column == "W" ? gap : [1, 1, 1]));

        Assert.StartsWith($"Row 1 of '{column}' has no value.", Assert.Throws<InvalidOperationException>(
            () => DatasetBuilder.Materialize(data, "Features", "Label", "W", null)).Message);
    }
}
