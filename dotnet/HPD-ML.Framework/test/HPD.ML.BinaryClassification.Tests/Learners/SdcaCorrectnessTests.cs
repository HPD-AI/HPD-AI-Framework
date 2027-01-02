namespace HPD.ML.BinaryClassification.Tests;

using HPD.ML.Abstractions;

/// <summary>
/// Checks the SDCA solution itself: label ordering, held-out quality, and agreement with an
/// independently computed minimiser of
/// (1/n) Σ log(1 + exp(-yᵢ(w·xᵢ + b))) + (λ/2)(‖w‖² + b²).
/// </summary>
public class SdcaCorrectnessTests
{
    /// <summary>Two uniform [0,1] features, label = a + b > cut, with optional label noise.</summary>
    private static (float[][] X, bool[] Y) UnitSquare(int n, int seed, double cut = 1.0, double flip = 0)
    {
        var rng = new Random(seed);
        var x = new float[n][];
        var y = new bool[n];
        for (int i = 0; i < n; i++)
        {
            x[i] = [(float)rng.NextDouble(), (float)rng.NextDouble()];
            y[i] = (x[i][0] + x[i][1] > cut) ^ (rng.NextDouble() < flip);
        }
        return (x, y);
    }

    private static IDataHandle Handle((float[][] X, bool[] Y) d)
        => TestHelper.Data(("Features", d.X), ("Label", d.Y));

    private static double Auc(List<float> scores, bool[] labels)
    {
        double wins = 0, pairs = 0;
        for (int i = 0; i < labels.Length; i++)
            for (int j = 0; j < labels.Length; j++)
                if (labels[i] && !labels[j])
                {
                    pairs++;
                    wins += scores[i] > scores[j] ? 1 : scores[i] == scores[j] ? 0.5 : 0;
                }
        return wins / pairs;
    }

    /// <summary>Full-batch gradient descent on the primal; the last element is the bias.</summary>
    private static double[] GradientDescent((float[][] X, bool[] Y) d, double lambda)
    {
        int n = d.X.Length, dim = d.X[0].Length;
        var v = new double[dim + 1];
        double maxSq = d.X.Max(x => 1.0 + x.Sum(f => (double)f * f));
        double step = 1.0 / (0.25 * maxSq + lambda);

        for (int iter = 0; iter < 200_000; iter++)
        {
            var g = v.Select(c => lambda * c).ToArray();
            for (int i = 0; i < n; i++)
            {
                double y = d.Y[i] ? 1 : -1, score = v[dim];
                for (int j = 0; j < dim; j++) score += v[j] * d.X[i][j];
                double c = -y / (1 + Math.Exp(y * score)) / n;
                for (int j = 0; j < dim; j++) g[j] += c * d.X[i][j];
                g[dim] += c;
            }
            for (int j = 0; j <= dim; j++) v[j] -= step * g[j];
            if (g.Max(Math.Abs) < 1e-11) return v;
        }
        throw new InvalidOperationException("Reference solver did not converge");
    }

