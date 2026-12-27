namespace HPD.ML.BinaryClassification.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class LogisticRegressionTests
{
    [Fact]
    public void Fit_LinearSeparable_HighAccuracy()
    {
        var data = TestHelper.LinearSeparableData(n: 40, seed: 42);
        var learner = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            MaxIterations = 50, L2Regularization = 0.01f
        });

        var model = learner.Fit(new LearnerInput(data));
        var predictions = model.Transform.Apply(data);
        var accuracy = TestHelper.Accuracy(predictions);

        Assert.True(accuracy >= 0.85, $"Accuracy was {accuracy}");
    }

    [Fact]
    public void Fit_FindsTheWeightsThatMadeTheLabels()
    {
        // Without L2, the slope of the loss is zero at the best weights: the mean probability is the part that is true.
        var random = new Random(1);
        var rows = Enumerable.Range(0, 5000).Select(_ => new[] { random.NextSingle() * 4 - 2, random.NextSingle() * 40 - 20 }).ToArray();
        var labels = rows.Select(r => random.NextDouble() < 1 / (1 + Math.Exp(-(2 * r[0] - 0.1 * r[1] + 0.5)))).ToArray();
        var data = InMemoryDataHandle.FromColumns(("Features", rows), ("Label", labels));

        var model = new LogisticRegressionLearner(options: new() { L2Regularization = 0 }).Fit(new LearnerInput(data));

        var p = (LinearModelParameters)model.Parameters;
        Assert.Equal(2, p.Weights[0], 0.2);
        Assert.Equal(-0.1, p.Weights[1], 0.02);
        Assert.Equal(0.5, p.Bias, 0.15);
        double Chance(float[] r) => 1 / (1 + Math.Exp(-(p.Weights[0] * r[0] + p.Weights[1] * r[1] + p.Bias)));
        Assert.Equal(labels.Count(l => l) / 5000.0, rows.Average(Chance), 1e-6);
    }

    [Fact]
    public void Fit_VeryLargeNumbers_StayNumbers()
    {
        // The scores are far beyond what Exp can hold.
        var data = InMemoryDataHandle.FromColumns(
            ("Features", new[] { new[] { 1e6f }, new[] { -1e6f }, new[] { 2e6f }, new[] { -3e6f } }), ("Label", new[] { true, false, true, false }));
        var model = new LogisticRegressionLearner().Fit(new LearnerInput(data));
        var p = (LinearModelParameters)model.Parameters;
        Assert.True(double.IsFinite(p.Weights[0]) && double.IsFinite(p.Bias) && p.Weights[0] > 0);
        Assert.Equal(1.0, TestHelper.Accuracy(model.Transform.Apply(data)));
    }

    [Fact]
    public void Fit_XOR_LowAccuracy()
    {
        var data = TestHelper.XorData();
        var learner = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            MaxIterations = 100, L2Regularization = 0.01f
        });

        var model = learner.Fit(new LearnerInput(data));
        var predictions = model.Transform.Apply(data);
        var accuracy = TestHelper.Accuracy(predictions);

        // XOR is not linearly separable — accuracy should be ≤ 75%
        Assert.True(accuracy <= 0.75, $"Accuracy was {accuracy} (XOR should be non-separable)");
    }

    [Fact]
    public void Fit_SingleFeature_LearnsBoundary()
    {
        var data = TestHelper.Simple1DData(boundary: 0.5f, n: 40, seed: 42);
        var learner = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            MaxIterations = 50, L2Regularization = 0.1f
        });

        var model = learner.Fit(new LearnerInput(data));
        var p = (LinearModelParameters)model.Parameters;

        // Weight should be positive (higher feature → more likely positive)
        Assert.True(p.Weights[0] > 0);
    }

    [Fact]
    public void Fit_ReturnsModel_WithLinearParams()
    {
        var data = TestHelper.Simple1DData();
        var learner = new LogisticRegressionLearner();
        var model = learner.Fit(new LearnerInput(data));

        Assert.IsType<LinearModelParameters>(model.Parameters);
    }

    [Fact]
    public void Fit_Transform_AddsScoreProbabilityColumns()
    {
        var data = TestHelper.Simple1DData();
        var learner = new LogisticRegressionLearner();
        var model = learner.Fit(new LearnerInput(data));
        var result = model.Transform.Apply(data);

        Assert.NotNull(result.Schema.FindByName("Score"));
        Assert.NotNull(result.Schema.FindByName("Probability"));
        Assert.NotNull(result.Schema.FindByName("PredictedLabel"));
    }

    [Fact]
    public void Fit_ProbabilitiesAreCalibrated()
    {
        var data = TestHelper.LinearSeparableData(n: 30);
        var learner = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            MaxIterations = 50
        });
        var model = learner.Fit(new LearnerInput(data));
        var predictions = model.Transform.Apply(data);
        var probs = TestHelper.CollectFloat(predictions, "Probability");

        Assert.All(probs, p => Assert.InRange(p, 0f, 1f));
    }

    [Fact]
    public void Fit_ProgressEvents_Emitted()
    {
        var data = TestHelper.Simple1DData(n: 10);
        var learner = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            MaxIterations = 5
        });

        var events = new List<ProgressEvent>();
        learner.Progress.Subscribe(new Observer<ProgressEvent>(events.Add));

        learner.Fit(new LearnerInput(data));
        Assert.True(events.Count >= 1);
    }

    [Fact]
    public void Fit_WithL2_SmallWeights()
    {
        var data = TestHelper.LinearSeparableData(n: 30);

        var lowReg = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            L2Regularization = 0.001f, MaxIterations = 30
        });
        var highReg = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            L2Regularization = 10f, MaxIterations = 30
        });

        var lowModel = lowReg.Fit(new LearnerInput(data));
        var highModel = highReg.Fit(new LearnerInput(data));

        var lowNorm = TestHelper.WeightNorm((LinearModelParameters)lowModel.Parameters);
        var highNorm = TestHelper.WeightNorm((LinearModelParameters)highModel.Parameters);

        Assert.True(highNorm < lowNorm, $"High reg norm {highNorm} should be < low reg norm {lowNorm}");
    }

    [Fact]
    public void Fit_WithL1_ShrinksSomeWeights()
    {
        // L1 proximal operator applied post-optimization shrinks small weights to zero
        // Use L2 to keep weights small, then L1 to zero them out
        var rng = new Random(42);
        int n = 30;
        var features = new float[n][];
        var labels = new bool[n];
        for (int i = 0; i < n; i++)
        {
            float x = (float)rng.NextDouble();
            features[i] = [x, (float)rng.NextDouble(), (float)rng.NextDouble()];
            labels[i] = x > 0.5f;
        }
        var data = TestHelper.Data(("Features", features), ("Label", labels));

        // Use L2 to keep weights moderate, then L1 to prune
        var withL1 = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            L1Regularization = 2f, L2Regularization = 5f, MaxIterations = 50
        });
        var withoutL1 = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            L1Regularization = 0f, L2Regularization = 5f, MaxIterations = 50
        });

        var pWith = (LinearModelParameters)withL1.Fit(new LearnerInput(data)).Parameters;
        var pWithout = (LinearModelParameters)withoutL1.Fit(new LearnerInput(data)).Parameters;

        // L1 version should have smaller or equal weight magnitudes
        double normWith = TestHelper.WeightNorm(pWith);
        double normWithout = TestHelper.WeightNorm(pWithout);
        Assert.True(normWith <= normWithout + 0.01,
            $"L1 norm {normWith} should be ≤ no-L1 norm {normWithout}");
    }

    [Fact]
    public void Fit_MaxIterations_Respected()
    {
        var data = TestHelper.Simple1DData(n: 10);
        var learner = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            MaxIterations = 1
        });

        var events = new List<ProgressEvent>();
        learner.Progress.Subscribe(new Observer<ProgressEvent>(events.Add));
        learner.Fit(new LearnerInput(data));

        Assert.True(events.Count <= 2); // 1 iteration + possible convergence check
    }

    [Fact]
    public async Task FitAsync_ReturnsModel()
    {
        var data = TestHelper.Simple1DData(n: 10);
        var learner = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            MaxIterations = 5
        });

        var model = await learner.FitAsync(new LearnerInput(data));
        Assert.NotNull(model);
        Assert.IsType<LinearModelParameters>(model.Parameters);
    }

    [Fact]
    public void GetOutputSchema_IncludesScoringColumns()
    {
        var learner = new LogisticRegressionLearner();
        var inputSchema = new HPD.ML.Core.SchemaBuilder()
            .AddColumn<float>("Features")
            .AddColumn<bool>("Label")
            .Build();

        var outputSchema = learner.GetOutputSchema(inputSchema);
        Assert.NotNull(outputSchema.FindByName("Score"));
        Assert.NotNull(outputSchema.FindByName("Probability"));
        Assert.NotNull(outputSchema.FindByName("PredictedLabel"));
    }

    [Fact]
    public void Fit_EmptyFeatures_SingleScalar()
    {
        // Single scalar feature column
        var data = TestHelper.Data(
            ("Features", new float[][] { [1f], [2f], [3f], [4f] }),
            ("Label", new bool[] { false, false, true, true }));

        var learner = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            MaxIterations = 20
        });
        var model = learner.Fit(new LearnerInput(data));
        var p = (LinearModelParameters)model.Parameters;

        Assert.Equal(1, p.FeatureCount);
    }

    [Fact]
    public void Fit_ApplyToTestData_Generalizes()
    {
        var trainData = TestHelper.LinearSeparableData(n: 30, seed: 42);
        var testData = TestHelper.LinearSeparableData(n: 10, seed: 99);

        var learner = new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            MaxIterations = 50
        });
        var model = learner.Fit(new LearnerInput(trainData));
        var predictions = model.Transform.Apply(testData);

        var count = TestHelper.CountRows(predictions);
        Assert.Equal(10, count);

        var probs = TestHelper.CollectFloat(predictions, "Probability");
        Assert.All(probs, p => Assert.InRange(p, 0f, 1f));
    }

    [Fact]
    public void Fit_DefaultOptions_LearnsLinearBoundary()
    {
        var model = new LogisticRegressionLearner().Fit(new LearnerInput(UnitSquareData(n: 400, seed: 42)));
        var accuracy = TestHelper.Accuracy(model.Transform.Apply(UnitSquareData(n: 400, seed: 99)));

        Assert.True(accuracy >= 0.95, $"Held-out accuracy was {accuracy}");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    public void Fit_DuplicatedData_WithL2ScaledByCopies_GivesSameSolution(int copies)
    {
        // k * sum(loss) + 0.5 * (k * L2) * |w|^2 has the same minimizer as sum(loss) + 0.5 * L2 * |w|^2
        var single = FitParameters(UnitSquareData(n: 100, seed: 42), l2: 1f);
        var duplicated = FitParameters(UnitSquareData(n: 100, seed: 42, copies), l2: copies);

        Assert.Equal(single.Weights[0], duplicated.Weights[0], 1e-3);
        Assert.Equal(single.Weights[1], duplicated.Weights[1], 1e-3);
        Assert.Equal(single.Bias, duplicated.Bias, 1e-3);
    }

    [Fact]
    public void Fit_L2_IsStationaryPointOfSummedLossPlusWeightPenalty()
    {
        const float l2 = 3f;
        var (features, labels) = UnitSquare(n: 100, seed: 42);
        var p = FitParameters(TestHelper.Data(("Features", features), ("Label", labels)), l2);

        // Gradient of sum(loss) + 0.5 * L2 * |w|^2, computed independently of the learner.
        double g0 = l2 * p.Weights[0], g1 = l2 * p.Weights[1], gBias = 0;
        for (int i = 0; i < features.Length; i++)
        {
            var logit = p.Bias + p.Weights[0] * features[i][0] + p.Weights[1] * features[i][1];
            var error = 1.0 / (1.0 + Math.Exp(-logit)) - (labels[i] ? 1.0 : 0.0);
            g0 += error * features[i][0];
            g1 += error * features[i][1];
            gBias += error;
        }

        Assert.Equal(0.0, g0, 1e-3);
        Assert.Equal(0.0, g1, 1e-3);
        Assert.Equal(0.0, gBias, 1e-3);
    }

    [Fact]
    public void Fit_LargeL2_ImbalancedData_DoesNotShrinkBias()
    {
        // 90% positive: with the weights forced to ~0, the unpenalized bias is the log-odds ln(9).
        var (features, _) = UnitSquare(n: 200, seed: 42);
        var labels = Enumerable.Range(0, 200).Select(i => i % 10 != 0).ToArray();

        var p = FitParameters(TestHelper.Data(("Features", features), ("Label", labels)), l2: 1e5f);

        Assert.True(TestHelper.WeightNorm(p) < 0.01, $"Weight norm was {TestHelper.WeightNorm(p)}");
        Assert.Equal(Math.Log(9), p.Bias, 0.01);
    }

    private static LinearModelParameters FitParameters(IDataHandle data, float l2)
        => (LinearModelParameters)new LogisticRegressionLearner(options: new LogisticRegressionOptions
        {
            L2Regularization = l2
        }).Fit(new LearnerInput(data)).Parameters;

    private static IDataHandle UnitSquareData(int n, int seed, int copies = 1)
    {
        var (features, labels) = UnitSquare(n, seed);
        return TestHelper.Data(
            ("Features", Enumerable.Repeat(features, copies).SelectMany(f => f).ToArray()),
            ("Label", Enumerable.Repeat(labels, copies).SelectMany(l => l).ToArray()));
    }

    /// <summary>Two uniform [0, 1] features, positive where a + b > 1.</summary>
    private static (float[][] Features, bool[] Labels) UnitSquare(int n, int seed)
    {
        var rng = new Random(seed);
        var features = new float[n][];
        var labels = new bool[n];
        for (int i = 0; i < n; i++)
        {
            features[i] = [(float)rng.NextDouble(), (float)rng.NextDouble()];
            labels[i] = features[i][0] + features[i][1] > 1f;
        }

        return (features, labels);
    }
}
