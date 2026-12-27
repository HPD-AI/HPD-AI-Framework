namespace HPD.ML.Evaluation.Tests;

public class AucAlgorithmTests
{
    [Fact]
    public void ComputeAuc_AllTiesAtHalf_ReturnsHalf()
    {
        double auc = BinaryClassificationMetricsTransform.ComputeAuc(
            [true, false], [0.5, 0.5]);
        Assert.Equal(0.5, auc, 1e-10);
    }

    [Fact]
    public void ComputeAuc_NoPositives_ReturnsHalf()
    {
        double auc = BinaryClassificationMetricsTransform.ComputeAuc(
            [false, false], [0.5, 0.5]);
        Assert.Equal(0.5, auc, 1e-10);
    }

    [Fact]
    public void ComputeAuc_GradualSeparation()
    {
        // T(0.8), T(0.4), F(0.6), F(0.2) → sorted: T(0.8), F(0.6), T(0.4), F(0.2)
        // AUC = 0.75
        double auc = BinaryClassificationMetricsTransform.ComputeAuc(
            [true, true, false, false],
            [0.8, 0.4, 0.6, 0.2]);

        Assert.Equal(0.75, auc, 1e-10);
    }

    /// <summary>Compared with counting every pair, which is the definition. Few distinct scores give many ties.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(1_000_000)]
    public void ComputeAuc_EqualsCountingEveryPair(int distinctScores)
    {
        var random = new Random(distinctScores);
        for (int round = 0; round < 50; round++)
        {
            int rows = random.Next(2, 120);
            List<bool> labels = [true, false, .. Enumerable.Range(2, rows).Select(_ => random.Next(3) == 0)];
            List<double> scores = [.. labels.Select(_ => random.Next(20) switch
            {
                0 => double.NaN,
                1 => double.PositiveInfinity,
                2 => double.NegativeInfinity,
                _ => random.Next(distinctScores) - distinctScores / 2.0
            })];

            var credit =
                from p in Enumerable.Range(0, labels.Count) where labels[p]
                from n in Enumerable.Range(0, labels.Count) where !labels[n]
                select scores[p] > scores[n] ? 1.0 : scores[p] == scores[n] ? 0.5 : 0;
            Assert.Equal(credit.Average(), BinaryClassificationMetricsTransform.ComputeAuc(labels, scores), 1e-12);
        }
    }

    /// <summary>Counting every pair would take 250 billion steps here.</summary>
    [Fact]
    public void ComputeAuc_AMillionRows()
    {
        List<bool> labels = [.. Enumerable.Range(0, 1_000_000).Select(i => i % 2 == 1)];
        List<double> scores = [.. Enumerable.Range(0, 1_000_000).Select(i => (double)i)];

        // Of the 500,000 negatives, the k-th positive (from 0) beats k + 1.
        Assert.Equal(500_001 / 1_000_000.0, BinaryClassificationMetricsTransform.ComputeAuc(labels, scores), 1e-12);
    }
}
