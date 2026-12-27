namespace HPD.ML.BinaryClassification.Tests;

using HPD.ML.Abstractions;

/// <summary>Checks the direction, optimality and robustness of the Platt fit, and label consistency.</summary>
public class CalibratorCorrectnessTests
{
    private static IDataHandle Scored(float[] scores, bool[] labels)
        => TestHelper.Data(
            ("Score", scores),
            ("Probability", new float[scores.Length]),
            ("PredictedLabel", scores.Select(s => s >= 0).ToArray()),
            ("Label", labels));

    private static (float[] Scores, bool[] Labels) Noisy(int n, double slope, double shift, int seed = 11)
    {
        var rng = new Random(seed);
        var s = new float[n];
        var y = new bool[n];
        for (int i = 0; i < n; i++)
        {
            s[i] = (float)(rng.NextDouble() * 10 - 5);
            y[i] = rng.NextDouble() < 1 / (1 + Math.Exp(-(slope * s[i] + shift)));
        }
        return (s, y);
    }

    private static void AssertLabelsMatch(IDataHandle result, double threshold = 0.5)
    {
        var probs = TestHelper.CollectFloat(result, "Probability");
        var labels = TestHelper.CollectBool(result, "PredictedLabel");
        for (int i = 0; i < probs.Count; i++)
            Assert.True(probs[i] >= threshold == labels[i], $"Label was {labels[i]} at probability {probs[i]}");
    }

    private static void AssertIncreasing(List<float> scores, List<float> probs)
    {
        var sorted = scores.Zip(probs).OrderBy(t => t.First).ToList();
        for (int i = 1; i < sorted.Count; i++)
            Assert.True(sorted[i].Second >= sorted[i - 1].Second,
                $"P({sorted[i].First})={sorted[i].Second} < P({sorted[i - 1].First})={sorted[i - 1].Second}");
        Assert.True(sorted[^1].Second > sorted[0].Second, "Probability was constant");
    }

    [Theory]
    [InlineData(new[] { 3f, 2f, 1f, -1f, -2f, -3f }, new[] { true, true, true, false, false, false })]
    [InlineData(new[] { 5000f, 4000f, -4000f, -5000f }, new[] { true, true, false, false })]
    [InlineData(new[] { 1f, -1f }, new[] { true, false })]
    [InlineData(new[] { 1e-4f, -1e-4f }, new[] { true, false })]
    [InlineData(new[] { 100.5f, 100.25f, 100f, 99.75f }, new[] { true, true, false, false })]
    public void Fit_SeparableData_ProbabilityIncreasesWithScore(float[] scores, bool[] labels)
    {
        var result = CalibratorTransform.Fit(Scored(scores, labels)).Apply(Scored(scores, labels));

        AssertIncreasing([.. scores], TestHelper.CollectFloat(result, "Probability"));
        Assert.Equal(1.0, TestHelper.Accuracy(result));
        AssertLabelsMatch(result);
    }

    [Theory]
    [InlineData(1.5, 0.0)]
    [InlineData(0.5, -1.0)]
    [InlineData(4.0, 3.0)]
    public void Fit_ReachesMaximumLikelihood(double slope, double shift)
    {
        var (scores, labels) = Noisy(500, slope, shift);
        var data = Scored(scores, labels);
        var probs = TestHelper.CollectFloat(CalibratorTransform.Fit(data).Apply(data), "Probability");
        AssertIncreasing([.. scores], probs);

        // The loss is convex, so zero gradient means the fit is the global optimum.
        int nPos = labels.Count(l => l);
        double hi = (nPos + 1.0) / (nPos + 2.0), lo = 1.0 / (labels.Length - nPos + 2.0);
        double gA = 0, gB = 0;
        for (int i = 0; i < scores.Length; i++)
        {
            double d = (labels[i] ? hi : lo) - probs[i];
            gA += scores[i] * d;
            gB += d;
        }
        Assert.Equal(0, gA / scores.Length, 1e-6);
        Assert.Equal(0, gB / scores.Length, 1e-6);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Fit_SingleClass_ReturnsSmoothedPrior(bool label)
    {
        var data = Scored([1f, 2f, 3f], [label, label, label]);
        var result = CalibratorTransform.Fit(data).Apply(data);

        // (3+1)/(3+2) for positives, 1/(3+2) for negatives: no evidence for any slope.
        Assert.All(TestHelper.CollectFloat(result, "Probability"), p => Assert.Equal(label ? 0.8f : 0.2f, p, 1e-5f));
        AssertLabelsMatch(result);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.1f)]
    [InlineData(12345.678f)]
    public void Fit_ConstantScores_ReturnsAverageTarget(float score)
    {
        var data = Scored([score, score, score, score], [true, true, true, false]);
        var probs = TestHelper.CollectFloat(CalibratorTransform.Fit(data).Apply(data), "Probability");

        Assert.All(probs, p => Assert.Equal((3 * 0.8 + 1.0 / 3) / 4, p, 1e-5));
    }

    [Fact]
    public void Fit_NoRows_KeepsPlainSigmoid()
    {
        var result = CalibratorTransform.Fit(Scored([], [])).Apply(Scored([-2f, 0f, 2f], [false, true, true]));
        var probs = TestHelper.CollectFloat(result, "Probability");

        Assert.Equal(1 / (1 + Math.Exp(2)), probs[0], 1e-6);
        Assert.Equal(0.5, probs[1], 1e-6);
        Assert.Equal(1 / (1 + Math.Exp(-2)), probs[2], 1e-6);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.9)]
    public void Apply_RecomputesPredictedLabelFromCalibratedProbability(double threshold)
    {
        // P = sigmoid(score - 3), so the 0.5 boundary moves from score 0 to score 3.
        var data = Scored([-1f, 1f, 2.9f, 3f, 3.5f, 9f], new bool[6]);
        var result = new CalibratorTransform(-1, 3, threshold: threshold).Apply(data);

        AssertLabelsMatch(result, threshold);
        Assert.False(TestHelper.CollectBool(result, "PredictedLabel")[1]);
        Assert.True(TestHelper.CollectBool(result, "PredictedLabel")[5]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CalibratedLearners_AreMonotonicConsistentAndAccurate(bool svm)
    {
        var train = TestHelper.LinearSeparableData(n: 200, seed: 1);
        var validation = TestHelper.LinearSeparableData(n: 200, seed: 2);
        var test = TestHelper.LinearSeparableData(n: 200, seed: 3);
        ILearner learner = svm
            ? new LinearSvmLearner(options: new LinearSvmOptions { Seed = 42 })
            : new AveragedPerceptronLearner();

        var result = learner.Fit(new LearnerInput(train, ValidationData: validation)).Transform.Apply(test);

        AssertIncreasing(TestHelper.CollectFloat(result, "Score"), TestHelper.CollectFloat(result, "Probability"));
        AssertLabelsMatch(result);
        Assert.True(TestHelper.Accuracy(result) > 0.9, $"Accuracy was {TestHelper.Accuracy(result)}");
    }
}
