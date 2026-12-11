namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>One file the coding harness changed, with its diff and the latest diagnostics for the file.</summary>
/// <param name="Path">The file's path.</param>
/// <param name="DisplayPath">The path to show.</param>
/// <param name="Action">What was done: "Created", "Filled", "Rewrote", "Edited" or "Deleted".</param>
/// <param name="Kind">The kind of change.</param>
/// <param name="DiffStat">Lines added and removed.</param>
/// <param name="Hunks">The diff.</param>
/// <param name="HunksTruncated">Whether the diff was cut.</param>
/// <param name="Diagnostics">The latest diagnostics for the file, at most <see cref="CodingFileChanges.MaxDiagnostics"/>.</param>
/// <param name="DiagnosticsTruncated">Whether diagnostics were left out.</param>
public sealed record CodingFileChangeRow(
    string Path,
    string DisplayPath,
    string Action,
    CodingFileChangeKind Kind,
    CodingDiffStat DiffStat,
    IReadOnlyList<CodingDiffHunk> Hunks,
    bool HunksTruncated,
    IReadOnlyList<CodingDiagnostic> Diagnostics,
    bool DiagnosticsTruncated)
{
    /// <summary>The row's label, for example "• Edited src/Foo.cs (+1 -1)".</summary>
    public string Label => $"• {Action} {DisplayPath} (+{DiffStat.AddedLines} -{DiffStat.RemovedLines})";
}

/// <summary>Diagnostics for a file the thread has not changed.</summary>
/// <param name="Path">The file.</param>
/// <param name="ErrorCount">How many errors the file has.</param>
/// <param name="WarningCount">How many warnings it has.</param>
/// <param name="Diagnostics">The diagnostics, at most <see cref="CodingFileChanges.MaxDiagnostics"/>.</param>
/// <param name="Truncated">Whether diagnostics were left out.</param>
public sealed record CodingDiagnosticsRow(
    string Path,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<CodingDiagnostic> Diagnostics,
    bool Truncated);

/// <summary>The kind of a file change.</summary>
public enum CodingFileChangeKind
{
    /// <summary>The file was created.</summary>
    Created,
    /// <summary>The file was changed.</summary>
    Modified,
    /// <summary>The file was deleted.</summary>
    Deleted,
    /// <summary>The file was renamed.</summary>
    Renamed,
    /// <summary>Not known.</summary>
    Unknown
}

/// <summary>Lines added and removed.</summary>
public sealed record CodingDiffStat(int AddedLines, int RemovedLines);

/// <summary>One hunk of a diff.</summary>
public sealed record CodingDiffHunk(int OldStart, int OldLines, int NewStart, int NewLines, IReadOnlyList<CodingDiffLine> Lines);

/// <summary>One line of a diff hunk.</summary>
public sealed record CodingDiffLine(CodingDiffLineKind Kind, string Text);

/// <summary>Whether a diff line was kept, added or removed.</summary>
public enum CodingDiffLineKind
{
    /// <summary>Unchanged.</summary>
    Context,
    /// <summary>Added.</summary>
    Added,
    /// <summary>Removed.</summary>
    Removed
}

/// <summary>One diagnostic a language server reported.</summary>
/// <param name="Severity">How severe it is.</param>
/// <param name="Source">Where it came from.</param>
/// <param name="Code">Its code.</param>
/// <param name="Line">The line.</param>
/// <param name="Character">The character.</param>
/// <param name="Message">The message.</param>
public sealed record CodingDiagnostic(
    CodingDiagnosticSeverity Severity,
    string Source,
    string? Code,
    int Line,
    int Character,
    string Message);

/// <summary>How severe a diagnostic is.</summary>
public enum CodingDiagnosticSeverity
{
    /// <summary>An error.</summary>
    Error,
    /// <summary>A warning.</summary>
    Warning,
    /// <summary>Information.</summary>
    Information,
    /// <summary>A hint.</summary>
    Hint
}
