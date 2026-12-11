namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// One command run by the coding harness's ExecuteCommand tool, as <see cref="CodingCommands"/> shows it: what ran,
/// where, how it ended, and a bounded window of its output.
/// </summary>
/// <param name="CommandId">The command's id; the row's id.</param>
/// <param name="ToolCallId">The ExecuteCommand call that ran it.</param>
/// <param name="FunctionName">The function that ran it.</param>
/// <param name="Command">The command line as given.</param>
/// <param name="DisplayCommand">The command line shortened for display (shell wrappers removed, long text clipped).</param>
/// <param name="BaseCommand">The program name.</param>
/// <param name="Category">What kind of command it is.</param>
/// <param name="WorkingDirectory">Where it ran.</param>
/// <param name="Shell">The shell that ran it, when known.</param>
/// <param name="State">Where it is in its life.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="CompletedAt">When it ended.</param>
/// <param name="BackgroundedAt">When it moved to the background.</param>
/// <param name="ProcessId">The process id.</param>
/// <param name="TimeoutMilliseconds">The timeout it ran under.</param>
/// <param name="ExitCode">The exit code, once it exited.</param>
/// <param name="CompletionKind">How it ended, once it ended.</param>
/// <param name="Duration">How long it ran, or has run so far.</param>
/// <param name="IsBackground">Whether it runs in the background.</param>
/// <param name="AutoBackgroundEligible">Whether it may be moved to the background automatically.</param>
/// <param name="OperationId">The background handle the model uses for it.</param>
/// <param name="OutputObserved">Whether any output was seen.</param>
/// <param name="OutputTruncated">Whether output was cut.</param>
/// <param name="OutputEventsSuppressed">Whether output events were suppressed.</param>
/// <param name="DrainTimedOut">Whether reading the last output timed out.</param>
/// <param name="BinaryOutputObserved">Whether binary output was seen.</param>
/// <param name="StdoutBytes">Bytes written to stdout.</param>
/// <param name="StderrBytes">Bytes written to stderr.</param>
/// <param name="CombinedOutputBytes">Bytes written to both streams.</param>
/// <param name="CombinedBytesDiscarded">Bytes not kept.</param>
/// <param name="Output">The output window: its first lines, then its last.</param>
/// <param name="OutputWindow">Where the window's head ends and how many lines it leaves out.</param>
/// <param name="TotalLineCount">How many output lines were seen in all.</param>
/// <param name="Artifacts">Where the full output was saved.</param>
/// <param name="Summary">A one-line summary (duration, size, exit), or empty while there is nothing to say.</param>
public sealed record CodingCommandRow(
    string CommandId,
    string ToolCallId,
    string FunctionName,
    string Command,
    string DisplayCommand,
    string BaseCommand,
    ExecuteCommandCategory Category,
    string WorkingDirectory,
    string? Shell,
    CodingCommandState State,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? BackgroundedAt,
    int? ProcessId,
    int? TimeoutMilliseconds,
    int? ExitCode,
    ExecuteCommandCompletionKind? CompletionKind,
    TimeSpan? Duration,
    bool IsBackground,
    bool AutoBackgroundEligible,
    string? OperationId,
    bool OutputObserved,
    bool OutputTruncated,
    bool OutputEventsSuppressed,
    bool DrainTimedOut,
    bool BinaryOutputObserved,
    long StdoutBytes,
    long StderrBytes,
    long CombinedOutputBytes,
    long CombinedBytesDiscarded,
    IReadOnlyList<CodingCommandOutputLine> Output,
    CodingCommandOutputWindow OutputWindow,
    int TotalLineCount,
    IReadOnlyList<CodingCommandArtifact> Artifacts,
    string Summary)
{
    /// <summary>Whether the command still runs, in the foreground or the background.</summary>
    public bool IsActive => State is CodingCommandState.Running or CodingCommandState.Backgrounded;

    /// <summary>The verb for the command's state: "Running", "Ran", "Failed" and so on.</summary>
    public string Verb => State switch
    {
        CodingCommandState.Running => "Running",
        CodingCommandState.Backgrounded => "Backgrounded",
        CodingCommandState.Completed => "Ran",
        CodingCommandState.Failed => "Failed",
        CodingCommandState.Cancelled => "Cancelled",
        CodingCommandState.TimedOut => "Timed out",
        _ => "Exited"
    };

    /// <summary>The row's label: the verb, or for a background command that ended, "Background command completed" and so on.</summary>
    public string Label => !IsBackground
        ? Verb
        : State switch
        {
            CodingCommandState.Completed => "Background command completed",
            CodingCommandState.Failed => "Background command failed",
            CodingCommandState.Cancelled => "Background command cancelled",
            CodingCommandState.TimedOut => "Background command timed out",
            CodingCommandState.Exited => "Background command exited",
            _ => Verb
        };
}

/// <summary>Where a command is in its life.</summary>
public enum CodingCommandState
{
    /// <summary>Running in the foreground.</summary>
    Running,
    /// <summary>Running in the background.</summary>
    Backgrounded,
    /// <summary>Exited with code 0.</summary>
    Completed,
    /// <summary>Exited with another code, or failed to start.</summary>
    Failed,
    /// <summary>Cancelled or stopped.</summary>
    Cancelled,
    /// <summary>Stopped by its timeout.</summary>
    TimedOut,
    /// <summary>Ended some other way.</summary>
    Exited
}

/// <summary>Which stream an output line came from.</summary>
public enum CodingCommandOutputStream
{
    /// <summary>Standard output.</summary>
    Stdout,
    /// <summary>Standard error.</summary>
    Stderr
}

/// <summary>One line of command output.</summary>
public sealed record CodingCommandOutputLine(CodingCommandOutputStream Stream, string Text);

/// <summary>How a row's output window was cut.</summary>
/// <param name="HeadLineCount">How many of the window's lines come from the start of the output.</param>
/// <param name="OmittedLineCount">How many lines the window leaves out between its head and its tail.</param>
/// <param name="Truncated">Whether output was cut anywhere.</param>
/// <param name="Suppressed">Whether output events were suppressed.</param>
/// <param name="Binary">Whether binary output was seen.</param>
public sealed record CodingCommandOutputWindow(int HeadLineCount, int OmittedLineCount, bool Truncated, bool Suppressed, bool Binary);

/// <summary>Where a command's output was saved.</summary>
/// <param name="Kind">Which output: stdout, stderr or combined, and "-local" for a local copy.</param>
/// <param name="Path">The artifact path.</param>
/// <param name="ContentId">The content id.</param>
public sealed record CodingCommandArtifact(string Kind, string? Path, string? ContentId);
