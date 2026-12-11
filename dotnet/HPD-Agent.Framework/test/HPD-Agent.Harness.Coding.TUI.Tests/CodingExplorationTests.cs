using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Transcript;

namespace HPD.Agent.Harness.Coding.TUI.Tests;

public sealed class CodingExplorationTests
{
    [Fact]
    public void ArgsWithAStringLimit_AreRead()
    {
        var coding = new CodingProjection();
        coding.Apply(new ToolCallStartEvent("call-1", "ReadFile", "message-1"));

        var apply = () => coding.Apply(new ToolCallArgsEvent("call-1", """{"path":"file.cs","limit":"120"}"""));

        apply.Should().NotThrow();
        coding.Payloads<CodingExplorationRow>().Should().ContainSingle();
    }

    [Fact]
    public void CodingHarnessExpansion_ShowsTheCodingToolsRow()
    {
        var coding = new CodingProjection();
        const string callId = "call-coding-harness";

        coding.Apply(new ToolCallStartEvent(callId, "CodingToolHarness", "msg-1", ToolHarnessName: "CodingToolHarness"));
        coding.Payloads<CodingHarnessToolsRow>().Should().ContainSingle().Which.IsActive.Should().BeTrue();

        coding.Apply(HarnessResult(callId, "Contains tools for coding operations: file operations, code search, shell execution, and code analysis. expanded."));

        var row = coding.Payloads<CodingHarnessToolsRow>().Should().ContainSingle().Subject;
        row.IsActive.Should().BeFalse();
        coding.Tool(callId).IsClaimed.Should().BeTrue();
        var rendered = coding.Render();
        rendered.Should().Contain("• Coding tools");
        rendered.Should().Contain("Ready: file operations, code search, shell execution, and code analysis");
        rendered.Should().NotContain("Contains tools for coding operations");
    }

