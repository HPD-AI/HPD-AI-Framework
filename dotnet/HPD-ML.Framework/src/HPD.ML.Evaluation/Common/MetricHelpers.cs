namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;

/// <summary>
/// Shared helpers for metric transforms.
/// </summary>
internal static class MetricHelpers
{
    /// <summary>Read a double metric value from a single-row metrics DataHandle.</summary>
    /// <exception cref="ArgumentException">There is no such metric.</exception>
    internal static double ReadMetric(IDataHandle metrics, string metricName)
    {
        ArgumentException.ThrowIfNullOrEmpty(metricName);
        using var cursor = metrics.Schema.FindByName(metricName) is null ? null : metrics.GetCursor([metricName]);
        if (cursor is not null && cursor.MoveNext() && cursor.Current.TryGetValue<double>(metricName, out var val))
            return val;
        throw new ArgumentException(
            $"There is no metric '{metricName}'. There are: {string.Join(", ", metrics.Schema.Columns.Select(c => c.Name))}.",
            nameof(metricName));
    }
}
