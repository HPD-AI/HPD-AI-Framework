namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;

/// <summary>
/// A metric transform of this library that can compute a metric of redrawn rows without reading them again, which
/// makes <see cref="Compare"/> fast. Its answer is that of the transform, except where the transform stands a number
/// such as 0 or 0.5 in for a metric that the rows do not define: that is NaN here.
/// </summary>
internal interface IRedrawable
{
    /// <summary>The column whose rows the metric ranks among themselves, or null. Such rows are drawn together.</summary>
    string? GroupColumn => null;

    /// <summary>Reads the predictions once.</summary>
    /// <param name="metric">A column of the transform's output.</param>
    RedrawnMetric Prepare(IDataHandle predictions, string metric);
}

/// <summary>One metric of one model, on the rows of a redraw.</summary>
internal abstract class RedrawnMetric(int rows)
{
    /// <summary>How many rows the predictions have.</summary>
    public int Rows { get; } = rows;

    /// <summary>
    /// The metric when row i is taken <c>counts[i]</c> times, or NaN if it is not defined for these rows. May be
    /// called by several threads at once.
    /// </summary>
    public abstract double Compute(int[] counts);
}

internal sealed class RedrawnBy(int rows, Func<int[], double> compute) : RedrawnMetric(rows)
{
    public override double Compute(int[] counts) => compute(counts);
}