    private static LinearModelParameters Fit(IDataHandle data, SdcaOptions options)
        => (LinearModelParameters)new SdcaLearner(options: options).Fit(new LearnerInput(data)).Parameters;

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(2024)]
    public void DefaultOptions_HeldOutAccuracyAndAucAreHigh(int seed)
    {
        var test = UnitSquare(1000, seed: 7);
        var learner = new SdcaLearner(options: new SdcaOptions { Seed = seed });
        var model = learner.Fit(new LearnerInput(Handle(UnitSquare(400, seed: 42))));
        var predictions = model.Transform.Apply(Handle(test));

        double auc = Auc(TestHelper.CollectFloat(predictions, "Score"), test.Y);
        double accuracy = TestHelper.Accuracy(predictions);
        var p = (LinearModelParameters)model.Parameters;
        string detail = $"AUC={auc}, accuracy={accuracy}, w=({p.Weights[0]}, {p.Weights[1]}), b={p.Bias}";

        Assert.True(auc > 0.99, detail);
        Assert.True(accuracy > 0.95, detail);
        Assert.True(p.Weights[0] > 0 && p.Weights[1] > 0 && p.Bias < 0, detail);
    }

    [Theory]
    [InlineData(1.0, 1.0, 0.0)]
    [InlineData(0.01, 1.0, 0.0)]
    [InlineData(0.01, 0.6, 0.1)]  // unbalanced, not separable
    [InlineData(0.001, 1.4, 0.1)]
    public void MatchesGradientDescentOnSameObjective(double lambda, double cut, double flip)
    {
        var data = UnitSquare(200, seed: 5, cut, flip);
        var expected = GradientDescent(data, lambda);

        var actual = Fit(Handle(data), new SdcaOptions
        {
            L2Regularization = lambda, NumberOfIterations = 2000, ConvergenceTolerance = 1e-12, Seed = 3
        });

        Assert.Equal(expected[0], actual.Weights[0], 1e-4);
        Assert.Equal(expected[1], actual.Weights[1], 1e-4);
        Assert.Equal(expected[2], actual.Bias, 1e-4);
    }

    [Fact]
    public void FlippingLabels_NegatesSolution()
    {
        var (x, y) = UnitSquare(100, seed: 5);
        var options = new SdcaOptions { L2Regularization = 0.01, Seed = 3 };
        var p = Fit(Handle((x, y)), options);
        var q = Fit(Handle((x, y.Select(l => !l).ToArray())), options);

        Assert.Equal(p.Weights[0], -q.Weights[0], 1e-9);
        Assert.Equal(p.Weights[1], -q.Weights[1], 1e-9);
        Assert.Equal(p.Bias, -q.Bias, 1e-9);
    }

    [Fact]
    public void Tolerance_BoundsDistanceFromOptimalObjective_AndStopsEarly()
    {
        const double lambda = 0.01, tolerance = 1e-3;
        var data = UnitSquare(200, seed: 5, flip: 0.1);

        double Objective(double w0, double w1, double b)
        {
            double loss = 0;
            for (int i = 0; i < data.X.Length; i++)
                loss += Math.Log(1 + Math.Exp((data.Y[i] ? -1 : 1) * (w0 * data.X[i][0] + w1 * data.X[i][1] + b)));
            return loss / data.X.Length + lambda / 2 * (w0 * w0 + w1 * w1 + b * b);
        }

        var learner = new SdcaLearner(options: new SdcaOptions
        {
            L2Regularization = lambda, NumberOfIterations = 500, ConvergenceTolerance = tolerance, Seed = 3
        });
        int epochs = 0;
        learner.Progress.Subscribe(new Observer<ProgressEvent>(_ => epochs++));
        var p = (LinearModelParameters)learner.Fit(new LearnerInput(Handle(data))).Parameters;
        var best = GradientDescent(data, lambda);

        Assert.InRange(epochs, 1, 100);
        Assert.InRange(Objective(p.Weights[0], p.Weights[1], p.Bias) - Objective(best[0], best[1], best[2]),
            -1e-12, tolerance);
    }

    /// <summary>
    /// Features that are not scaled to [0, 1] give steps of large curvature, where Newton's method alone does not
    /// find the maximum and a step can lower the dual it is meant to raise.
    /// </summary>
    [Theory]
    [InlineData(1.0)]
    [InlineData(30.0)]
    [InlineData(1000.0)]
    [InlineData(1e12)]
    public void EveryDualStep_ReachesItsMaximum(double curvature)
    {
        foreach (double current in new[] { 0.0, 0.1, 0.5, 0.9, 1.0 })
            for (double margin = -50; margin <= 50; margin += 0.37)
            {
                double a = SdcaLearner.MaximizeDual(margin, current, curvature);

                // Below the maximizer the derivative of the dual is positive, and above it negative.
                double Slope(double at) => Math.Log((1 - at) / at) - margin - curvature * (at - current);
                double step = 1e-9 * Math.Min(a, 1 - a) + 1e-15;
                Assert.True(a - step <= 0 || Slope(a - step) >= 0, $"margin={margin}, alpha={current} gave {a}");
                Assert.True(a + step >= 1 || Slope(a + step) <= 0, $"margin={margin}, alpha={current} gave {a}");
            }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(42)]
    public void UnscaledFeatures_BeatTheZeroModel_AndOneUlpChangesLittle(int seed)
    {
        var (x, y) = UnitSquare(64, seed: 5, flip: 0.1);
        x = [.. x.Select(row => new[] { row[0], 5 * row[1] })];
        y = [.. x.Select((row, i) => (4 * row[0] - row[1] > -0.5) ^ (i % 13 == 0))];
        var options = new SdcaOptions { Seed = seed };

        var p = Fit(Handle((x, y)), options);
        x[3][0] = MathF.BitIncrement(x[3][0]);
        var q = Fit(Handle((x, y)), options);

        double loss = x.Select((row, i) => Math.Log(1 + Math.Exp(
            (y[i] ? -1 : 1) * (p.Weights[0] * row[0] + p.Weights[1] * row[1] + p.Bias)))).Average();
        Assert.True(loss < Math.Log(2), $"loss={loss}");
        Assert.Equal(p.Weights[0], q.Weights[0], 1e-4);
        Assert.Equal(p.Weights[1], q.Weights[1], 1e-4);
        Assert.Equal(p.Bias, q.Bias, 1e-4);
    }

    [Fact]
    public void LargeFeatureValues_StayFiniteAndOrdered()
    {
        var data = TestHelper.Data(
            ("Features", new float[][] { [-3e4f], [-1e4f], [0f], [1e4f], [3e4f] }),
            ("Label", new bool[] { false, false, false, true, true }));
        var p = Fit(data, new SdcaOptions { Seed = 3 });

        Assert.True(double.IsFinite(p.Weights[0]) && double.IsFinite(p.Bias));
        Assert.True(p.Weights[0] > 0);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    public void NonPositiveRegularization_Throws(double lambda)
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => Fit(TestHelper.Simple1DData(n: 10), new SdcaOptions { L2Regularization = lambda, Seed = 3 }));
}
