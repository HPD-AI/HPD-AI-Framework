namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;

// Each property is named after the metric transform's column it is read from.

/// <summary>What <see cref="BinaryClassificationMetricsTransform"/> computes.</summary>
public sealed record BinaryMetrics
{
    internal BinaryMetrics(IDataHandle metrics)
    {
        using var row = new MetricReader(metrics);
        AUC = row.Read(nameof(AUC));
        Accuracy = row.Read(nameof(Accuracy));
        F1Score = row.Read(nameof(F1Score));
        Precision = row.Read(nameof(Precision));
        Recall = row.Read(nameof(Recall));
        LogLoss = row.Read(nameof(LogLoss));
        LogLossReduction = row.Read(nameof(LogLossReduction));
        PositivePrecision = row.Read(nameof(PositivePrecision));
        PositiveRecall = row.Read(nameof(PositiveRecall));
        NegativePrecision = row.Read(nameof(NegativePrecision));
        NegativeRecall = row.Read(nameof(NegativeRecall));
    }

    public double AUC { get; }
    public double Accuracy { get; }
    public double F1Score { get; }
    public double Precision { get; }
    public double Recall { get; }
    public double LogLoss { get; }
    public double LogLossReduction { get; }
    public double PositivePrecision { get; }
    public double PositiveRecall { get; }
    public double NegativePrecision { get; }
    public double NegativeRecall { get; }
}

/// <summary>What <see cref="MulticlassMetricsTransform"/> computes.</summary>
public sealed record MulticlassMetrics
{
    internal MulticlassMetrics(IDataHandle metrics)
    {
        using var row = new MetricReader(metrics);
        MicroAccuracy = row.Read(nameof(MicroAccuracy));
        MacroAccuracy = row.Read(nameof(MacroAccuracy));
        LogLoss = row.Read(nameof(LogLoss));
        LogLossReduction = row.Read(nameof(LogLossReduction));
    }

    public double MicroAccuracy { get; }
    public double MacroAccuracy { get; }
    public double LogLoss { get; }
    public double LogLossReduction { get; }
}

/// <summary>What <see cref="RegressionMetricsTransform"/> computes.</summary>
public sealed record RegressionMetrics
{
    internal RegressionMetrics(IDataHandle metrics)
    {
        using var row = new MetricReader(metrics);
        MAE = row.Read(nameof(MAE));
        MSE = row.Read(nameof(MSE));
        RMSE = row.Read(nameof(RMSE));
        RSquared = row.Read(nameof(RSquared));
        AdjustedRSquared = row.Read(nameof(AdjustedRSquared));
    }

    public double MAE { get; }
    public double MSE { get; }
    public double RMSE { get; }
    public double RSquared { get; }
    public double AdjustedRSquared { get; }
}

/// <summary>What <see cref="ClusteringMetricsTransform"/> computes.</summary>
public sealed record ClusteringMetrics
{
    internal ClusteringMetrics(IDataHandle metrics)
    {
        using var row = new MetricReader(metrics);
        NormalizedMutualInformation = row.Read(nameof(NormalizedMutualInformation));
        AverageDistance = row.Read(nameof(AverageDistance));
        DaviesBouldinIndex = row.Read(nameof(DaviesBouldinIndex));
    }

    public double NormalizedMutualInformation { get; }
    public double AverageDistance { get; }
    public double DaviesBouldinIndex { get; }
}

/// <summary>What <see cref="RankingMetricsTransform"/> computes, by truncation level: <c>NDCG[5]</c> is NDCG@5.</summary>
public sealed record RankingMetrics
{
    internal RankingMetrics(IDataHandle metrics)
    {
        using var row = new MetricReader(metrics);
        NDCG = row.ReadLevels(nameof(NDCG));
        DCG = row.ReadLevels(nameof(DCG));
    }

    public IReadOnlyDictionary<int, double> NDCG { get; }
    public IReadOnlyDictionary<int, double> DCG { get; }
}

/// <summary>Reads the single row of a metric transform's output.</summary>
internal readonly struct MetricReader : IDisposable
{
    private readonly ISchema _schema;
    private readonly IRowCursor _cursor;

    public MetricReader(IDataHandle metrics)
    {
        _schema = metrics.Schema;
        _cursor = metrics.GetCursor(_schema.Columns.Select(c => c.Name));
        if (!_cursor.MoveNext())
            throw new InvalidOperationException("The metric transform returned no row.");
    }

    public double Read(string metric) => _cursor.Current.GetValue<double>(metric);

    /// <summary>The columns named <c>metric@level</c>, by level.</summary>
    public IReadOnlyDictionary<int, double> ReadLevels(string metric)
    {
        var levels = new SortedDictionary<int, double>();
        foreach (var column in _schema.Columns)
        {
            if (column.Name.StartsWith(metric + "@", StringComparison.Ordinal))
                levels[int.Parse(column.Name.AsSpan(metric.Length + 1), System.Globalization.CultureInfo.InvariantCulture)] = Read(column.Name);
        }
        return levels.AsReadOnly();
    }

    public void Dispose() => _cursor.Dispose();
}
