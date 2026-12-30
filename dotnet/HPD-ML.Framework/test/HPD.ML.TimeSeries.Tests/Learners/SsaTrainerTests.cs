namespace HPD.ML.TimeSeries.Tests;

public class SsaTrainerTests
{
    [Fact]
    public void MaterializeSeries_ExtractsValues()
    {
        var data = TestHelper.SineData(10, period: 4);
        var series = SsaTrainer.MaterializeSeries(data, "Value", default);
        Assert.Equal(10, series.Length);
        Assert.All(series, v => Assert.True(double.IsFinite(v)));
    }

    [Fact]
    public void Train_ProducesValidParameters()
    {
        var series = new double[50];
        for (int i = 0; i < 50; i++) series[i] = Math.Sin(2 * Math.PI * i / 12);
        var p = SsaTrainer.Train(series, windowSize: 8, seriesLength: 0, rank: 0, 1, default);

        Assert.Equal(8, p.WindowSize);
        Assert.Equal(50, p.SeriesLength);
        Assert.True(p.Rank >= 1);
        Assert.Equal(7, p.AutoRegressiveCoefficients.Length); // windowSize - 1
        Assert.Equal(p.Rank * 8, p.Eigenvectors.Length);
        Assert.Equal(p.Rank, p.SingularValues.Length);
        Assert.Equal(p.Rank, p.InitialStateVector.Length);
    }

    [Fact]
    public void Train_EigenvectorsOrthogonal()
    {
        var series = new double[50];
        for (int i = 0; i < 50; i++) series[i] = Math.Sin(2 * Math.PI * i / 12);
        var p = SsaTrainer.Train(series, 8, 0, 0, 1, default);

        int L = p.WindowSize;
        for (int i = 0; i < p.Rank; i++)
            for (int j = i + 1; j < p.Rank; j++)
            {
                double dot = 0;
                for (int k = 0; k < L; k++)
                    dot += p.Eigenvectors[i * L + k] * p.Eigenvectors[j * L + k];
                Assert.True(Math.Abs(dot) < 0.1,
                    $"Eigenvectors {i} and {j} should be orthogonal, dot={dot}");
            }
    }

    [Fact]
    public void Train_SingularValuesDescending()
    {
        var series = new double[50];
        for (int i = 0; i < 50; i++) series[i] = Math.Sin(2 * Math.PI * i / 12);
        var p = SsaTrainer.Train(series, 8, 0, 0, 1, default);

        for (int i = 0; i < p.SingularValues.Length - 1; i++)
            Assert.True(p.SingularValues[i] >= p.SingularValues[i + 1] - 1e-10,
                $"SV[{i}]={p.SingularValues[i]} < SV[{i + 1}]={p.SingularValues[i + 1]}");
    }

    [Fact]
    public void Train_ShortSeries_Throws()
    {
        var series = new double[] { 1, 2, 3 };
        Assert.Throws<ArgumentException>(() =>
            SsaTrainer.Train(series, windowSize: 8, seriesLength: 0, rank: 0, 1, default));
    }

    [Fact]
    public void EigenDecompose_IdentityMatrix()
    {
        var cov = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
        var (eigenvalues, _) = SsaTrainer.EigenDecompose(cov, 3, default);
        Assert.All(eigenvalues, ev => Assert.True(Math.Abs(ev - 1.0) < 1e-10, $"Expected 1.0, got {ev}"));
    }

    [Fact]
    public void EigenDecompose_OfEqualDiagonals_FindsBothPatterns()
    {
        var (values, _) = SsaTrainer.EigenDecompose([2, 1, 1, 2], 2, default);

        Assert.Equal(3, values[0], 9);
        Assert.Equal(1, values[1], 9);
    }

    private static double[] Made(string kind)
    {
        var random = new Random(1);
        double Noise() => 0.3 * (random.NextDouble() - 0.5);
        return [.. Enumerable.Range(0, 3000).Select(i => kind switch
        {
            "wave on a level" => 10 + Math.Sin(i / 4.0) + Noise(),
            "wave on a high level" => 5000 + Math.Sin(i / 4.0) + Noise(),
            "two waves" => 3 * Math.Sin(i / 4.0) + Math.Sin(i / 1.3) + Noise(),
            "trend" => 10 + i / 50.0 + Noise(),
            _ => 10 + Noise()
        })];
    }

    /// <summary>The error of forecasting five ahead, from the value at <paramref name="from"/> on.</summary>
    private static double Miss(SsaModelParameters model, double[] values, int from)
    {
        var alpha = model.AutoRegressiveCoefficients;
        int order = alpha.Length;
        double squares = 0;
        for (int start = from; start < from + 200; start++)
        {
            var window = values.AsSpan(start - order, order).ToArray().ToList();
            for (int h = 0; h < 5; h++)
            {
                double next = 0;
                for (int j = 0; j < order; j++)
                    next += alpha[j] * window[h + j];
                window.Add(next);
                squares += Math.Pow(values[start + h] - next, 2);
            }
        }

        return Math.Sqrt(squares / (5 * 200));
    }

    public static TheoryData<string, int> Cases
    {
        get
        {
            var cases = new TheoryData<string, int>();
            foreach (var kind in new[] { "wave on a level", "wave on a high level", "two waves", "trend", "flat" })
                foreach (var seen in new[] { 100, 400, 1000 })
                    cases.Add(kind, seen);
            return cases;
        }
    }

    /// <summary>Scored on the values that follow those learned from, which the choice has not seen.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void TheChosenRank_ForecastsWhatFollows_NearlyAsWellAsTheBestOne(string kind, int seen)
    {
        var values = Made(kind);

        SsaModelParameters Trained(int rank) => SsaTrainer.Train(values, 8, seen, rank, horizon: 5, default);
        double best = Enumerable.Range(1, 7).Min(rank => Miss(Trained(rank), values, seen));

        Assert.InRange(Miss(Trained(0), values, seen), 0, best * 1.25);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(-1)]
    public void ARankOutsideTheWindow_IsRefused(int rank)
        => Assert.Throws<ArgumentOutOfRangeException>(() => SsaTrainer.Train(Made("flat"), 8, 0, rank, 1, default));
}
