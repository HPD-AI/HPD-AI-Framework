namespace HPD.ML.BinaryClassification.Tests;

using HPD.ML.Core;

public class LinearLossTests
{
    private static (FeatureMatrix Features, double[] Labels, double[] Parameters) Made(int rows, int size)
    {
        var random = new Random(1);
        double[] Numbers(int count) => [.. Enumerable.Range(0, count).Select(_ => random.NextDouble() * 2 - 1)];
        return (new([.. Numbers(rows * size).Select(n => (float)n)], rows, size), Numbers(rows), Numbers(size + 1));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(10, 3)]
    [InlineData(1024, 4)]
    [InlineData(1025, 7)]
    [InlineData(70_000, 9)] // more rows than fit in blocks of the usual size
    public void At_GivesTheSameAsOneRowAtATime(int rows, int size)
    {
        var (features, labels, parameters) = Made(rows, size);
        double loss = 0;
        var gradient = new double[size + 1];
        for (int i = 0; i < rows; i++)
        {
            double off = features[i].ToArray().Select((x, j) => x * parameters[j]).Sum() + parameters[size] - labels[i];
            loss += off * off / 2 / rows;
            for (int j = 0; j <= size; j++)
                gradient[j] += off * (j < size ? features[i][j] : 1) / rows;
        }

        var found = new LinearLoss(features, (row, score) => ((score - labels[row]) * (score - labels[row]) / 2, score - labels[row]), default).At(parameters);

        Assert.Equal(loss, found.Loss, 1e-10);
        Assert.Equal(size + 1, found.Gradient.Length);
        for (int j = 0; j <= size; j++)
            Assert.Equal(gradient[j], found.Gradient[j], 1e-10);
    }

    [Fact]
    public void At_DoesNotDependOnTheNumberOfCores()
    {
        var (features, labels, parameters) = Made(20_000, 7);
        var loss = new LinearLoss(features, (row, score) => (Math.Abs(score - labels[row]), Math.Sign(score - labels[row]) * 0.1), default);
        var one = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default, maxConcurrencyLevel: 1).ConcurrentScheduler;
        var alone = Task.Factory.StartNew(() => loss.At(parameters), default, TaskCreationOptions.None, one).GetAwaiter().GetResult();

        for (int i = 0; i < 5; i++)
        {
            var together = loss.At(parameters);
            Assert.Equal(alone.Loss, together.Loss);
            Assert.Equal(alone.Gradient, together.Gradient);
        }
    }
}
