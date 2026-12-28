namespace HPD.ML.Core;

/// <summary>When a column counts as drifted.</summary>
public sealed record DriftOptions
{
    /// <summary>
    /// The least distance that matters, from 0 for the same spread to 1 for no overlap. A smaller change is not drift,
    /// however many rows show it.
    /// </summary>
    public double Threshold { get; init; } = 0.1;

    /// <summary>With fewer rows than this, no column is judged.</summary>
    public int MinRows { get; init; } = 100;

    /// <summary>
    /// The chance that a report calls some column drifted when none has: a column counts only if it is farther off than
    /// rows drawn from the training data would be.
    /// </summary>
    public double FalseAlarms { get; init; } = 0.01;
}

public enum DriftState
{
    TooFewRows,
    Steady,
    Drifted
}

/// <summary>How far one column is from what it was in training.</summary>
/// <param name="Column">The name of the column.</param>
/// <param name="Output">True for an answer of the model, false for what it was given.</param>
/// <param name="Rows">The rows counted.</param>
/// <param name="Distance">
/// The Jensen-Shannon distance between the two spreads, missing values counted as a value: 0 to 1.
/// </param>
/// <param name="ByChance">The distance that this many rows reach by chance alone. Below it, nothing is shown.</param>
/// <param name="Missing">The share of the rows with no value.</param>
/// <param name="ReferenceMissing">The same in the training data.</param>
public sealed record ColumnDrift(
    string Column, bool Output, long Rows, double Distance, double ByChance, double Missing, double ReferenceMissing,
    DriftState State);

/// <summary>How far the columns of some rows are from what they were in training.</summary>
/// <param name="Columns">Each column that the training data was summarized for.</param>
public sealed record DriftReport(IReadOnlyList<ColumnDrift> Columns)
{
    /// <summary>The version of the model, in a report of a runtime.</summary>
    public string? Version { get; init; }

    public bool Drifted => Columns.Any(c => c.State == DriftState.Drifted);
}
