namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;

/// <summary>
/// Shared helpers for metric transforms.
/// </summary>
internal static class MetricHelpers
{
    /// <summary>Read a double metric value from a single-row metrics DataHandle.</summary>
    internal static double ReadMetric(IDataHandle metrics, string metricName)
    {
        using var cursor = metrics.GetCursor([metricName]);
        if (cursor.MoveNext() && cursor.Current.TryGetValue<double>(metricName, out var val))
            return val;
        return 0;
    }
}
