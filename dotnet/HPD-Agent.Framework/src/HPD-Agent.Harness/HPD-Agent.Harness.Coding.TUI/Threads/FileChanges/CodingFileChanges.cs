using HPD.Agent.TUI.Threads;
using HPDOS.ToolHarnesses.Middleware;

namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// Shows each file the coding harness changes as a <see cref="CodingFileChangeRow"/> with its diff. Language-server
/// diagnostics attach to the latest change row for their file; diagnostics with errors or warnings for a file the
/// thread has not changed get one <see cref="CodingDiagnosticsRow"/> per file. The EditFile and WriteFile calls that
/// change files are claimed, so their default tool rows are not shown; a call that changed nothing keeps its row.
/// </summary>
public sealed class CodingFileChanges : ThreadEventExtension<CodingFileChangesState>
{
    /// <summary>The extension's key.</summary>
    public const string ExtensionKey = "hpd.coding.file-changes";

    /// <summary>The most diagnostics a row keeps.</summary>
    public const int MaxDiagnostics = 64;

    /// <summary>Creates the extension.</summary>
    public CodingFileChanges() : base(ExtensionKey, static () => new CodingFileChangesState())
    {
    }

    /// <inheritdoc />
    public override bool Matches(AgentEvent @event) => @event is AgentFileEvent or LanguageServerDiagnosticsReceivedEvent;

    /// <inheritdoc />
    public override CodingFileChangesState Reduce(CodingFileChangesState state, AgentEvent @event, ThreadEventContext context)
    {
        switch (@event)
        {
            case AgentFileEvent change:
            {
                if (!string.IsNullOrWhiteSpace(change.ToolCallId))
                    context.Claim(change.ToolCallId);
                // A change read again is counted once; its row is written again, since a turn read again from its
                // start drops the rows it held.
                var (row, added) = state.Add(change);
                if (added || context.Phase != ThreadEventPhase.Live)
                    context.Items.Upsert(row.RowId, row.CreateRow());
                break;
            }
            case LanguageServerDiagnosticsReceivedEvent diagnostics:
            {
                state.Update(diagnostics);
                if (state.LatestChange(diagnostics.Path) is { } change)
                {
                    change.Diagnostics = diagnostics;
                    context.Items.Upsert(change.RowId, change.CreateRow());
                }
                else if (diagnostics.ErrorCount > 0 || diagnostics.WarningCount > 0 || diagnostics.DiagnosticsTruncated)
                {
                    context.Items.Upsert(
                        $"diagnostics:{CodingFileChangesState.NormalizePath(diagnostics.Path)}",
                        new CodingDiagnosticsRow(
                            diagnostics.Path,
                            diagnostics.ErrorCount,
                            diagnostics.WarningCount,
                            ToDiagnostics(diagnostics),
                            diagnostics.DiagnosticsTruncated || diagnostics.Diagnostics.Count > MaxDiagnostics));
                }
                break;
            }
        }
        return state;
    }

    internal static IReadOnlyList<CodingDiagnostic> ToDiagnostics(LanguageServerDiagnosticsReceivedEvent diagnostics)
        => diagnostics.Diagnostics
            .Take(MaxDiagnostics)
            .Select(static diagnostic => new CodingDiagnostic(
                diagnostic.Severity switch
                {
                    LanguageServerDiagnosticSeverity.Error => CodingDiagnosticSeverity.Error,
                    LanguageServerDiagnosticSeverity.Warning => CodingDiagnosticSeverity.Warning,
                    LanguageServerDiagnosticSeverity.Hint => CodingDiagnosticSeverity.Hint,
                    _ => CodingDiagnosticSeverity.Information
                },
                diagnostic.Source.ToString(),
                diagnostic.Code,
                diagnostic.Line,
                diagnostic.Character,
                diagnostic.Message))
            .ToArray();
}

/// <summary>The file changes and diagnostics <see cref="CodingFileChanges"/> has seen.</summary>
public sealed class CodingFileChangesState
{
    // Change ids remembered so a change read again is counted once.
    internal const int MaxRememberedChanges = 1024;
    internal const int MaxRecent = 50;

    private readonly Dictionary<string, CodingFileChange> _latestByPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LanguageServerDiagnosticsReceivedEvent> _diagnosticsByPath = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changedPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CodingFileChange> _byRowId = new(StringComparer.Ordinal);
    private readonly RecentIds _seen;
    private readonly List<CodingFileChangeRow> _recent = [];

    internal CodingFileChangesState()
    {
        _seen = new RecentIds(MaxRememberedChanges, id => _byRowId.Remove(id));
    }

    /// <summary>How many changes were made.</summary>
    public int ChangeCount { get; private set; }

    /// <summary>How many files were changed.</summary>
    public int ChangedPathCount => _changedPaths.Count;

    /// <summary>Lines added in all.</summary>
    public int AddedLines { get; private set; }

    /// <summary>Lines removed in all.</summary>
    public int RemovedLines { get; private set; }

    /// <summary>The file changed last.</summary>
    public string? LatestPath { get; private set; }

