namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.LightGBM;

/// <summary>
/// Score is a raw margin, Probability is in [0, 1], PredictedLabel is the model's decision.
/// </summary>
public class BinaryScoreProbabilityContractTests
{
    // Logits 0.2 and 0.3 are below 0.5 while their probabilities are above it.
    private static readonly bool[] Labels = [true, true, false, false];
    private static readonly double[] Logits = [0.2, 2, 0.3, -1];

    private static IDataHandle ModelOutput() => TestHelper.Data(
        ("Label", Labels),
        ("Score", Logits),
        ("Probability", Logits.Select(s => 1 / (1 + Math.Exp(-s))).ToArray()),
        ("PredictedLabel", Logits.Select(s => s >= 0).ToArray()));

    [Fact]
    public void Default_ThresholdedMetricsFollowModelDecisions()
    {
        var metrics = ITransform.BinaryClassificationMetrics().Apply(ModelOutput());

        // tp=2, fp=1, tn=1, fn=0
        Assert.Equal(0.75, TestHelper.ReadMetric(metrics, "Accuracy"), 1e-10);
        Assert.Equal(2.0 / 3.0, TestHelper.ReadMetric(metrics, "Precision"), 1e-10);
        Assert.Equal(2.0 / 3.0, TestHelper.ReadMetric(metrics, "PositivePrecision"), 1e-10);
        Assert.Equal(1.0, TestHelper.ReadMetric(metrics, "Recall"), 1e-10);
        Assert.Equal(1.0, TestHelper.ReadMetric(metrics, "PositiveRecall"), 1e-10);
        Assert.Equal(0.8, TestHelper.ReadMetric(metrics, "F1Score"), 1e-10);
        Assert.Equal(1.0, TestHelper.ReadMetric(metrics, "NegativePrecision"), 1e-10);
        Assert.Equal(0.5, TestHelper.ReadMetric(metrics, "NegativeRecall"), 1e-10);
    }

    [Fact]
    public void Default_PredictedLabelDisagreesWithProbability_PredictedLabelWins()
    {
        // As after Platt scaling, or a model with its own decision threshold.
        var data = TestHelper.Data(
            ("Label", new[] { true, false }),
            ("Score", new[] { 0.3, -1 }),
            ("Probability", new[] { 0.4, 0.3 }),
            ("PredictedLabel", new[] { true, false }));

        var metrics = ITransform.BinaryClassificationMetrics().Apply(data);

        Assert.Equal(1.0, TestHelper.ReadMetric(metrics, "Accuracy"), 1e-10);
    }

    [Fact]
    public void ExplicitThreshold_AppliesToProbability()
    {
        // Probabilities are about 0.55, 0.88, 0.57, 0.27: at 0.56 only rows 1 and 2 are positive.
        var metrics = ITransform.BinaryClassificationMetrics(threshold: 0.56).Apply(ModelOutput());

        Assert.Equal(0.5, TestHelper.ReadMetric(metrics, "Accuracy"), 1e-10);
        Assert.Equal(0.5, TestHelper.ReadMetric(metrics, "Precision"), 1e-10);
        Assert.Equal(0.5, TestHelper.ReadMetric(metrics, "Recall"), 1e-10);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void ExplicitThreshold_OutsideUnitInterval_Throws(double threshold)
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => ITransform.BinaryClassificationMetrics(threshold: threshold));

    [Fact]
    public void LogLoss_UsesProbability()
    {
        var metrics = ITransform.BinaryClassificationMetrics().Apply(TestHelper.Data(
            ("Label", new[] { true, false }),
            ("Score", new[] { 3.0, -2.0 }),
            ("Probability", new[] { 0.8, 0.25 }),
            ("PredictedLabel", new[] { true, false })));

        // -(ln 0.8 + ln 0.75) / 2 = (0.2231435513 + 0.2876820724) / 2; baseline = ln 2
        Assert.Equal(0.2554128119, TestHelper.ReadMetric(metrics, "LogLoss"), 1e-9);
        Assert.Equal(1 - 0.2554128119 / 0.6931471806,
            TestHelper.ReadMetric(metrics, "LogLossReduction"), 1e-9);
    }

    [Theory]
    [InlineData("Score")]
    [InlineData("Probability")] // scores below lie in [0, 1], which does not make them probabilities
    [InlineData("PredictedLabel")]
    public void MissingColumn_Throws(string missing)
    {
        var columns = new (string Name, Array Values)[]
        {
            ("Label", new[] { true, false }),
            ("Score", new[] { 0.9, 0.1 }),
            ("Probability", new[] { 0.7, 0.5 }),
            ("PredictedLabel", new[] { true, false })
        };
        var data = TestHelper.Data(columns.Where(c => c.Name != missing).ToArray());

        var ex = Assert.Throws<InvalidOperationException>(
            () => ITransform.BinaryClassificationMetrics().Apply(data));

        Assert.Contains($"'{missing}'", ex.Message);
    }

