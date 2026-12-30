namespace HPD.ML.BinaryClassification.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class CalibratorSharedSchemaTests
{
    private static float Probability(IDataHandle rows, string score)
    {
        var chosen = ColumnSelectTransform.Keep("Probability").Apply(new CalibratorTransform(-1, 0, score).Apply(rows));
        using var cursor = chosen.Materialize().GetCursor(["Probability"]);
        Assert.True(cursor.MoveNext());
        return cursor.Current.GetValue<float>("Probability");
    }

    /// <summary>Both give their input's schema back, and read different columns of it.</summary>
    [Fact]
    public void TwoCalibrators_OfTheSameRows_EachReadTheirOwnScore()
    {
        var rows = InMemoryDataHandle.FromColumns(
            ("ScoreA", new[] { -2f }), ("ScoreB", new[] { 2f }),
            ("Probability", new[] { 0f }), ("PredictedLabel", new[] { false }));

        float a = Probability(rows, "ScoreA");
        float b = Probability(rows, "ScoreB");

        Assert.Equal(1f, a + b, 3);
        Assert.NotEqual(a, b);
    }
}
