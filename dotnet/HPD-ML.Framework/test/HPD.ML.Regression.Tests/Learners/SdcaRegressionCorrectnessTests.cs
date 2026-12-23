namespace HPD.ML.Regression.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;

/// <summary>
/// SDCA must reach the minimum of (1/2n) Σ (w·xᵢ + b - yᵢ)² + (λ/2)(‖w‖² + b²),
/// which the normal equations give exactly.
/// </summary>
public class SdcaRegressionCorrectnessTests
{
    [Theory]
    [InlineData(0.01, 1e-4)] // features far smaller than the constant 1 of the bias
    [InlineData(1, 1e-4)]
    [InlineData(1, 1e-2)]
    [InlineData(3, 1e-3)]
    [InlineData(100, 1)]
    public void Fit_ReachesTheExactMinimum(double featureScale, double lambda)
    {
        var (x, y) = MakeData(200, featureScale, seed: 3);
        var expected = SolveExactly(x, y, lambda);

        var actual = Fit(x, y, new() { L2Regularization = lambda, NumberOfIterations = 5000, ConvergenceTolerance = 1e-13, Seed = 1 });

        double best = Objective(x, y, expected, lambda);
        double reached = Objective(x, y, actual, lambda);
        Assert.InRange(reached, best * (1 - 1e-9), best * (1 + 1e-6));
        for (int j = 0; j < expected.Length; j++)
            Assert.Equal(expected[j], actual[j], 1e-3 * (1 + Math.Abs(expected[j])));
    }

    [Theory]
    [InlineData(0.01, 50)]
    [InlineData(0.01, 200)]
    [InlineData(1, 50)]
    [InlineData(1, 200)]
    [InlineData(100, 50)]
    [InlineData(100, 200)]
    public void Fit_WithDefaultOptions_NeverDoesWorseThanPredictingTheMean(double featureScale, int rows)
    {
        var (x, y) = MakeData(rows, featureScale, seed: 5);
        double mean = y.Average();
        double[] constant = [0, 0, mean];

        var actual = Fit(x, y, new() { Seed = 1 });

        Assert.All(actual, v => Assert.True(double.IsFinite(v)));
        Assert.True(Objective(x, y, actual, 0) <= Objective(x, y, constant, 0) * 1.01,
            $"{Objective(x, y, actual, 0)} against {Objective(x, y, constant, 0)}");
    }

    [Fact]
    public void Fit_ToleranceDoesNotDependOnTheUnitOfTheLabel()
    {
        var (x, y) = MakeData(200, 1, seed: 7);
        var thousandth = y.Select(v => v / 1024).ToArray();
        var options = new SdcaRegressionOptions { L2Regularization = 0.05, NumberOfIterations = 500, Seed = 1 };

        var unit = Fit(x, y, options);
        var small = Fit(x, thousandth, options);

        for (int j = 0; j < unit.Length; j++)
            Assert.Equal(unit[j], small[j] * 1024, 1e-9);
    }

    [Fact]
    public void Fit_StopsWithinTheToleranceOfTheMinimum()
    {
        var (x, y) = MakeData(200, 1, seed: 9);
        var options = new SdcaRegressionOptions { L2Regularization = 0.05, NumberOfIterations = 1000, ConvergenceTolerance = 1e-3, Seed = 1 };
        var learner = new SdcaRegressionLearner(options: options);
        var epochs = 0;
        using var _ = learner.Progress.Subscribe(new Counter(() => epochs++));

        var actual = Weights(learner.Fit(new LearnerInput(ToData(x, y))));

        Assert.InRange(epochs, 1, 999);
        double best = Objective(x, y, SolveExactly(x, y, 0.05), 0.05);
        Assert.True(Objective(x, y, actual, 0.05) <= best / (1 - 1e-3));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void Fit_WithoutRegularization_Throws(double lambda)
    {
        var (x, y) = MakeData(10, 1, seed: 1);

        Assert.Throws<ArgumentOutOfRangeException>(() => Fit(x, y, new() { L2Regularization = lambda }));
    }

    private sealed class Counter(Action onNext) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => onNext();
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private static (float[][] X, double[] Y) MakeData(int n, double scale, int seed)
    {
        var rng = new Random(seed);
        var x = new float[n][];
        var y = new double[n];
        for (int i = 0; i < n; i++)
        {
            x[i] = [(float)(rng.NextDouble() * scale), (float)(rng.NextDouble() * scale)];
            y[i] = (2 * x[i][0] - 3 * x[i][1]) / scale + 5 + 0.1 * (rng.NextDouble() - 0.5);
        }
        return (x, y);
    }

    private static IDataHandle ToData(float[][] x, double[] y)
        => InMemoryDataHandle.FromColumns(("Features", x), ("Label", y));

    private static double[] Fit(float[][] x, double[] y, SdcaRegressionOptions options)
        => Weights(new SdcaRegressionLearner(options: options).Fit(new LearnerInput(ToData(x, y))));

    private static double[] Weights(IModel model)
    {
        var p = (LinearModelParameters)model.Parameters;
        return [p.Weights[0], p.Weights[1], p.Bias];
    }

    /// <summary>The last element of <paramref name="w"/> is the bias.</summary>
    private static double Objective(float[][] x, double[] y, double[] w, double lambda)
        => x.Zip(y, (r, t) => Math.Pow(w[0] * r[0] + w[1] * r[1] + w[2] - t, 2)).Sum() / (2 * y.Length)
            + lambda / 2 * w.Sum(v => v * v);

    /// <summary>Solves (XᵀX/n + λI) w = Xᵀy/n by elimination, with a constant 1 as the last feature.</summary>
    private static double[] SolveExactly(float[][] x, double[] y, double lambda)
    {
        const int d = 3;
        var a = new double[d, d + 1];
        for (int i = 0; i < y.Length; i++)
        {
            double[] row = [x[i][0], x[i][1], 1];
            for (int r = 0; r < d; r++)
            {
                for (int c = 0; c < d; c++) a[r, c] += row[r] * row[c] / y.Length;
                a[r, d] += row[r] * y[i] / y.Length;
            }
        }
        for (int r = 0; r < d; r++) a[r, r] += lambda;

        // Positive definite, so no pivoting is needed.
        for (int p = 0; p < d; p++)
            for (int r = 0; r < d; r++)
            {
                if (r == p) continue;
                double f = a[r, p] / a[p, p];
                for (int c = p; c <= d; c++) a[r, c] -= f * a[p, c];
            }
        return [a[0, d] / a[0, 0], a[1, d] / a[1, 1], a[2, d] / a[2, 2]];
    }
}
