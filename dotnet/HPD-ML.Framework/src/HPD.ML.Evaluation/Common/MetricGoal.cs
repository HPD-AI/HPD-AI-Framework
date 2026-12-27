namespace HPD.ML.Evaluation;

/// <summary>Which way a metric is better.</summary>
public enum MetricGoal
{
    /// <summary>Higher is better, as for accuracy.</summary>
    Maximize,
    /// <summary>Lower is better, as for an error.</summary>
    Minimize
}

internal static class MetricGoals
{
    /// <summary>The goal that the user gave, or else the one that the library knows.</summary>
    public static MetricGoal Of(string metricName, MetricGoal? goal)
        => goal ?? Find(metricName) ?? throw new ArgumentException(
            $"It is not known whether a higher or a lower '{metricName}' is better. Say it with the argument goal, as in goal: MetricGoal.Minimize.",
            nameof(goal));

    /// <summary>The goal of a metric that this library computes, or null for any other name.</summary>
    public static MetricGoal? Find(string metricName) => metricName switch
    {
        "MAE" or "MSE" or "RMSE" or "LogLoss" or "AverageDistance" or "DaviesBouldinIndex" => MetricGoal.Minimize,
        "AUC" or "Accuracy" or "F1Score" or "Precision" or "Recall" or "LogLossReduction"
            or "PositivePrecision" or "PositiveRecall" or "NegativePrecision" or "NegativeRecall"
            or "MicroAccuracy" or "MacroAccuracy" or "RSquared" or "AdjustedRSquared"
            or "NormalizedMutualInformation" => MetricGoal.Maximize,
        _ when metricName.StartsWith("NDCG@", StringComparison.Ordinal) || metricName.StartsWith("DCG@", StringComparison.Ordinal)
            => MetricGoal.Maximize,
        _ => null
    };
}
