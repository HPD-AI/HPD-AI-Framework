using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.Serialization;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Transcript;
using HPDOS.ToolHarnesses.Middleware;

namespace HPD.Agent.Harness.Coding.TUI.Tests;

public sealed class CodingFileChangesTests
{
    private static readonly AgentEventCodec Codec = AgentEventComposition.Create([
        CoreAgentEventModule.Fragment,
        HPD_Agent_Harness_CodingGeneratedAgentEventModule.Fragment
    ]).Codec;

    [Fact]
    public void LanguageServerStatus_OnlyLiveSnapshotsAreKept()
    {
        var status = new LanguageServerStatusSnapshotEvent
        {
            Servers = [new LanguageServerStatusSnapshot { ServerId = "typescript", Root = "/repo", Status = LanguageServerStatusKind.Running }]
        };
        var historical = new CodingProjection();
        var live = new CodingProjection();

        historical.Projection.Apply(status, new ThreadEventContext { Phase = ThreadEventPhase.Replay });
        historical.Projection.Apply(status, new ThreadEventContext { Phase = ThreadEventPhase.Rehydrate });
        live.Apply(status);

        historical.ServerState.Servers.Should().BeEmpty();
        live.ServerState.Servers.Should().ContainSingle().Which.ServerId.Should().Be("typescript");
        live.Rows().Should().BeEmpty();
    }

