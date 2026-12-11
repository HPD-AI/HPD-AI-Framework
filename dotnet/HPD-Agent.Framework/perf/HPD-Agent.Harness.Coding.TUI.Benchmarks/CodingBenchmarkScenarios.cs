using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Rendering;
using HPD.TUI.Transcript;
using HPDOS.ToolHarnesses.Middleware;
using MiddlewareFileMutationHunk = HPDOS.ToolHarnesses.Middleware.FileMutationHunk;

namespace HPD.Agent.Harness.Coding.TUI.Benchmarks;

/// <summary>
/// A thread projection with every coding extension and a transcript kept in step with its rows, the way
/// <see cref="HPD.Agent.TUI.AgentTranscriptMapping"/> keeps one: a row's cell is created again only when the row changes.
/// </summary>
public sealed class CodingBenchmarkState
{
    private readonly Dictionary<string, long> _versions = new(StringComparer.Ordinal);
    // One view per height, kept across draws as a terminal keeps its view.
    private readonly Dictionary<int, TranscriptView> _views = [];

    public CodingBenchmarkState()
    {
        Projection = new ThreadProjection(new ThreadProjectionOptions
        {
            Extensions =
            [
                new CodingExploration(), new CodingCommands(), new CodingFileChanges(), new CodingDebugger(),
                new CodingLanguageServers(), new CodingSubAgents(), new CodingHarnessTools()
            ]
        });
    }

    public ThreadProjection Projection { get; }

    public TranscriptModel Transcript { get; } = new();

    public void Apply(AgentEvent @event)
    {
        Projection.Apply(@event);
        Sync();
    }

    public string Render(int width, int height)
    {
        if (!_views.TryGetValue(height, out var view))
        {
            view = new TranscriptView(Transcript, CodingBenchmarkScenarios.Renderers,
                new TranscriptViewOptions { Height = Math.Max(1, height - 2) });
            _views[height] = view;
        }
        return TuiCapture.RenderToString(view, width, height, trimTrailingBlankLines: false);
    }

    private void Sync()
    {
        foreach (var item in Projection.Timeline)
        {
            switch (item)
            {
                case ThreadExtensionItem extension:
                    Write(extension.Row);
                    break;
                case ThreadWorkItem work:
                    foreach (var part in work.Work.Parts.OfType<ThreadExtensionPart>())
                        Write(part.Row);
                    break;
            }
        }
    }

    private void Write(ThreadExtensionRow row)
    {
        if (_versions.TryGetValue(row.ItemId, out var version) && version == row.Version)
            return;
        _versions[row.ItemId] = row.Version;
        if (CodingBenchmarkScenarios.Cell(row.Payload) is { } cell)
            Transcript.UpsertLive(new TranscriptEntry(row.ItemId, cell, row.ItemId, row.Depth, State: TranscriptEntryState.Live));
    }
}

internal static class CodingBenchmarkScenarios
{
    public static TranscriptRenderers Renderers { get; } = new TranscriptRenderers().AddCodingCells();

    // The cells CodingTranscript.AddCodingItems creates.
    public static TranscriptCell? Cell(object payload)
        => payload switch
        {
            CodingExplorationRow row => new CodingExplorationCell(row),
            CodingCommandRow row => new CodingCommandCell(row),
            CodingFileChangeRow row => new CodingFileChangeCell(row),
            CodingDiagnosticsRow row => new CodingDiagnosticsCell(row),
            CodingHarnessToolsRow row => new CodingHarnessToolsCell(row),
            CodingSubAgentRow row => new CodingSubAgentCell(row),
            CodingDebugActivityRow row => new CodingDebugActivityCell(row),
            CodingDebugStoppedRow row => new CodingDebugStoppedCell(row),
            CodingDebugBreakpointsRow row => new CodingDebugBreakpointsCell(row),
            _ => null
        };

    public static CodingBenchmarkState CreateState() => new();

    public static string RenderTranscript(CodingBenchmarkState state, int width = 100, int height = 24)
        => state.Render(width, height);

    private static long _combinedBytes;

    public static void PopulateCommand(
        CodingBenchmarkState state,
        int chunks,
        ExecuteCommandStreamKind stream = ExecuteCommandStreamKind.Stdout,
        string? line = null)
    {
        state.Apply(Started("dotnet test"));
        var text = line ?? $"line {new string('x', 80)}\n";
        for (var i = 0; i < chunks; i++)
            state.Apply(Output($"{i:D4} {text}", stream));
    }

