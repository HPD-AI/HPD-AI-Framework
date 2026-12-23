namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;

/// <summary>
/// Shared helpers for safe type coercion in metric transforms.
/// </summary>
internal static class MetricHelpers
{
    /// <summary>Convert a row value to bool: a real number is a probability, cut at 0.5; any non-zero integer is true.</summary>
    internal static bool ToBool(IRow row, string column)
    {
        // Row access has no conversion to bool, because this choice belongs to the reader.
        var raw = row.GetValue<object>(column);
        return raw switch
        {
            bool b => b,
            float f => f > 0.5f,
            double d => d > 0.5,
            int i => i != 0,
            uint u => u != 0,
            _ => Convert.ToBoolean(raw)
        };
    }

    /// <summary>Read a double metric value from a single-row metrics DataHandle.</summary>
    internal static double ReadMetric(IDataHandle metrics, string metricName)
    {
        using var cursor = metrics.GetCursor([metricName]);
        if (cursor.MoveNext() && cursor.Current.TryGetValue<double>(metricName, out var val))
            return val;
        return 0;
    }
}
