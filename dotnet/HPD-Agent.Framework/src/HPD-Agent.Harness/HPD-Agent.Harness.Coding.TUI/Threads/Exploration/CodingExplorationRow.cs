namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// The reads, searches and listings one assistant message made, folded into one row by <see cref="CodingExploration"/>.
/// </summary>
/// <param name="GroupId">The row's id: <c>message:{MessageId}</c>, or <c>call:{CallId}</c> for a call with no message.</param>
/// <param name="MessageId">The assistant message, when known.</param>
/// <param name="IsActive">Whether an operation is still running.</param>
/// <param name="StartedAt">When the first operation started.</param>
/// <param name="LastUpdatedAt">When an operation last changed.</param>
/// <param name="Operations">The operations, at most <see cref="CodingExploration.MaxOperations"/>.</param>
/// <param name="OmittedOperationCount">How many operations past those the row leaves out.</param>
/// <param name="Rows">The lines to show, at most 16: runs of reads joined, then searches and listings.</param>
public sealed record CodingExplorationRow(
    string GroupId,
    string? MessageId,
    bool IsActive,
    DateTimeOffset StartedAt,
    DateTimeOffset LastUpdatedAt,
    IReadOnlyList<CodingExplorationOperation> Operations,
    int OmittedOperationCount,
    IReadOnlyList<string> Rows);

/// <summary>One ReadFile, Grep, GlobSearch or ListDirectory call.</summary>
/// <param name="CallId">The call.</param>
/// <param name="ToolName">The tool.</param>
/// <param name="State">Where the call is.</param>
/// <param name="ArgsJson">The arguments, once known.</param>
/// <param name="StartedAt">When the call started.</param>
/// <param name="CompletedAt">When it ended.</param>
/// <param name="Summary">What its result said, once it returned.</param>
public sealed record CodingExplorationOperation(
    string CallId,
    string ToolName,
    CodingExplorationOperationState State,
    string? ArgsJson,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    CodingExplorationSummary? Summary)
{
    /// <summary>Whether the call ended.</summary>
    public bool IsComplete => State is CodingExplorationOperationState.Completed or CodingExplorationOperationState.Failed;
}

/// <summary>Where an exploration call is.</summary>
public enum CodingExplorationOperationState
{
    /// <summary>Known, not started.</summary>
    Pending,
    /// <summary>Running.</summary>
    Running,
    /// <summary>Returned.</summary>
    Completed,
    /// <summary>Failed.</summary>
    Failed
}

/// <summary>What an exploration call's result said.</summary>
public abstract record CodingExplorationSummary
{
    /// <summary>The path read or searched.</summary>
    public string? Path { get; init; }

    /// <summary>Whether the result was cut.</summary>
    public bool Truncated { get; init; }

    /// <summary>Why the result was cut.</summary>
    public string? TruncationReason { get; init; }

    /// <summary>Whether more can be read.</summary>
    public bool HasMore { get; init; }

    /// <summary>Whether the result was an error.</summary>
    public bool IsError { get; init; }

    /// <summary>The error, when the result was one.</summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>A result that could not be read.</summary>
public sealed record UnknownExplorationSummary : CodingExplorationSummary;

/// <summary>A ReadFile result.</summary>
public sealed record ReadFileExplorationSummary : CodingExplorationSummary
{
    /// <summary>The first line read.</summary>
    public int StartLine { get; init; }

    /// <summary>How many lines were read.</summary>
    public int LinesRead { get; init; }

    /// <summary>How many lines the file has.</summary>
    public int TotalLines { get; init; }

    /// <summary>How much of the file was read.</summary>
    public string? Coverage { get; init; }

    /// <summary>Whether the file was unchanged since it was last read.</summary>
    public bool Unchanged { get; init; }
}

/// <summary>A Grep result.</summary>
public sealed record GrepExplorationSummary : CodingExplorationSummary
{
    /// <summary>The pattern.</summary>
    public string? Pattern { get; init; }

    /// <summary>The output mode.</summary>
    public string? OutputMode { get; init; }

    /// <summary>How many results there are.</summary>
    public string? TotalResults { get; init; }

    /// <summary>How many matches there are.</summary>
    public string? TotalMatches { get; init; }

    /// <summary>The search status.</summary>
    public string? Status { get; init; }
}

/// <summary>A GlobSearch result.</summary>
public sealed record GlobExplorationSummary : CodingExplorationSummary
{
    /// <summary>The pattern searched.</summary>
    public string? Pattern { get; init; }

    /// <summary>The pattern as given.</summary>
    public string? OriginalPattern { get; init; }

    /// <summary>How many matches there are.</summary>
    public string? TotalMatches { get; init; }

    /// <summary>How many matches were read.</summary>
    public int MatchesRead { get; init; }

    /// <summary>How many matches were ignored.</summary>
    public int IgnoredCount { get; init; }
}

/// <summary>A ListDirectory result.</summary>
public sealed record ListDirectoryExplorationSummary : CodingExplorationSummary
{
    /// <summary>Whether the listing was recursive.</summary>
    public bool Recursive { get; init; }

    /// <summary>How many entries were read.</summary>
    public int EntriesRead { get; init; }

    /// <summary>How many entries there are.</summary>
    public string? TotalEntries { get; init; }

    /// <summary>How many entries were ignored.</summary>
    public int IgnoredCount { get; init; }
}
