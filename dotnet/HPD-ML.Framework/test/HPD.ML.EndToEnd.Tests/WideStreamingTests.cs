namespace HPD.ML.EndToEnd.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.Transforms;

/// <summary>
/// PCA of fewer rows than values and by search, and calibration, read their rows again where they do not fit the memory
/// budget. What they learn must be the same to the last bit.
/// </summary>
public sealed class WideStreamingTests : IDisposable
{
    public void Dispose() => PassLimits.Current = new();

    [Theory]
    [InlineData(300, 2_500, 4)]         // products of rows, of several blocks of values
    [InlineData(700, 900, 40)]
    [InlineData(1_200, 1_500, 3)]       // search, fewer rows than values
    [InlineData(2_500, 1_100, 3)]       // search, more rows than values
    public void Pca_OfRowsThatAreReadAgain_IsTheSame(int count, int width, int components)
    {
        var random = new Random(2);
        var values = new float[count][];
        for (int row = 0; row < count; row++)
        {
            float[] strength = [random.Next(-9, 9), random.Next(-5, 5), random.Next(-3, 3)];
            values[row] = [.. Enumerable.Range(0, width).Select(i => strength[i % 3] * (1 + i % 7) + (float)random.NextDouble())];
        }
        var data = Table.From(("Features", ColumnData.FromArray(values, DataType.Vector(DataType.Float32, width))));

        double[] Learn(long? held)
        {
            PassLimits.Current = new() { HeldBytes = held };
            var pca = (PcaParameters)new PcaLearner("Features", new() { Components = components })
                .Fit(new LearnerInput(data)).Parameters;
            return [.. pca.Mean, .. pca.Components.SelectMany(c => c), .. pca.ExplainedVariance, .. pca.ExplainedVarianceRatio];
        }

        var held = Learn(null);

        Assert.Equal(held, Learn(0));
        Assert.Equal(held, Learn(40L * 1024 * 1024 / 16));
    }

    [Fact]
    public void Calibration_OfScoresThatAreReadAgain_IsTheSame()
    {
        var random = new Random(4);
        var scores = new float[20_000];
        var labels = new bool[scores.Length];
        for (int i = 0; i < scores.Length; i++)
        {
            scores[i] = (float)(random.NextDouble() * 12 - 5);
            labels[i] = random.NextDouble() < 1 / (1 + Math.Exp(-1.3 * scores[i] + 0.4));
        }
        var data = Table.From(("Score", scores), ("Label", labels));

        (double, double) Learn(long? held)
        {
            PassLimits.Current = new() { HeldBytes = held };
            var fitted = CalibratorTransform.Fit(data);
            return (fitted.A, fitted.B);
        }

        var held = Learn(null);

        Assert.Equal(held, Learn(0));
        Assert.Equal(held, Learn(10_000));
    }
}