    public static ExecuteCommandProcessStartedEvent Started(string command)
        => new()
        {
            EventFlowId = "cmd-1",
            ToolCallId = "call-1",
            FunctionName = "ExecuteCommand",
            CommandId = "cmd-1",
            Command = command,
            BaseCommand = command.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? command,
            Category = ExecuteCommandCategory.Test,
            WorkingDirectory = "/repo",
            Shell = "zsh",
            StartedAt = DateTimeOffset.Parse("2026-06-06T12:00:00Z"),
            Background = false,
            AutoBackgroundEligible = true,
            ProcessId = 123,
            TimeoutMilliseconds = 120_000
        };

    public static ExecuteCommandOutputChunkEvent Output(
        string text,
        ExecuteCommandStreamKind stream = ExecuteCommandStreamKind.Stdout)
        => new()
        {
            EventFlowId = "cmd-1",
            ToolCallId = "call-1",
            FunctionName = "ExecuteCommand",
            CommandId = "cmd-1",
            Command = "dotnet test",
            BaseCommand = "dotnet",
            Category = ExecuteCommandCategory.Test,
            WorkingDirectory = "/repo",
            Stream = stream,
            Text = text,
            ObservedAt = DateTimeOffset.Parse("2026-06-06T12:00:01Z"),
            // Cumulative, as the harness counts: an output chunk is applied once by its count.
            StreamBytesObserved = Interlocked.Add(ref _combinedBytes, text.Length),
            CombinedBytesObserved = _combinedBytes,
            Truncated = false,
            Suppressed = false,
            Binary = false
        };

    public static void PopulateExploration(CodingBenchmarkState state, int operations)
    {
        for (var i = 0; i < operations; i++)
        {
            var callId = $"call-read-{i:D3}";
            state.Apply(new ToolCallStartEvent(callId, "ReadFile", "msg-1"));
            state.Apply(new ToolCallArgsEvent(callId, $$"""{"path":"src/File{{i:D3}}.cs"}"""));
        }
    }

    public static FileEditAppliedEvent Mutation(int hunkCount, int linesPerHunk)
        => new()
        {
            EventId = "evt-large-edit",
            ToolCallId = "call-large-edit",
            FunctionName = "EditFile",
            Path = "/repo/src/Foo.cs",
            DisplayPath = "src/Foo.cs",
            MutationKind = CodingFileMutationKind.Changed,
            Created = false,
            Changed = true,
            Before = Snapshot("before"),
            After = Snapshot("after"),
            TextEdits = [],
            Hunks = Enumerable.Range(0, hunkCount)
                .Select(i => new MiddlewareFileMutationHunk(
                    OldStart: (i * linesPerHunk) + 1,
                    OldLines: linesPerHunk,
                    NewStart: (i * linesPerHunk) + 1,
                    NewLines: linesPerHunk,
                    Lines: Enumerable.Range(0, linesPerHunk)
                        .Select(j => $"+added {((i * linesPerHunk) + j):D4} {new string('x', 120)}")
                        .ToArray()))
                .ToArray(),
            HunksTruncated = false,
            DiffStat = new HPDOS.ToolHarnesses.Middleware.FileMutationDiffStat(
                AddedLines: hunkCount * linesPerHunk,
                RemovedLines: 0,
                AddedChars: hunkCount * linesPerHunk * 120,
                RemovedChars: 0),
            Notes = [],
            EditCount = hunkCount,
            ReplacementCount = hunkCount,
            Replacements = [],
            Normalizations = []
        };

    public static LanguageServerDiagnosticsReceivedEvent Diagnostics(int count)
        => new()
        {
            EventId = "evt-many-diagnostics",
            Path = "/repo/src/Foo.cs",
            Uri = "file:///repo/src/Foo.cs",
            ErrorCount = count,
            WarningCount = 0,
            InformationCount = 0,
            HintCount = 0,
            DiagnosticSetCount = count,
            Diagnostics = Enumerable.Range(0, count)
                .Select(i => new LanguageServerDiagnosticSummary
                {
                    Path = "src/Foo.cs",
                    ServerId = "csharp",
                    Source = LanguageServerDiagnosticSource.Publish,
                    Severity = LanguageServerDiagnosticSeverity.Error,
                    Line = i + 1,
                    Character = 1,
                    Code = $"CS{i:D4}",
                    Message = $"diagnostic {i:D4} {new string('m', 120)}"
                })
                .ToArray(),
            DiagnosticsTruncated = false
        };

    private static FileMutationSnapshot Snapshot(string text)
        => new(
            Text: text,
            ContentHash: "hash",
            ByteLength: text.Length,
            LineCount: text.Split('\n').Length,
            EncodingName: "utf-8",
            HasBom: false,
            LineEnding: "\n",
            LastWriteTimeUtc: DateTimeOffset.Parse("2026-06-06T12:00:00Z"),
            TextOmitted: false,
            OmissionReason: null);
}
