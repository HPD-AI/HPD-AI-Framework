namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Abstractions;

public class MulticlassMetricsTransformTests
{
    [Fact]
    public void Apply_PerfectPredictions_FullAccuracy()
    {
        var data = TestHelper.MulticlassData(
            labels: [0, 1, 2],
            predicted: [0, 1, 2]);

        var transform = new MulticlassMetricsTransform();
        var metrics = transform.Apply(data);

        Assert.Equal(1.0, TestHelper.ReadMetric(metrics, "MicroAccuracy"), 1e-10);
        Assert.Equal(1.0, TestHelper.ReadMetric(metrics, "MacroAccuracy"), 1e-10);
    }

    [Fact]
    public void Apply_AllWrong_ZeroAccuracy()
    {
        var data = TestHelper.MulticlassData(
            labels: [0, 1, 2],
            predicted: [1, 2, 0]);

        var transform = new MulticlassMetricsTransform();
        var metrics = transform.Apply(data);

        Assert.Equal(0.0, TestHelper.ReadMetric(metrics, "MicroAccuracy"), 1e-10);
        Assert.Equal(0.0, TestHelper.ReadMetric(metrics, "MacroAccuracy"), 1e-10);
    }

    [Fact]
    public void Apply_ImbalancedClasses_MacroDiffersFromMicro()
    {
        // 4 class-0, 1 class-1; predict all as 0
        var data = TestHelper.MulticlassData(
            labels: [0, 0, 0, 0, 1],
            predicted: [0, 0, 0, 0, 0]);

        var transform = new MulticlassMetricsTransform();
        var metrics = transform.Apply(data);

        double micro = TestHelper.ReadMetric(metrics, "MicroAccuracy");
        double macro = TestHelper.ReadMetric(metrics, "MacroAccuracy");

        Assert.Equal(4.0 / 5.0, micro, 1e-10); // 4 correct out of 5
        Assert.Equal(0.5, macro, 1e-10); // (1.0 + 0.0) / 2
        Assert.True(macro < micro);
    }

    [Fact]
    public void Apply_WithScoreVectors_ComputesLogLoss()
    {
        var data = TestHelper.MulticlassData(
            labels: [0, 1],
            predicted: [0, 1],
            scores: [[0.9f, 0.1f], [0.2f, 0.8f]]);

        var transform = new MulticlassMetricsTransform();
        var metrics = transform.Apply(data);

        double logLoss = TestHelper.ReadMetric(metrics, "LogLoss");
        Assert.True(logLoss > 0, $"LogLoss should be > 0, got {logLoss}");
        Assert.True(double.IsFinite(logLoss));
    }

    [Fact]
    public void LogLoss_IsRight_IfAClassHasNoRows()
    {
        // log_loss of scikit-learn, with labels=[0, 1, 2], gives 0.4715646.
        var metrics = new MulticlassMetricsTransform().Apply(TestHelper.MulticlassData(
            labels: [1, 2, 2],
            predicted: [1, 2, 1],
            scores: [[0.05f, 0.9f, 0.05f], [0.05f, 0.05f, 0.9f], [0.2f, 0.5f, 0.3f]]));

        double logLoss = TestHelper.ReadMetric(metrics, "LogLoss");
        Assert.Equal(-(2 * Math.Log(0.9) + Math.Log(0.3)) / 3, logLoss, 1e-6);
        double usual = -(Math.Log(1 / 3.0) + 2 * Math.Log(2 / 3.0)) / 3; // of always giving the share of each class
        Assert.Equal(1 - logLoss / usual, TestHelper.ReadMetric(metrics, "LogLossReduction"), 1e-6);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(-1)] // what ValueToKey gives for a value that it does not know
    public void LogLoss_CountsAClassThatTheModelDoesNotKnow_AsAMistake(int unknown)
    {
        var metrics = new MulticlassMetricsTransform().Apply(TestHelper.MulticlassData(
            labels: [0, unknown], predicted: [0, 1], scores: [[0.9f, 0.1f], [0.1f, 0.9f]]));

        Assert.Equal(-(Math.Log(0.9) + Math.Log(1e-15)) / 2, TestHelper.ReadMetric(metrics, "LogLoss"), 1e-5);
    }

    [Fact]
    public void LogLoss_NeedsTheProbabilitiesOfEveryRow_OrOfNone()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new MulticlassMetricsTransform().Apply(TestHelper.Data(
            ("Label", new[] { 0, 1 }), ("PredictedLabel", new[] { 0, 1 }), ("Score", new float[]?[] { [0.9f, 0.1f], null }))));
        Assert.StartsWith("Row 1 of 'Score' has no list of probabilities", error.Message);
    }

    [Fact]
    public void Apply_WithoutScoreVectors_LogLossIsNotAvailable()
    {
        // Pass null score arrays
        var data = TestHelper.Data(
            ("Label", new int[] { 0, 1 }),
            ("PredictedLabel", new int[] { 0, 1 }),
            ("Score", new int[] { 0, 0 })); // not float[], won't parse

        var transform = new MulticlassMetricsTransform();
        var metrics = transform.Apply(data);

        Assert.Equal(1, TestHelper.ReadMetric(metrics, "MicroAccuracy"));
        Assert.Equal(double.NaN, TestHelper.ReadMetric(metrics, "LogLoss"));
        Assert.Equal(double.NaN, TestHelper.ReadMetric(metrics, "LogLossReduction"));
    }

    [Fact]
    public void GetOutputSchema_HasAllColumns()
    {
        var transform = new MulticlassMetricsTransform();
        var schema = transform.GetOutputSchema(
            new DataSchema(new DataField("dummy", DataType.Float32)));

        foreach (var name in new[] { "MicroAccuracy", "MacroAccuracy", "LogLoss", "LogLossReduction" })
            Assert.NotNull(schema.Find(name));
    }

    [Fact]
    public void Apply_SingleClass_HandlesGracefully()
    {
        var data = TestHelper.MulticlassData(
            labels: [1, 1, 1],
            predicted: [1, 1, 1]);

        var transform = new MulticlassMetricsTransform();
        var metrics = transform.Apply(data);

        Assert.Equal(1.0, TestHelper.ReadMetric(metrics, "MicroAccuracy"), 1e-10);
    }

    [Fact]
    public void Apply_FloatLabelsAndUintPredictions_Match()
    {
        var data = TestHelper.Data(("Label", new[] { 0f, 1f, 2f, 1f }),
            ("PredictedLabel", new[] { 0u, 1u, 2u, 2u }), ("Score", new float[4][]));

        var metrics = new MulticlassMetricsTransform().Apply(data);

        Assert.Equal(0.75, TestHelper.ReadMetric(metrics, "MicroAccuracy"), 1e-10);
    }
}