    /// <summary>The latest changes, newest first, at most 50.</summary>
    public IReadOnlyList<CodingFileChangeRow> Recent => _recent;

    /// <summary>Errors in the latest diagnostics received.</summary>
    public int ErrorCount { get; private set; }

    /// <summary>Warnings in the latest diagnostics received.</summary>
    public int WarningCount { get; private set; }

    /// <summary>The file the latest diagnostics were for.</summary>
    public string? LatestDiagnosticsPath { get; private set; }

    internal (CodingFileChange Change, bool Added) Add(AgentFileEvent evt)
    {
        var path = NormalizePath(evt.Path);
        var rowId = $"{path}:{(string.IsNullOrWhiteSpace(evt.ToolCallId) ? evt.EventId : evt.ToolCallId)}";
        if (_byRowId.TryGetValue(rowId, out var known))
            return (known, false);

        var change = new CodingFileChange(rowId, evt);
        _byRowId[rowId] = change;
        _seen.Add(rowId);
        if (_diagnosticsByPath.TryGetValue(path, out var diagnostics))
            change.Diagnostics = diagnostics;
        ChangeCount++;
        AddedLines += evt.DiffStat.AddedLines;
        RemovedLines += evt.DiffStat.RemovedLines;
        LatestPath = evt.DisplayPath;
        _changedPaths.Add(path);
        _latestByPath[path] = change;
        _latestByPath[NormalizePath(evt.DisplayPath)] = change;
        _recent.Insert(0, change.CreateRow());
        if (_recent.Count > MaxRecent)
            _recent.RemoveAt(_recent.Count - 1);
        return (change, true);
    }

    internal void Update(LanguageServerDiagnosticsReceivedEvent evt)
    {
        ErrorCount = evt.ErrorCount;
        WarningCount = evt.WarningCount;
        LatestDiagnosticsPath = evt.Path;
        _diagnosticsByPath[NormalizePath(evt.Path)] = evt;
    }

    internal CodingFileChange? LatestChange(string path) => _latestByPath.GetValueOrDefault(NormalizePath(path));

    internal static string NormalizePath(string path)
        => string.IsNullOrWhiteSpace(path) ? "" : path.Replace('\\', '/').Trim();
}

/// <summary>One file change and the diagnostics attached to it.</summary>
internal sealed class CodingFileChange(string rowId, AgentFileEvent change)
{
    public string RowId { get; } = rowId;

    public LanguageServerDiagnosticsReceivedEvent? Diagnostics { get; set; }

    public CodingFileChangeRow CreateRow()
        => new(
            change.Path,
            change.DisplayPath,
            ActionFor(change),
            change.MutationKind switch
            {
                CodingFileMutationKind.Created => CodingFileChangeKind.Created,
                CodingFileMutationKind.Deleted => CodingFileChangeKind.Deleted,
                CodingFileMutationKind.Changed => change.Created ? CodingFileChangeKind.Created : CodingFileChangeKind.Modified,
                _ => CodingFileChangeKind.Unknown
            },
            new CodingDiffStat(change.DiffStat.AddedLines, change.DiffStat.RemovedLines),
            change.Hunks.Select(static hunk => new CodingDiffHunk(
                hunk.OldStart,
                hunk.OldLines,
                hunk.NewStart,
                hunk.NewLines,
                hunk.Lines.Select(DiffLine).ToArray())).ToArray(),
            change.HunksTruncated,
            Diagnostics is null ? [] : CodingFileChanges.ToDiagnostics(Diagnostics),
            Diagnostics is not null &&
            (Diagnostics.DiagnosticsTruncated || Diagnostics.Diagnostics.Count > CodingFileChanges.MaxDiagnostics));

    private static string ActionFor(AgentFileEvent change)
        => change switch
        {
            FileWriteAppliedEvent { Mode: FileWriteMode.Create } => "Created",
            FileWriteAppliedEvent { Mode: FileWriteMode.FillEmpty } => "Filled",
            FileWriteAppliedEvent { Mode: FileWriteMode.Rewrite } => "Rewrote",
            FileEditAppliedEvent when change.Created => "Created",
            FileEditAppliedEvent when change.MutationKind == CodingFileMutationKind.Deleted => "Deleted",
            FileEditAppliedEvent => "Edited",
            _ => change.MutationKind switch
            {
                CodingFileMutationKind.Created => "Created",
                CodingFileMutationKind.Deleted => "Deleted",
                _ => "Edited"
            }
        };

    private static CodingDiffLine DiffLine(string raw)
        => raw.Length == 0
            ? new CodingDiffLine(CodingDiffLineKind.Context, "")
            : raw[0] switch
            {
                '+' => new CodingDiffLine(CodingDiffLineKind.Added, raw[1..]),
                '-' => new CodingDiffLine(CodingDiffLineKind.Removed, raw[1..]),
                ' ' => new CodingDiffLine(CodingDiffLineKind.Context, raw[1..]),
                _ => new CodingDiffLine(CodingDiffLineKind.Context, raw)
            };
}
