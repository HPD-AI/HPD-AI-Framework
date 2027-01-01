namespace HPD.ML.AnomalyDetection.Tests;

using HPD.ML.Abstractions;

public class MissingValueTests
{
    [Fact]
    public void AGap_IsRefused_InTrainingAndScoring()
    {
        var whole = TestHelper.Table([1, 2], [2, 3], [3, 4]);
        var gap = TestHelper.Data(("Features", new float?[][] { [1, 2], [null, 3] }));
        const string message = "Row 1 of 'Features' has no value at place 0.";

        Assert.StartsWith(message, Assert.Throws<InvalidOperationException>(() => gap.Fit()).Message);
        var model = whole.Fit();
        Assert.StartsWith(message, Assert.Throws<InvalidOperationException>(() => model.Scores(gap)).Message);
        Assert.StartsWith("Row 1 of 'X' has no value.", Assert.Throws<InvalidOperationException>(
            () => TestHelper.Data(("X", new int?[] { 1, null })).Fit(column: "X")).Message);
    }
}