    [Fact]
    public void LanguageServerStatus_ASnapshotReplacesTheList()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new LanguageServerStatusSnapshotEvent
            {
                Servers =
                [
                    new LanguageServerStatusSnapshot { ServerId = "typescript", Root = "/repo", Status = LanguageServerStatusKind.Running },
                    new LanguageServerStatusSnapshot { ServerId = "csharp", Root = "/repo", Status = LanguageServerStatusKind.Starting }
                ]
            },
            new LanguageServerStatusSnapshotEvent
            {
                Servers = [new LanguageServerStatusSnapshot { ServerId = "csharp", Root = "/repo", Status = LanguageServerStatusKind.Unavailable, Message = "dotnet not found" }]
            });

        coding.ServerState.Servers.Should().ContainSingle().Which.Status.Should().Be(LanguageServerStatusKind.Unavailable);
        var page = CodingCells.Plain(new LanguageServerStatusPage(coding.Projection, coding.Servers));
        page.Should().Contain("Language servers");
        page.Should().Contain("• csharp  unavailable  /repo");
        page.Should().Contain("dotnet not found");
        page.Should().NotContain("typescript");
    }

    [Fact]
    public void LanguageServerPage_SaysWhenNoneAreActive()
    {
        var coding = new CodingProjection();

        CodingCells.Plain(new LanguageServerStatusPage(coding.Projection, coding.Servers))
            .Should().Contain("No language servers are active in this runtime.");
    }

    [Fact]
    public void EditApplied_ShowsACompactDiff()
    {
        var coding = new CodingProjection();

        coding.Apply(EditMutation());

        coding.Payloads<CodingFileChangeRow>().Should().ContainSingle().Which.DisplayPath.Should().Be("src/Foo.cs");
        var rendered = coding.Render();
        rendered.Should().Contain("• Edited src/Foo.cs (+1 -1)");
        rendered.Should().Contain("1   public sealed class Foo");
        rendered.Should().Contain("2 -     private string _oldName;");
        rendered.Should().Contain("2 +     private string _name;");
    }

    [Fact]
    public void EditAndWriteCalls_AreClaimedByTheirChange()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("call-edit-1", "EditFile", "a1"),
            new ToolCallStartEvent("call-edit-2", "EditFile", "a1"),
            EditMutation());

        coding.Tool("call-edit-1").IsClaimed.Should().BeTrue();
        // An edit that changed nothing keeps its default row, with its error.
        coding.Tool("call-edit-2").IsClaimed.Should().BeFalse();
    }

    [Fact]
    public void ReplacedRenderer_KeepsTheRow()
    {
        var coding = new CodingProjection();
        coding.Apply(EditMutation());

        var renderers = new TranscriptRenderers().AddCodingCells().Add<CodingFileChangeCell>(_ => new Text("custom mutation row"));

        coding.Payloads<CodingFileChangeRow>().Should().ContainSingle();
        coding.Render(renderers: renderers).Should().Contain("custom mutation row");
    }

    [Fact]
    public void EditApplied_DrawsAddedAndRemovedBands()
    {
        var coding = new CodingProjection();

        coding.Apply(EditMutation());

        var rendered = coding.RenderAnsi();
        rendered.Should().Contain("48;2;82;34;30");
        rendered.Should().Contain("48;2;24;62;38");
    }

    [Fact]
    public void CustomTheme_StylesTheDiff()
    {
        var theme = new CodingHarnessTuiTheme
        {
            Label = new Style(new Color(201, 82, 221), Color.Default, TextAttributes.Bold),
            DiffAdded = new Style(new Color(70, 220, 120), new Color(10, 40, 20)),
            DiffRemoved = new Style(new Color(245, 95, 95), new Color(45, 15, 15)),
            DiffContext = new Style(new Color(205, 210, 215), Color.Default),
            DiffGutter = new Style(new Color(110, 120, 130), Color.Default)
        };
        var coding = new CodingProjection();

        coding.Apply(EditMutation());

        var rendered = coding.RenderAnsi(theme: theme);
        rendered.Should().Contain("38;2;201;82;221");
        rendered.Should().Contain("38;2;70;220;120");
        rendered.Should().Contain("48;2;10;40;20");
        rendered.Should().Contain("38;2;245;95;95");
        rendered.Should().Contain("48;2;45;15;15");
        rendered.Should().Contain("38;2;205;210;215");
        rendered.Should().Contain("38;2;110;120;130");
    }

    [Fact]
    public void WriteCreate_SaysCreated()
    {
        var coding = new CodingProjection();

        coding.Apply(WriteMutation(FileWriteMode.Create));

        coding.Render().Should().Contain("• Created test/FooTests.cs (+2 -0)");
    }

    [Fact]
    public void WriteCreate_ShowsTheWholeDiff()
    {
        var coding = new CodingProjection();

        coding.Apply(WriteMutation(FileWriteMode.Create, lineCount: 24));

        var row = coding.Payloads<CodingFileChangeRow>().Should().ContainSingle().Subject;
        row.HunksTruncated.Should().BeFalse();
        row.Hunks.Sum(static hunk => hunk.Lines.Count).Should().Be(24);
        var rendered = coding.Render(height: 40);
        rendered.Should().Contain("1 + line 001");
        rendered.Should().Contain("24 + line 024");
        rendered.Should().NotContain("diff truncated");
    }

    [Fact]
    public void AChangeReadAgain_IsCountedOnce()
    {
        var coding = new CodingProjection();
        var mutation = WriteMutation(FileWriteMode.Create);

        coding.Apply(mutation, mutation).Replay(mutation);

        coding.Rows().Should().ContainSingle();
        coding.FileState.ChangeCount.Should().Be(1);
        coding.FileState.AddedLines.Should().Be(2);
        var rendered = coding.Render();
        rendered.Should().Contain("Created test/FooTests.cs (+2 -0)");
        rendered.Should().NotContain("+4 -0");
    }

    [Fact]
    public void PersistedEdit_ShowsItsDiff()
    {
        var coding = new CodingProjection();

        coding.Apply(RoundTrip(MultiHunkEditMutation()));

        coding.Payloads<CodingFileChangeRow>().Should().ContainSingle().Which.Hunks.Should().HaveCount(2);
        var rendered = coding.Render();
        rendered.Should().Contain("• Edited src/Foo.cs (+2 -2)");
        rendered.Should().Contain("10 - old value");
        rendered.Should().Contain("10 + new value");
        rendered.Should().Contain("80 - old tail");
        rendered.Should().Contain("80 + new tail");
        rendered.Should().NotContain("diff truncated");
    }

    [Fact]
    public void PersistedEdit_ShowsItsTruncationMarker()
    {
        var coding = new CodingProjection();

        coding.Apply(RoundTrip(MultiHunkEditMutation(hunksTruncated: true)));

        var rendered = coding.Render();
        rendered.Should().Contain("10 + new value");
        rendered.Should().Contain("80 + new tail");
        rendered.Should().Contain("diff truncated");
    }

    [Fact]
    public void Diagnostics_AttachToTheLatestChangeOfTheirPath()
    {
        var coding = new CodingProjection();

        coding.Apply(EditMutation(), Diagnostics(path: "/repo/src/Foo.cs", displayPath: "src/Foo.cs"));

        coding.Rows().Should().ContainSingle();
        coding.Payloads<CodingFileChangeRow>().Single().Diagnostics.Should().ContainSingle();
        coding.FileState.ErrorCount.Should().Be(1);
        var rendered = coding.Render();
        rendered.Should().Contain("Diagnostics");
        rendered.Should().Contain("CS1002");
        rendered.Should().Contain("Missing semicolon");
    }

    [Fact]
    public void Diagnostics_WithoutAChange_ShowOneRowPerPath()
    {
        var coding = new CodingProjection();

        coding.Apply(
            Diagnostics(path: "/repo/src/Foo.cs", displayPath: "src/Foo.cs"),
            Diagnostics(path: "/repo/src/Foo.cs", displayPath: "src/Foo.cs", code: "CS0103") with { EventId = "evt-diagnostics-2" });

        var row = coding.Rows().Should().ContainSingle().Subject;
        row.Payload.Should().BeOfType<CodingDiagnosticsRow>().Which.Path.Should().Be("/repo/src/Foo.cs");
        var rendered = coding.Render();
        rendered.Should().Contain("• Diagnostics /repo/src/Foo.cs");
        rendered.Should().Contain("CS0103");
        rendered.Should().NotContain("CS1002");
    }

    [Fact]
    public void Diagnostics_KeepAtMost64()
    {
        var coding = new CodingProjection();
        var many = Diagnostics(path: "/repo/src/Foo.cs", displayPath: "src/Foo.cs") with
        {
            Diagnostics = Enumerable.Range(1, 80).Select(static line => new LanguageServerDiagnosticSummary
            {
                Path = "src/Foo.cs",
                ServerId = "csharp",
                Source = LanguageServerDiagnosticSource.Publish,
                Severity = LanguageServerDiagnosticSeverity.Error,
                Line = line,
                Character = 1,
                Code = "CS1002",
                Message = "Missing semicolon"
            }).ToArray()
        };

        coding.Apply(many);

        var row = coding.Payloads<CodingDiagnosticsRow>().Should().ContainSingle().Subject;
        row.Diagnostics.Should().HaveCount(CodingFileChanges.MaxDiagnostics);
        row.Truncated.Should().BeTrue();
    }

    [Fact]
    public void CustomTheme_StylesDiagnostics()
    {
        var theme = new CodingHarnessTuiTheme
        {
            Label = new Style(new Color(201, 82, 221), Color.Default, TextAttributes.Bold),
            Muted = new Style(new Color(110, 120, 130), Color.Default),
            DiagnosticError = new Style(new Color(255, 70, 80), Color.Default),
            DiagnosticWarning = new Style(new Color(245, 190, 80), Color.Default)
        };
        var coding = new CodingProjection();

        coding.Apply(Diagnostics(
            path: "/repo/src/Foo.cs",
            displayPath: "src/Foo.cs",
            severity: LanguageServerDiagnosticSeverity.Warning,
            code: "CS8618"));

        var rendered = coding.RenderAnsi(theme: theme);
        rendered.Should().Contain("38;2;201;82;221");
        rendered.Should().Contain("38;2;110;120;130");
        rendered.Should().Contain("38;2;245;190;80");
    }

    internal static FileEditAppliedEvent EditMutation(string eventId = "evt-edit-1", string toolCallId = "call-edit-1")
        => new()
        {
            EventId = eventId,
            ToolCallId = toolCallId,
            FunctionName = "EditFile",
            Path = "/repo/src/Foo.cs",
            DisplayPath = "src/Foo.cs",
            MutationKind = CodingFileMutationKind.Changed,
            Created = false,
            Changed = true,
            Before = Snapshot("public sealed class Foo\n    private string _oldName;\n"),
            After = Snapshot("public sealed class Foo\n    private string _name;\n"),
            TextEdits = [],
            Hunks =
            [
                new FileMutationHunk(
                    OldStart: 1,
                    OldLines: 2,
                    NewStart: 1,
                    NewLines: 2,
                    Lines:
                    [
                        " public sealed class Foo",
                        "-    private string _oldName;",
                        "+    private string _name;"
                    ])
            ],
            HunksTruncated = false,
            DiffStat = new FileMutationDiffStat(AddedLines: 1, RemovedLines: 1, AddedChars: 5, RemovedChars: 8),
            Notes = [],
            EditCount = 1,
            ReplacementCount = 1,
            Replacements = [],
            Normalizations = []
        };

    private static FileEditAppliedEvent MultiHunkEditMutation(bool hunksTruncated = false)
        => EditMutation() with
        {
            EventId = "evt-edit-multi-hunk",
            ToolCallId = "call-edit-multi-hunk",
            Before = Snapshot("old value\nold tail\n"),
            After = Snapshot("new value\nnew tail\n"),
            Hunks =
            [
                new FileMutationHunk(OldStart: 10, OldLines: 1, NewStart: 10, NewLines: 1, Lines: ["-old value", "+new value"]),
                new FileMutationHunk(OldStart: 80, OldLines: 1, NewStart: 80, NewLines: 1, Lines: ["-old tail", "+new tail"])
            ],
            HunksTruncated = hunksTruncated,
            DiffStat = new FileMutationDiffStat(AddedLines: 2, RemovedLines: 2, AddedChars: 18, RemovedChars: 18)
        };

    internal static FileWriteAppliedEvent WriteMutation(FileWriteMode mode, int lineCount = 2, string eventId = "evt-write-1")
    {
        var lines = lineCount == 2
            ? ["+using Xunit;", "+public sealed class FooTests"]
            : Enumerable.Range(1, lineCount).Select(static i => $"+line {i:D3}").ToArray();
        var after = string.Join('\n', lines.Select(static line => line[1..])) + "\n";
        return new FileWriteAppliedEvent
        {
            EventId = eventId,
            ToolCallId = "call-write-1",
            FunctionName = "WriteFile",
            Path = "/repo/test/FooTests.cs",
            DisplayPath = "test/FooTests.cs",
            MutationKind = CodingFileMutationKind.Created,
            Created = true,
            Changed = true,
            Before = Snapshot(""),
            After = Snapshot(after),
            TextEdits = [],
            Hunks = [new FileMutationHunk(OldStart: 0, OldLines: 0, NewStart: 1, NewLines: lineCount, Lines: lines)],
            HunksTruncated = false,
            DiffStat = new FileMutationDiffStat(AddedLines: lineCount, RemovedLines: 0, AddedChars: after.Length, RemovedChars: 0),
            Notes = [],
            Mode = mode
        };
    }

    internal static LanguageServerDiagnosticsReceivedEvent Diagnostics(
        string path,
        string displayPath,
        LanguageServerDiagnosticSeverity severity = LanguageServerDiagnosticSeverity.Error,
        string code = "CS1002")
        => new()
        {
            EventId = "evt-diagnostics-1",
            Path = path,
            Uri = $"file://{path}",
            ErrorCount = severity == LanguageServerDiagnosticSeverity.Error ? 1 : 0,
            WarningCount = severity == LanguageServerDiagnosticSeverity.Warning ? 1 : 0,
            InformationCount = 0,
            HintCount = 0,
            DiagnosticSetCount = 1,
            Diagnostics =
            [
                new LanguageServerDiagnosticSummary
                {
                    Path = displayPath,
                    ServerId = "csharp",
                    Source = LanguageServerDiagnosticSource.Publish,
                    Severity = severity,
                    Line = 2,
                    Character = 18,
                    Code = code,
                    Message = "Missing semicolon"
                }
            ],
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

    // The event as the journal keeps it: serialized and read back.
    private static AgentEvent RoundTrip(AgentEvent evt)
        => Codec.DeserializeEvent(Codec.Serialize(evt)).Should().BeAssignableTo<AgentEvent>().Subject;
}
