namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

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
        if (metrics.Schema.Find(metricName)?.Type.IsNumber == true
            && metrics.ReadDoubles(metricName, MissingNumbers.NaN) is [var value, ..])
            return value;
        throw new ArgumentException(
            $"There is no metric '{metricName}'. There are: {string.Join(", ", metrics.Schema.Fields.Select(c => c.Name))}.",
            nameof(metricName));
    }

    /// <summary>One metric of the predictions. What the transform gave to read it from is disposed.</summary>
    internal static double Measure(ITransform metrics, IDataHandle predictions, string metricName)
    {
        var result = metrics.Apply(predictions);
        try
        {
            return ReadMetric(result, metricName);
        }
        finally
        {
            if (result != predictions)
                (result as IDisposable)?.Dispose();
        }
    }

    /// <summary>A column of class or cluster numbers, whatever type of number holds them.</summary>
    internal static int[] ReadClasses(ColumnBatch batch, string column)
        => Array.ConvertAll(batch.ReadDoubles(column), value =>
            double.IsInteger(value) && value is >= int.MinValue and <= int.MaxValue
                ? (int)value
                : throw new InvalidOperationException(FormattableString.Invariant(
                    $"Column '{column}' holds {value}, but a class or cluster is a whole number. Number them first, as with ValueToKey.")));
}