    /// <summary>A model that finds odd rows has a score and a decision, but no probability.</summary>
    [Fact]
    public void NoProbabilityColumn_MeasuresTheRest()
    {
        var with = ModelOutput().BinaryMetrics();
        var data = TestHelper.Data(
            ("Label", Labels), ("Score", Logits), ("PredictedLabel", Logits.Select(s => s >= 0).ToArray()));
        var without = data.BinaryMetrics(probabilityColumn: null);

        Assert.True(double.IsNaN(without.LogLoss) && double.IsNaN(without.LogLossReduction));
        Assert.Equal(
            (with.AUC, with.Accuracy, with.F1Score, with.Precision, with.Recall, with.NegativePrecision, with.NegativeRecall),
            (without.AUC, without.Accuracy, without.F1Score, without.Precision, without.Recall, without.NegativePrecision, without.NegativeRecall));

        Assert.Contains("probabilityColumn: null", Assert.Throws<InvalidOperationException>(() => data.BinaryMetrics()).Message);
        Assert.Throws<ArgumentException>(() => ITransform.BinaryClassificationMetrics(probabilityColumn: null, threshold: 0.5));
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(-0.1)]
    [InlineData(double.NaN)]
    public void ProbabilityOutsideUnitInterval_Throws(double probability)
    {
        var data = TestHelper.Data(
            ("Label", new[] { true }),
            ("Score", new[] { 0.7 }),
            ("Probability", new[] { probability }),
            ("PredictedLabel", new[] { true }));

        Assert.Throws<InvalidOperationException>(
            () => ITransform.BinaryClassificationMetrics().Apply(data));
    }

    [Fact]
    public void Auc_RanksOnScore_AndIsInvariantToMonotonicRescaling()
    {
        // Probability is constant, so only Score can produce this ranking: 3 of 4 pairs ordered.
        static double Auc(Func<double, double> rescale) => TestHelper.ReadMetric(
            ITransform.BinaryClassificationMetrics().Apply(TestHelper.Data(
                ("Label", new[] { true, true, false, false }),
                ("Score", new[] { 4.0, -1.0, 2.0, -3.0 }.Select(rescale).ToArray()),
                ("Probability", new[] { 0.5, 0.5, 0.5, 0.5 }),
                ("PredictedLabel", new[] { true, true, true, true }))),
            "AUC");

        Assert.Equal(0.75, Auc(s => s), 1e-10);
        Assert.Equal(0.75, Auc(s => 100 * s - 7), 1e-10);
        Assert.Equal(0.75, Auc(s => 1 / (1 + Math.Exp(-s))), 1e-10);
    }

    [Theory]
    [InlineData("linear", false)]
    [InlineData("linear", true)]
    [InlineData("calibrated", false)]
    [InlineData("calibrated", true)]
    [InlineData("lightgbm", false)]
    [InlineData("lightgbm", true)]
    public void Default_BuiltInScorerOutput_MatchesEmittedColumns(string model, bool materialize)
    {
        var data = TestHelper.Data(
            ("Features", new float[][] { [0.2f], [2f], [0.3f], [-1f] }),
            ("Label", Labels));

        IDataHandle predictions = model == "lightgbm"
            ? new TreeEnsembleScoringTransform(
                // x <= 1 scores 0.3 (a positive decision, below 0.5), otherwise 2.
                new TreeEnsembleParameters(new TreeEnsemble([new RegressionTree(
                    2, [0], [1.0], [~0], [~1], [false], [null], [MissingValueRoute.NaNAsZero], [0.3, 2.0])], bias: 0)),
                "Features",
                TreeEnsembleScoringTransform.OutputMode.BinaryClassification).Apply(data)
            : new LinearScoringTransform(new LinearModelParameters([1.0], 0)).Apply(data);
        if (model == "calibrated")
            predictions = new CalibratorTransform(-0.5, 0.4).Apply(predictions);
        if (materialize)
            predictions = predictions.Materialize(); // columns become float[], read through Row

        double correct = 0, logLoss = 0;
        using (var cursor = predictions.GetCursor(["Label", "Probability", "PredictedLabel"]))
        {
            while (cursor.MoveNext())
            {
                bool label = cursor.Current.GetValue<bool>("Label");
                double p = cursor.Current.GetValue<float>("Probability");
                if (cursor.Current.GetValue<bool>("PredictedLabel") == label) correct++;
                logLoss -= Math.Log(label ? p : 1 - p);
            }
        }

        var metrics = ITransform.BinaryClassificationMetrics().Apply(predictions);

        Assert.Equal(correct / Labels.Length, TestHelper.ReadMetric(metrics, "Accuracy"), 1e-10);
        Assert.Equal(0.75, TestHelper.ReadMetric(metrics, "AUC"), 1e-10);
        Assert.Equal(logLoss / Labels.Length, TestHelper.ReadMetric(metrics, "LogLoss"), 1e-9);
    }
}
