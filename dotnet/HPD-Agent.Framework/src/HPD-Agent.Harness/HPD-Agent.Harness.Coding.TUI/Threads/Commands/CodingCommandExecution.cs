using System.Globalization;
using System.Text;

namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>What <see cref="CodingCommands"/> knows about one command; it builds the command's row.</summary>
internal sealed class CodingCommandExecution
{
    private const int RowHeadLines = 6;
    private const int RowTailLines = 26;

    public CodingCommandExecution(string commandId, string toolCallId)
    {
        CommandId = commandId;
        ToolCallId = toolCallId;
    }

    public string CommandId { get; }
    public string ToolCallId { get; set; }
    public string FunctionName { get; set; } = "ExecuteCommand";
    public string Command { get; set; } = "";
    public string BaseCommand { get; set; } = "";
    public ExecuteCommandCategory Category { get; set; }
    public string WorkingDirectory { get; set; } = "";
    public string? Shell { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? BackgroundedAt { get; set; }
    public int? ProcessId { get; set; }
    public int? TimeoutMilliseconds { get; set; }
    public int? ExitCode { get; set; }
    public ExecuteCommandCompletionKind? CompletionKind { get; set; }
    public long? DurationMilliseconds { get; set; }
    public bool IsBackground { get; set; }
    public bool AutoBackgroundEligible { get; set; }
    public string? OperationId { get; set; }
    public bool OutputObserved { get; set; }
    public bool OutputTruncated { get; set; }
    public bool OutputEventsSuppressed { get; set; }
    public bool DrainTimedOut { get; set; }
    public bool BinaryOutputObserved { get; set; }
    public long StdoutBytes { get; set; }
    public long StderrBytes { get; set; }
    public long CombinedOutputBytes { get; set; }
    public long CombinedBytesDiscarded { get; set; }

    /// <summary>The highest cumulative byte count of an output chunk applied, so a chunk read twice is applied once.</summary>
    public long OutputWatermark { get; set; }

    /// <summary>The background output results already read into the output, by call id.</summary>
    public HashSet<string> OutputResults { get; } = new(StringComparer.Ordinal);

    public CodingCommandState State { get; set; } = CodingCommandState.Running;
    public CodingCommandOutputBuffer Output { get; } = new();
    public List<CodingCommandArtifact> Artifacts { get; } = [];

    /// <summary>The row last written, and the key it was written for.</summary>
    public CodingCommandRow? Row { get; set; }

    public string? RowKey { get; set; }

    public bool IsActive => State is CodingCommandState.Running or CodingCommandState.Backgrounded;

    public void ApplyBase(AgentCommandEvent evt)
    {
        ToolCallId = evt.ToolCallId;
        FunctionName = evt.FunctionName;
        Command = evt.Command;
        BaseCommand = evt.BaseCommand;
        Category = evt.Category;
        WorkingDirectory = evt.WorkingDirectory;
    }

    public void SetArtifact(string kind, string? path, string? contentId)
    {
        Artifacts.RemoveAll(artifact => artifact.Kind == kind);
        if (path is not null || contentId is not null)
            Artifacts.Add(new CodingCommandArtifact(kind, path, contentId));
    }

    public CodingCommandRow CreateRow()
    {
        var (lines, window) = Output.CreateWindow(RowHeadLines, RowTailLines);
        return new CodingCommandRow(
            CommandId,
            ToolCallId,
            FunctionName,
            Command,
            CodingCommandDisplayFormatter.Format(Command),
            BaseCommand,
            Category,
            WorkingDirectory,
            Shell,
            State,
            StartedAt,
            CompletedAt,
            BackgroundedAt,
            ProcessId,
            TimeoutMilliseconds,
            ExitCode,
            CompletionKind,
            DurationMilliseconds is { } duration ? TimeSpan.FromMilliseconds(duration) : null,
            IsBackground,
            AutoBackgroundEligible,
            OperationId,
            OutputObserved,
            OutputTruncated,
            OutputEventsSuppressed,
            DrainTimedOut,
            BinaryOutputObserved,
            StdoutBytes,
            StderrBytes,
            CombinedOutputBytes,
            CombinedBytesDiscarded,
            lines,
            window,
            Output.TotalLineCount,
            Artifacts.ToArray(),
            ShouldSummarize() ? BuildSummary() : "");
    }

    /// <summary>What a view of the row shows; a change that leaves this the same (progress alone) is not written.</summary>
    public static string KeyOf(CodingCommandRow row)
    {
        var key = new StringBuilder();
        key.Append(row.Label).Append('\u001f').Append(row.DisplayCommand).Append('\u001f');
        foreach (var line in row.Output)
            key.Append((int)line.Stream).Append(':').Append(line.Text).Append('\n');
        var window = row.OutputWindow;
        key.Append('\u001f').Append(window.OmittedLineCount.ToString(CultureInfo.InvariantCulture))
            .Append('\u001f').Append(window.HeadLineCount.ToString(CultureInfo.InvariantCulture))
            .Append('\u001f').Append(window.Truncated).Append(window.Suppressed).Append(window.Binary)
            .Append('\u001f').Append(row.Summary).Append('\u001f');
        foreach (var artifact in row.Artifacts)
            key.Append(artifact.Kind).Append(':').Append(artifact.Path).Append(':').Append(artifact.ContentId).Append('\n');
        return key.ToString();
    }

    private bool ShouldSummarize()
        => State != CodingCommandState.Running ||
           Output.TotalLineCount > 5 ||
           OutputTruncated ||
           OutputEventsSuppressed ||
           BinaryOutputObserved ||
           Artifacts.Count > 0;

    private string BuildSummary()
    {
        var parts = new List<string>();
        if (State == CodingCommandState.Backgrounded)
            parts.Add(OperationId is null ? "background" : $"background {OperationId}");
        if (DurationMilliseconds is { } duration && State != CodingCommandState.Running)
            parts.Add(CodingCommandText.FormatDuration(duration));

        var lineCount = Output.TotalLineCount;
        if (lineCount > 0)
            parts.Add(lineCount == 1 ? "1 line" : $"{lineCount} lines");
        var bytes = CombinedOutputBytes > 0 ? CombinedOutputBytes : StdoutBytes + StderrBytes;
        if (bytes > 0)
            parts.Add(CodingCommandText.FormatBytes(bytes));

        if (ExitCode is { } exitCode)
            parts.Add($"exit {exitCode}");
        else if (CompletionKind is { } kind && kind != ExecuteCommandCompletionKind.Completed)
            parts.Add(kind.ToString());
        if (OutputTruncated)
            parts.Add("output truncated");
        if (OutputEventsSuppressed)
            parts.Add("output suppressed");
        if (BinaryOutputObserved)
            parts.Add("binary output");
        if (Artifacts.Count > 0)
            parts.Add("artifacts");
        return parts.Count == 0 ? "running" : string.Join(" | ", parts);
    }
}

/// <summary>Text helpers shared by command rows and pages.</summary>
internal static class CodingCommandText
{
    /// <summary>A duration as "250ms" or "1.5s".</summary>
    public static string FormatDuration(long milliseconds)
        => milliseconds < 1_000
            ? $"{milliseconds}ms"
            : $"{TimeSpan.FromMilliseconds(milliseconds).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s";

    /// <summary>A byte count as "512B", "1.5KB" or "2MB".</summary>
    public static string FormatBytes(long bytes)
        => bytes < 1_024
            ? $"{bytes}B"
            : bytes < 1_024 * 1_024
                ? $"{(bytes / 1_024d).ToString("0.#", CultureInfo.InvariantCulture)}KB"
                : $"{(bytes / (1_024d * 1_024d)).ToString("0.#", CultureInfo.InvariantCulture)}MB";
}
