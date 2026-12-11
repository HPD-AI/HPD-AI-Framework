using System.Diagnostics;
using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.TUI.Components;
using HPD.TUI.Transcript;
using HPDOS.ToolHarnesses.Middleware;

namespace HPD.Agent.Harness.Coding.TUI.Tests;

/// <summary>Bounds that keep long-running and large coding work cheap to reduce and draw.</summary>
public sealed class CodingPerformanceTests
{
    private const int MaxCommandRowOutputLines = 32;
    private const int MaxExplorationDisplayRows = 16;

    // ---------------------------------------------------------------- commands

    [Fact]
    public void CommandOutput_ThousandChunks_StaysOneRow()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Started("dotnet test"));
        for (var i = 0; i < 1_000; i++)
            coding.Apply(events.Output($"line {i:D4}\n"));

        var row = coding.Rows().Should().ContainSingle().Subject;
        row.Id.Should().Be("cmd-1");
        row.Payload.Should().BeOfType<CodingCommandRow>();
    }

    [Fact]
    public void CommandOutput_ThousandChunks_RowOutputIsCapped()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Started("dotnet test"));
        for (var i = 0; i < 1_000; i++)
            coding.Apply(events.Output($"line {i:D4}\n"));

        var row = coding.Payloads<CodingCommandRow>().Single();
        row.Output.Count.Should().BeLessThanOrEqualTo(MaxCommandRowOutputLines);
        row.OutputWindow.OmittedLineCount.Should().BeGreaterThan(0);
        row.Output.Should().Contain(static line => line.Text.Contains("line 0999", StringComparison.Ordinal));
        row.Output.Should().NotContain(static line => line.Text.Contains("line 0500", StringComparison.Ordinal));
    }

    [Fact]
    public void CommandOutput_ThousandChunks_ReduceInReasonableTime()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();
        var stopwatch = Stopwatch.StartNew();

        coding.Apply(events.Started("dotnet test"));
        for (var i = 0; i < 1_000; i++)
            coding.Apply(events.Output($"line {i:D4} {new string('x', 64)}\n"));

        stopwatch.Stop();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "streaming one command should stay bounded enough for interactive use");
        coding.Payloads<CodingCommandRow>().Single().Output.Count.Should().BeLessThanOrEqualTo(MaxCommandRowOutputLines);
    }

    [Fact]
    public void CommandProgress_ThatChangesNothingShown_NeverRewritesTheRow()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Started("dotnet test"));
        var version = coding.Rows().Single().Version;
        for (var i = 1; i <= 1_000; i++)
            coding.Apply(events.Progress(elapsedMilliseconds: i * 10, stdoutBytes: i, stderrBytes: i % 3));

        coding.Rows().Single().Version.Should().Be(version);
    }

    [Fact]
    public void CommandOutput_NarrowWidth_DrawingAgainIsBounded()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Started("dotnet test"));
        for (var i = 0; i < 200; i++)
            coding.Apply(events.Output($"alpha-beta-gamma-delta-epsilon-zeta-eta-theta-iota-kappa-lambda {i:D4}\n"));

        var first = coding.Render(width: 24, height: 14);
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 25; i++)
            coding.Render(width: 24, height: 14).Should().Be(first);
        stopwatch.Stop();

        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "drawing the same narrow command row should stay cheap");
        first.Should().Contain("... +");
    }

    [Fact]
    public void CommandOutput_LongLines_StayClippedAndBounded()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();
        var longLine = string.Concat(new string('a', 4_200), "middle-secret", new string('z', 4_200), "\n");

        coding.Apply(events.Started("dotnet test"));
        for (var i = 0; i < 25; i++)
            coding.Apply(events.Output(longLine));

        var row = coding.Payloads<CodingCommandRow>().Single();
        row.Output.Count.Should().BeLessThanOrEqualTo(MaxCommandRowOutputLines);
        row.Output.Should().Contain(static line => line.Text.Contains("[line clipped]", StringComparison.Ordinal));
        row.Output.Should().NotContain(static line => line.Text.Contains("middle-secret", StringComparison.Ordinal));
        var rendered = coding.Render();
        rendered.Should().Contain("[line clipped]");
        rendered.Should().NotContain("middle-secret");
    }

    [Fact]
    public void CommandOutput_MixedStreams_StayBounded()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Started("dotnet test"));
        for (var i = 0; i < 500; i++)
        {
            coding.Apply(events.Output($"stdout {i:D4}\n"));
            coding.Apply(events.Output($"stderr {i:D4}\n", stream: ExecuteCommandStreamKind.Stderr));
        }

        coding.Rows().Should().ContainSingle();
        var row = coding.Payloads<CodingCommandRow>().Single();
        row.Output.Count.Should().BeLessThanOrEqualTo(MaxCommandRowOutputLines);
        row.OutputWindow.OmittedLineCount.Should().BeGreaterThan(0);
        row.Output.Should().Contain(static line => line.Stream == CodingCommandOutputStream.Stdout);
        row.Output.Should().Contain(static line => line.Stream == CodingCommandOutputStream.Stderr);
        row.Output.Should().Contain(static line => line.Text.Contains("stdout 0499", StringComparison.Ordinal));
        row.Output.Should().Contain(static line => line.Text.Contains("stderr 0499", StringComparison.Ordinal));
    }

    [Fact]
    public void EndedCommands_AreKeptWithinBounds()
    {
        var coding = new CodingProjection();

        for (var i = 0; i < CodingCommandsState.MaxEndedCommands + 50; i++)
        {
            var events = new CommandEvents($"cmd-{i}", $"call-{i}");
            coding.Apply(events.Started("dotnet test"), events.Exited(exitCode: 0));
        }

        coding.CommandState.Commands.Count.Should().BeLessThanOrEqualTo(CodingCommandsState.MaxEndedCommands);
    }

    // ---------------------------------------------------------------- exploration

    [Fact]
    public void Exploration_ManyCalls_RowIsBounded()
    {
        var coding = new CodingProjection();

        for (var i = 0; i < 100; i++)
            StartRead(coding, i);

        var row = coding.Payloads<CodingExplorationRow>().Should().ContainSingle().Subject;
        row.Operations.Count.Should().BeLessThanOrEqualTo(CodingExploration.MaxOperations);
        row.Rows.Count.Should().BeLessThanOrEqualTo(MaxExplorationDisplayRows);
        var rendered = coding.Render();
        rendered.Should().Contain("+36 more exploration operations");
        rendered.Should().NotContain("File099.cs");
    }

    [Fact]
    public void Exploration_RepeatedUpdates_DoNotGrowTheRow()
    {
        var coding = new CodingProjection();

        for (var i = 0; i < 80; i++)
        {
            StartGrep(coding, i);
            coding.Apply(new ToolCallResultEvent(
                $"call-grep-{i:D3}",
                new ToolResultPayload(Text:
                    $"""<grep path="src" pattern="Pattern{i:D3}" results_read="1" total_results="1" total_matches="1" truncated="false" status="ok" />"""),
                Name: "Grep")
            {
                Disposition = FunctionInvocationDisposition.Success,
                MessageId = "msg-1"
            });
        }

        var row = coding.Payloads<CodingExplorationRow>().Should().ContainSingle().Subject;
        row.Operations.Count.Should().BeLessThanOrEqualTo(CodingExploration.MaxOperations);
        row.Rows.Count.Should().BeLessThanOrEqualTo(MaxExplorationDisplayRows);
        var rendered = coding.Render(height: 48);
        rendered.Split('\n').Length.Should().BeLessThan(32);
        rendered.Should().Contain("+16 more exploration operations");
        rendered.Should().NotContain("Pattern079");
    }

    [Fact]
    public void Exploration_ReplacedRenderer_KeepsOneRow()
    {
        var coding = new CodingProjection();

        for (var i = 0; i < 20; i++)
            StartRead(coding, i);

        var renderers = new TranscriptRenderers().AddCodingCells().Add<CodingExplorationCell>(_ => new Text("custom exploration row"));
        coding.Payloads<CodingExplorationRow>().Should().ContainSingle();
        coding.Render(renderers: renderers).Should().Contain("custom exploration row");
    }

    [Fact]
    public void Exploration_SettledGroups_AreKeptWithinBounds()
    {
        var coding = new CodingProjection();

        for (var i = 0; i < 200; i++)
            coding.Apply(CodingExplorationTests.Complete($"call-{i}", "ReadFile", $"msg-{i}", """{"path":"a.cs"}""", """<file path="a.cs" lines_read="1" />"""));

        coding.ExplorationState.ActiveOperationCount.Should().Be(0);
        coding.ExplorationState.GroupCount.Should().Be(CodingExplorationState.MaxSettledGroups);
        coding.Rows().Should().HaveCount(200);
    }

    // ---------------------------------------------------------------- file changes

    [Fact]
    public void FileChange_LargeDiff_ShowsEveryHunk()
    {
        var coding = new CodingProjection();

        coding.Apply(LargeMutation(hunkCount: 20, linesPerHunk: 20));

        var rendered = coding.Render(width: 180, height: 440);
        rendered.Should().Contain("added 0017");
        rendered.Should().Contain("added 0399");
        rendered.Should().NotContain("diff truncated");
    }

    [Fact]
    public void FileChange_LargeDiff_RowKeepsEveryHunk()
    {
        var coding = new CodingProjection();

        coding.Apply(LargeMutation(hunkCount: 20, linesPerHunk: 20));

        var row = coding.Payloads<CodingFileChangeRow>().Single();
        row.Hunks.Sum(static hunk => hunk.Lines.Count).Should().Be(400);
        row.HunksTruncated.Should().BeFalse();
    }

    [Fact]
    public void FileChange_TruncatedEvent_ShowsTheMarker()
    {
        var coding = new CodingProjection();

        coding.Apply(LargeMutation(hunkCount: 2, linesPerHunk: 2, hunksTruncated: true));

        var row = coding.Payloads<CodingFileChangeRow>().Single();
        row.Hunks.Sum(static hunk => hunk.Lines.Count).Should().Be(4);
        row.HunksTruncated.Should().BeTrue();
        var rendered = coding.Render(height: 20);
        rendered.Should().Contain("added 0003");
        rendered.Should().Contain("diff truncated");
    }

    [Fact]
    public void Diagnostics_Many_ShownLinesAreCapped()
    {
        var coding = new CodingProjection();

        coding.Apply(Diagnostics(count: 100));

        var row = coding.Payloads<CodingDiagnosticsRow>().Single();
        row.Diagnostics.Count.Should().BeLessThanOrEqualTo(CodingFileChanges.MaxDiagnostics);
        row.Truncated.Should().BeTrue();
        var rendered = coding.Render(height: 80);
        rendered.Split('\n').Length.Should().BeLessThan(14);
        rendered.Should().Contain("diagnostics omitted");
        rendered.Should().Contain("CS0000");
        rendered.Should().NotContain("CS0099");
    }

    [Fact]
    public void Diagnostics_ForAChangedFile_RewriteItsRowOnce()
    {
        var coding = new CodingProjection();

        coding.Apply(LargeMutation(hunkCount: 2, linesPerHunk: 4));
        var version = coding.Rows().Single().Version;
        coding.Apply(Diagnostics(count: 100));

        var row = coding.Rows().Should().ContainSingle().Subject;
        row.Version.Should().Be(version + 1);
        var change = row.Payload.Should().BeOfType<CodingFileChangeRow>().Subject;
        change.Diagnostics.Count.Should().BeLessThanOrEqualTo(CodingFileChanges.MaxDiagnostics);
        change.DiagnosticsTruncated.Should().BeTrue();
    }

    private static void StartRead(CodingProjection coding, int index)
    {
        var callId = $"call-read-{index:D3}";
        coding.Apply(
            new ToolCallStartEvent(callId, "ReadFile", "msg-1"),
            new ToolCallArgsEvent(callId, $$"""{"path":"src/File{{index:D3}}.cs"}"""));
    }

    private static void StartGrep(CodingProjection coding, int index)
    {
        var callId = $"call-grep-{index:D3}";
        coding.Apply(
            new ToolCallStartEvent(callId, "Grep", "msg-1"),
            new ToolCallArgsEvent(callId, $$"""{"pattern":"Pattern{{index:D3}}","path":"src"}"""));
    }

    private static FileEditAppliedEvent LargeMutation(int hunkCount, int linesPerHunk, bool hunksTruncated = false)
        => CodingFileChangesTests.EditMutation("evt-large-edit", "call-large-edit") with
        {
            Hunks = Enumerable.Range(0, hunkCount)
                .Select(i => new FileMutationHunk(
                    OldStart: (i * linesPerHunk) + 1,
                    OldLines: linesPerHunk,
                    NewStart: (i * linesPerHunk) + 1,
                    NewLines: linesPerHunk,
                    Lines: Enumerable.Range(0, linesPerHunk)
                        .Select(j => $"+added {(i * linesPerHunk) + j:D4} {new string('x', 120)}")
                        .ToArray()))
                .ToArray(),
            HunksTruncated = hunksTruncated,
            DiffStat = new FileMutationDiffStat(
                AddedLines: hunkCount * linesPerHunk,
                RemovedLines: 0,
                AddedChars: hunkCount * linesPerHunk * 120,
                RemovedChars: 0),
            EditCount = hunkCount,
            ReplacementCount = hunkCount
        };

    private static LanguageServerDiagnosticsReceivedEvent Diagnostics(int count)
        => CodingFileChangesTests.Diagnostics("/repo/src/Foo.cs", "src/Foo.cs") with
        {
            EventId = "evt-many-diagnostics",
            ErrorCount = count,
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
                    Message = $"Diagnostic {i}"
                })
                .ToArray()
        };
}