    [Fact]
    public void CodingHarnessExpansion_ShowsOneRowPerThread()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("call-1", "CodingToolHarness", "msg-1", ToolHarnessName: "CodingToolHarness"),
            HarnessResult("call-1", "expanded"),
            new ToolCallStartEvent("call-2", "CodingToolHarness", "msg-1", ToolHarnessName: "CodingToolHarness"),
            HarnessResult("call-2", "expanded again"));

        var row = coding.Rows().Should().ContainSingle().Subject;
        row.Id.Should().Be("harness");
        row.Payload.Should().BeOfType<CodingHarnessToolsRow>().Which.CallId.Should().Be("call-1");
        coding.Tool("call-2").IsClaimed.Should().BeTrue();
        coding.HarnessState.Rows.Should().ContainSingle();
        coding.Render().Should().Contain("• Coding tools");
    }

    [Fact]
    public void HarnessTools_AreNotTakenForTheExpansion()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("call-1", "WebFetch", "msg-1", ToolHarnessName: "CodingToolHarness"),
            new ToolCallResultEvent("call-1", new ToolResultPayload(Text: "ok"), ToolHarnessName: "CodingToolHarness", Name: "WebFetch")
            {
                Disposition = FunctionInvocationDisposition.Success
            });

        coding.Payloads<CodingHarnessToolsRow>().Should().BeEmpty();
        coding.Tool("call-1").IsClaimed.Should().BeFalse();
    }

    [Fact]
    public void ReadFileBurst_FoldsIntoOneExploredRow()
    {
        var coding = new CodingProjection();

        coding.Apply(Complete("call-read-1", "ReadFile", "msg-1", """{"path":"src/Agent.cs"}""",
            """<file path="src/Agent.cs" start_line="1" lines_read="100" total_lines="900" truncated="false" coverage="partial" />"""));
        coding.Apply(Complete("call-read-2", "ReadFile", "msg-1", """{"path":"src/AgentEvents.cs"}""",
            """<file path="src/AgentEvents.cs" start_line="1" lines_read="50" total_lines="200" truncated="false" coverage="partial" />"""));

        var row = coding.Payloads<CodingExplorationRow>().Should().ContainSingle().Subject;
        row.IsActive.Should().BeFalse();
        row.Operations.Should().HaveCount(2);
        coding.Rows().Single().Id.Should().Be("message:msg-1");
        coding.Tool("call-read-1").IsClaimed.Should().BeTrue();
        var rendered = coding.Render();
        rendered.Should().Contain("• Explored");
        rendered.Should().Contain("Read Agent.cs, AgentEvents.cs");
        rendered.Should().NotContain("<file");
    }

    [Fact]
    public void CallsOfAnotherMessage_StartAnotherRow()
    {
        var coding = new CodingProjection();

        coding.Apply(Complete("call-1", "ReadFile", "msg-1", """{"path":"a.cs"}""", """<file path="a.cs" lines_read="1" />"""));
        coding.Apply(Complete("call-2", "ReadFile", "msg-2", """{"path":"b.cs"}""", """<file path="b.cs" lines_read="1" />"""));

        coding.Rows().Select(static row => row.Id).Should().Equal("message:msg-1", "message:msg-2");
    }

    [Fact]
    public void ARow_KeepsAtMost64Operations()
    {
        var coding = new CodingProjection();

        for (var i = 0; i < 70; i++)
            coding.Apply(Complete($"call-{i}", "ReadFile", "msg-1", $$"""{"path":"f{{i}}.cs"}""", $"""<file path="f{i}.cs" lines_read="1" />"""));

        var row = coding.Payloads<CodingExplorationRow>().Should().ContainSingle().Subject;
        row.Operations.Should().HaveCount(CodingExploration.MaxOperations);
        row.OmittedOperationCount.Should().Be(6);
        row.IsActive.Should().BeFalse();
        coding.Tool("call-69").IsClaimed.Should().BeTrue();
    }

    [Fact]
    public void FailedRead_IsShownAsFailed()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("call-1", "ReadFile", "msg-1"),
            new ToolCallArgsEvent("call-1", """{"path":"missing.cs"}"""),
            new ToolCallResultEvent("call-1", new ToolResultPayload(Text: "File not found"), Name: "ReadFile")
            {
                Disposition = FunctionInvocationDisposition.Failed
            });

        coding.Payloads<CodingExplorationRow>().Single().Operations.Single().State
            .Should().Be(CodingExplorationOperationState.Failed);
    }

    [Fact]
    public void ReplacedRenderer_KeepsTheRow()
    {
        var coding = new CodingProjection();
        coding.Apply(new ToolCallStartEvent("call-read-1", "ReadFile", "msg-1"));

        var renderers = new TranscriptRenderers().AddCodingCells().Add<CodingExplorationCell>(_ => new Text("custom exploration row"));

        coding.Payloads<CodingExplorationRow>().Should().ContainSingle();
        coding.Render(renderers: renderers).Should().Contain("custom exploration row");
    }

    [Fact]
    public void CustomTheme_StylesTheRow()
    {
        var theme = new CodingHarnessTuiTheme
        {
            Label = new Style(new Color(201, 82, 221), Color.Default, TextAttributes.Bold),
            Prefix = new Style(new Color(90, 100, 120), Color.Default),
            Text = new Style(new Color(220, 225, 230), Color.Default)
        };
        var coding = new CodingProjection();

        coding.Apply(Complete("call-read-1", "ReadFile", "msg-1", """{"path":"src/Agent.cs"}""",
            """<file path="src/Agent.cs" start_line="1" lines_read="100" total_lines="900" truncated="false" coverage="partial" />"""));

        var rendered = coding.RenderAnsi(theme: theme);
        rendered.Should().Contain("38;2;201;82;221");
        rendered.Should().Contain("38;2;90;100;120");
        rendered.Should().Contain("38;2;220;225;230");
    }

    [Fact]
    public void SearchThenReads_ShowsTheSearchThenTheFoldedReads()
    {
        var coding = new CodingProjection();

        coding.Apply(Complete("call-grep-1", "Grep", "msg-1", """{"pattern":"AgentEvent","path":"src"}""",
            """<grep path="src" pattern="AgentEvent" results_read="8" total_results="8" total_matches="12" truncated="false" status="ok" />"""));
        coding.Apply(Complete("call-read-1", "ReadFile", "msg-1", """{"path":"src/AgentEvents.cs"}""",
            """<file path="src/AgentEvents.cs" start_line="1" lines_read="80" total_lines="300" truncated="false" coverage="partial" />"""));
        coding.Apply(Complete("call-read-2", "ReadFile", "msg-1", """{"path":"src/Agent.cs"}""",
            """<file path="src/Agent.cs" start_line="1" lines_read="80" total_lines="300" truncated="false" coverage="partial" />"""));

        var rendered = coding.Render();
        rendered.Should().Contain("Search \"AgentEvent\" in src 12 matches");
        rendered.Should().Contain("Read AgentEvents.cs, Agent.cs");
    }

    [Fact]
    public void OtherTools_AreIgnored()
    {
        var coding = new CodingProjection();

        coding.Apply(
            new ToolCallStartEvent("call-1", "WebFetch", "msg-1"),
            new ToolCallArgsEvent("call-1", """{"url":"https://example.com"}"""),
            new ToolCallResultEvent("call-1", new ToolResultPayload(Text: "ok"), Name: "WebFetch")
            {
                Disposition = FunctionInvocationDisposition.Success
            });

        coding.Rows().Should().BeEmpty();
        coding.Tool("call-1").IsClaimed.Should().BeFalse();
    }

    [Fact]
    public void Replay_AddsNoOperations()
    {
        var coding = new CodingProjection();
        var events = Complete("call-1", "ReadFile", "msg-1", """{"path":"a.cs"}""", """<file path="a.cs" lines_read="1" />""")
            .Concat(Complete("call-2", "Grep", "msg-1", """{"pattern":"x"}""", """<grep pattern="x" total_matches="1" />"""))
            .ToArray();

        coding.Apply(events).Replay(events);

        coding.Payloads<CodingExplorationRow>().Should().ContainSingle().Which.Operations.Should().HaveCount(2);
    }

    internal static AgentEvent[] Complete(string callId, string name, string messageId, string argsJson, string resultXml)
        =>
        [
            new ToolCallStartEvent(callId, name, messageId),
            new ToolCallArgsEvent(callId, argsJson),
            new ToolCallResultEvent(callId, new ToolResultPayload(Text: resultXml), Name: name)
            {
                Disposition = FunctionInvocationDisposition.Success,
                MessageId = messageId
            },
            new ToolCallEndEvent(callId, messageId, name, argsJson)
        ];

    private static ToolCallResultEvent HarnessResult(string callId, string text)
        => new(callId, new ToolResultPayload(Text: text), ToolHarnessName: "CodingToolHarness", Name: "CodingToolHarness")
        {
            Disposition = FunctionInvocationDisposition.Success,
            MessageId = "msg-1"
        };
}
