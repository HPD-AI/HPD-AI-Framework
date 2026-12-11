using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Transcript;

namespace HPD.Agent.Harness.Coding.TUI.Tests;

public sealed class CodingCommandsTests
{
    [Fact]
    public void Lifecycle_UpdatesOneRow()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("bash -lc \"dotnet test\""),
            events.Output("Determining projects to restore...\n"),
            events.Progress(elapsedMilliseconds: 1_200, stdoutBytes: 34),
            events.Exited(exitCode: 0, durationMilliseconds: 1_800));

        var row = coding.Rows().Should().ContainSingle().Subject;
        row.Id.Should().Be("cmd-1");
        row.ExtensionKey.Should().Be(CodingCommands.ExtensionKey);
        row.Payload.Should().BeOfType<CodingCommandRow>().Which.DisplayCommand.Should().Be("dotnet test");

        var rendered = coding.Render();
        rendered.Should().Contain("• Ran dotnet test");
        rendered.Should().Contain("Determining projects to restore...");
        rendered.Should().Contain("1.8s");
        rendered.Should().Contain("exit 0");
    }

    [Fact]
    public void ExecuteCommandCalls_AreClaimed()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            new ToolCallStartEvent("call-1", CodingCommands.ToolName, "a1"),
            events.Started("dotnet test"),
            new ToolCallStartEvent("call-2", "WebSearch", "a1"));

        coding.Tool("call-1").IsClaimed.Should().BeTrue();
        coding.Tool("call-2").IsClaimed.Should().BeFalse();
    }

    [Fact]
    public void ReplacedCommandRenderer_KeepsCommandState()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();
        coding.Apply(events.Started("dotnet test"), events.Output("restore complete\n"));

        var renderers = new TranscriptRenderers().AddCodingCells().Add<CodingCommandCell>(_ => new Text("custom command row"));

        coding.Payloads<CodingCommandRow>().Should().ContainSingle();
        coding.Render(renderers: renderers).Should().Contain("custom command row");
    }

    [Fact]
    public void CustomTheme_StylesCommandRow()
    {
        var theme = new CodingHarnessTuiTheme
        {
            Label = new Style(new Color(201, 82, 221), Color.Default, TextAttributes.Bold),
            CommandOutput = new Style(new Color(70, 210, 150), Color.Default),
            CommandErrorOutput = new Style(new Color(245, 110, 95), Color.Default),
            CommandCompleted = new Style(new Color(90, 230, 130), Color.Default),
            CommandFailed = new Style(new Color(255, 80, 90), Color.Default)
        };
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("dotnet test"),
            events.Output("restore complete\n"),
            events.Output("compiler warning\n", stream: ExecuteCommandStreamKind.Stderr),
            events.Exited(exitCode: 0));

        var rendered = coding.RenderAnsi(theme: theme);
        rendered.Should().Contain("38;2;201;82;221");
        rendered.Should().Contain("38;2;70;210;150");
        rendered.Should().Contain("38;2;245;110;95");
        rendered.Should().Contain("38;2;90;230;130");
    }

    [Fact]
    public void CustomTheme_StylesFailedCommand()
    {
        var theme = new CodingHarnessTuiTheme { CommandFailed = new Style(new Color(255, 80, 90), Color.Default) };
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Started("dotnet build"), events.Exited(command: "dotnet build", exitCode: 1));

        coding.RenderAnsi(theme: theme).Should().Contain("38;2;255;80;90");
    }

    [Fact]
    public void CustomTheme_StylesCommandsPage()
    {
        var theme = new CodingHarnessTuiTheme
        {
            CommandRunning = new Style(new Color(10, 180, 250), Color.Default),
            CommandOutput = new Style(new Color(70, 210, 150), Color.Default),
            Prefix = new Style(new Color(90, 100, 120), Color.Default)
        };
        var coding = new CodingProjection();
        var events = new CommandEvents();
        coding.Apply(events.Started("dotnet test"), events.Output("tests running\n"));

        var rendered = CodingCells.Ansi(new CodingCommandsPage(coding.Projection, coding.Commands, theme));

        rendered.Should().Contain("38;2;10;180;250");
        rendered.Should().Contain("38;2;70;210;150");
        rendered.Should().Contain("38;2;90;100;120");
    }

    [Fact]
    public void FailedExit_ShowsFailureAndExitCode()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("dotnet build"),
            events.Output("error CS0246: missing type\n", command: "dotnet build", stream: ExecuteCommandStreamKind.Stderr),
            events.Exited(command: "dotnet build", exitCode: 1, durationMilliseconds: 840));

        var rendered = coding.Render();
        rendered.Should().Contain("• Failed dotnet build");
        rendered.Should().Contain("error CS0246");
        rendered.Should().Contain("exit 1");
    }

    [Fact]
    public void StartError_EndsTheRunningCommandAsFailed()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("cd /repo && dotnet build"),
            CommandEvents.Result(
                """
                <execute_command_error kind="start_failed" command="cd /repo &amp;&amp; dotnet build" cwd="/repo">Reflection-based serialization has been disabled.</execute_command_error>
                """));

        var row = coding.Payloads<CodingCommandRow>().Should().ContainSingle().Subject;
        row.IsActive.Should().BeFalse();
        row.State.Should().Be(CodingCommandState.Failed);
        var rendered = coding.Render();
        rendered.Should().Contain("• Failed cd /repo && dotnet build");
        rendered.Should().Contain("Reflection-based serialization has been disabled.");
    }

    [Fact]
    public void AutoBackgroundedCommand_StaysOneRowAndEndsByCommandId()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("npm run dev"),
            events.Output("listening on http://localhost:5173\n", command: "npm run dev"),
            events.Backgrounded(),
            events.Exited(command: "npm run dev", exitCode: 0, durationMilliseconds: 3_250));

        coding.Rows().Should().ContainSingle();
        var rendered = coding.Render();
        rendered.Should().Contain("• Background command completed npm run dev");
        rendered.Should().Contain("listening on http://localhost:5173");
        rendered.Should().Contain("3.3s");
        rendered.Should().Contain("exit 0");
    }

    [Fact]
    public void Output_ShowsHeadAndTail()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Started("dotnet test"));
        for (var i = 1; i <= 8; i++)
            coding.Apply(events.Output($"line {i}\n"));

        var rendered = coding.Render();
        rendered.Should().Contain("line 1");
        rendered.Should().Contain("line 2");
        rendered.Should().Contain("... +4 lines");
        rendered.Should().Contain("line 7");
        rendered.Should().Contain("line 8");
        rendered.Should().NotContain("line 4");
    }

    [Fact]
    public void BulkFileDump_ShowsACompactCommand()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();
        const string command = "find . -not -path './bin/*' -not -path './obj/*' -type f | sort | while read f; do echo \"\"; echo \"═══════════════════════════════════════════\"; echo \"FILE: $f\"; cat \"$f\"; done";

        coding.Apply(events.Started(command), events.Output("\n", command: command));
        for (var i = 1; i <= 12; i++)
            coding.Apply(events.Output($"file dump line {i}\n", command: command));
        coding.Apply(events.Exited(command: command, exitCode: 0, durationMilliseconds: 147));

        var rendered = coding.Render();
        rendered.Should().Contain("• Ran find . -not -path './bin/*' -not -path './obj/*' ... | cat matching files");
        rendered.Should().NotContain("while read");
        rendered.Should().NotContain("echo \"\"");
        rendered.Split('\n').Should().NotContain(static line => line.TrimEnd().EndsWith("└", StringComparison.Ordinal));
        rendered.Should().Contain("file dump line 1");
        rendered.Should().Contain("... +");
        rendered.Should().Contain("file dump line 12");
    }

    [Fact]
    public void Output_ClipsVeryLongLines()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("dotnet test"),
            events.Output(string.Concat(new string('a', 4_200), "middle-secret", new string('z', 4_200), "\n")));

        var rendered = coding.Render();
        rendered.Should().Contain("[line clipped]");
        rendered.Should().NotContain("middle-secret");
    }

    [Fact]
    public void Output_IsCutAfterWrappingToTheWidth()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("dotnet test"),
            events.Output("alpha-beta-gamma-delta-epsilon-zeta-eta-theta-iota-kappa-lambda-" +
                          "mu-nu-xi-omicron-pi-rho-sigma-tau-upsilon-phi-chi-psi-omega\n"));

        var rendered = coding.Render(width: 24, height: 14);
        rendered.Should().Contain("alpha-beta");
        rendered.Should().Contain("... +");
        rendered.Should().Contain("ega");
    }

    [Fact]
    public void Output_DropsOldLinesPastTheByteBound()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Started("dotnet test"));
        for (var i = 1; i <= 90; i++)
            coding.Apply(events.Output($"line {i:D3} {new string('x', 900)}\n"));

        var row = coding.Payloads<CodingCommandRow>().Single();
        row.OutputWindow.Truncated.Should().BeTrue();
        var rendered = coding.Render(width: 1000);
        rendered.Should().Contain("... +");
        rendered.Should().Contain("line 090");
        rendered.Should().NotContain("line 001");
    }

    [Fact]
    public void BackgroundListResult_AddsARow()
    {
        var coding = new CodingProjection();

        coding.Apply(CommandEvents.Result(
            """
            <execute_command_background count="1">
              <command operation_id="bg-1" command="npm run dev" cwd="/repo" status="running" />
            </execute_command_background>
            """));

        var rendered = coding.Render();
        rendered.Should().Contain("• Ran List background commands");
        rendered.Should().Contain("running bg-1 npm run dev");
    }

    [Fact]
    public void StopResult_EndsTheEarlierBackgroundRow()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("npm run dev", background: true),
            events.Output("ready on 5173\n", command: "npm run dev"),
            CommandEvents.Result(
                """
                <execute_command_stop operation_id="cmd-1" command="npm run dev" cwd="/repo" status="stopped" exit_code="137" completion_kind="stopped" />
                """,
                callId: "call-stop"));

        coding.Rows().Should().ContainSingle();
        var rendered = coding.Render();
        rendered.Should().Contain("• Background command cancelled npm run dev");
        rendered.Should().Contain("ready on 5173");
        rendered.Should().Contain("exit 137");
    }

    [Fact]
    public void StopResult_WithoutAStart_AddsARow()
    {
        var coding = new CodingProjection();

        coding.Apply(CommandEvents.Result(
            """
            <execute_command_stop operation_id="bg-1" command="npm run dev" cwd="/repo" status="stopped" exit_code="137" completion_kind="stopped" />
            """));

        var rendered = coding.Render();
        rendered.Should().Contain("• Background command cancelled npm run dev");
        rendered.Should().Contain("exit 137");
    }

    [Fact]
    public void OutputResult_AppendsToTheEarlierBackgroundRow_Once()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();
        var output = CommandEvents.Result(
            """
            <execute_command_output operation_id="cmd-1" command="npm run dev" status="running"><combined_output>compiled in 120ms
            </combined_output></execute_command_output>
            """,
            callId: "call-output");

        coding.Apply(events.Started("npm run dev", background: true), output, output);

        var row = coding.Payloads<CodingCommandRow>().Should().ContainSingle().Subject;
        row.Output.Count(static line => line.Text == "compiled in 120ms").Should().Be(1);
        row.State.Should().Be(CodingCommandState.Backgrounded);
    }

    [Fact]
    public void RunningCommandOutput_IsShown()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("dotnet test"),
            events.Output("restore complete\n"),
            events.Output("build complete\n"),
            events.Output("tests running\n"),
            events.Progress(elapsedMilliseconds: 1_250, stdoutBytes: 42));

        var rendered = coding.Render();
        rendered.Should().Contain("dotnet test");
        rendered.Should().Contain("restore complete");
        rendered.Should().Contain("tests running");
        coding.Payloads<CodingCommandRow>().Single().IsActive.Should().BeTrue();
    }

    [Fact]
    public void BackgroundCommandOutput_IsShown()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("npm run dev", background: true),
            events.Output("listening on http://localhost:5173\n", command: "npm run dev"),
            events.Progress(elapsedMilliseconds: 1_500, command: "npm run dev", stdoutBytes: 37));

        var rendered = coding.Render();
        rendered.Should().Contain("npm run dev");
        rendered.Should().Contain("listening on http://localhost:5173");
    }

    [Fact]
    public void AutoBackgroundedCommandOutput_KeepsComing()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("npm run dev"),
            events.Output("server starting\n", command: "npm run dev"),
            events.Backgrounded(),
            events.Output("ready on 5173\n", command: "npm run dev"));

        var rendered = coding.Render();
        rendered.Should().Contain("npm run dev");
        rendered.Should().Contain("server starting");
        rendered.Should().Contain("ready on 5173");
        coding.CommandState.ActiveBackground.Should().ContainSingle();
    }

    [Fact]
    public void BackgroundCommand_ThatEnded_ShowsItsResult()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("npm run dev", background: true),
            events.Output("ready on 5173\n", command: "npm run dev"),
            events.Exited(command: "npm run dev", exitCode: 0, durationMilliseconds: 2_000));

        coding.Render().Should().Contain("Background command completed npm run dev");
        coding.CommandState.ActiveBackground.Should().BeEmpty();
        coding.CommandState.RecentCompleted.Should().ContainSingle();
    }

    [Fact]
    public void CommandsPage_ShowsCommandState()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();
        coding.Apply(
            events.Started("dotnet test"),
            events.Output("tests passing\n"),
            events.Exited(exitCode: 0, durationMilliseconds: 1_200));

        var rendered = CodingCells.Plain(new CodingCommandsPage(coding.Projection, coding.Commands));

        rendered.Should().Contain("Coding commands");
        rendered.Should().Contain("Ran dotnet test");
        rendered.Should().Contain("tests passing");
        rendered.Should().Contain("exit 0");
    }

    [Fact]
    public void BackgroundPage_ShowsActiveBackgroundCommands()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();
        coding.Apply(events.Started("npm run dev", background: true), events.Output("ready on 5173\n", command: "npm run dev"));
        var time = new FixedTime(CommandEvents.StartedAt.AddSeconds(12));

        var rendered = CodingCells.Plain(new CodingBackgroundCommandsPage(coding.Projection, coding.Commands, time: time));

        rendered.Should().Contain("Background commands");
        rendered.Should().Contain("• npm run dev");
        rendered.Should().Contain("handle cmd-1");
        rendered.Should().Contain("cwd /repo");
        rendered.Should().Contain("state running 12s");
        rendered.Should().Contain("ready on 5173");
    }

    [Fact]
    public void Progress_ThatChangesNothingShown_DoesNotRewriteTheRow()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Started("dotnet test"));
        var version = coding.Rows().Single().Version;

        coding.Apply(events.Progress(elapsedMilliseconds: 1_000, stdoutBytes: 100));

        coding.Rows().Single().Version.Should().Be(version);
    }

    [Fact]
    public void SuppressedAndBinaryOutput_ShowMarkersWithoutTheText()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Started("dotnet test"), events.Output("secret bytes", suppressed: true, binary: true));

        var rendered = coding.Render();
        rendered.Should().Contain("output suppressed");
        rendered.Should().Contain("binary output");
        rendered.Should().NotContain("secret bytes");
    }

    [Fact]
    public void UnsafeShellWrapper_IsKept()
    {
        var coding = new CodingProjection();
        coding.Apply(new CommandEvents().Started("bash -lc dotnet test"));

        coding.Render().Should().Contain("bash -lc dotnet test");
    }

    [Fact]
    public void OutputAndProgress_WithoutAStart_AddNoRow()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(events.Output("late output\n"), events.Progress(elapsedMilliseconds: 500, stdoutBytes: 12));

        coding.Rows().Should().BeEmpty();
    }

    [Fact]
    public void Exit_WithoutAStart_AddsAnEndedRow()
    {
        var coding = new CodingProjection();

        coding.Apply(new CommandEvents().Exited(command: "dotnet test", exitCode: 0, durationMilliseconds: 900));

        var row = coding.Rows().Should().ContainSingle().Subject;
        row.Id.Should().Be("cmd-1");
        row.Payload.Should().BeOfType<CodingCommandRow>().Which.State.Should().Be(CodingCommandState.Completed);
        coding.Render().Should().Contain("• Ran dotnet test");
    }

    [Fact]
    public void DuplicateExit_DoesNotChangeTheOutcome()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();

        coding.Apply(
            events.Started("dotnet test"),
            events.Exited(command: "dotnet test", exitCode: 0, durationMilliseconds: 900),
            events.Exited(command: "dotnet test", exitCode: 1, durationMilliseconds: 1_400));

        var rendered = coding.Render();
        rendered.Should().Contain("• Ran dotnet test");
        rendered.Should().Contain("exit 0");
        rendered.Should().NotContain("exit 1");
    }

    [Fact]
    public void Replay_AddsNoRowsAndNoOutput()
    {
        var coding = new CodingProjection();
        var events = new CommandEvents();
        AgentEvent[] all =
        [
            events.Started("dotnet test"),
            events.Output("line one\n"),
            events.Output("line two\n"),
            events.Exited(exitCode: 0, durationMilliseconds: 900)
        ];

        coding.Apply(all).Replay(all);

        var row = coding.Payloads<CodingCommandRow>().Should().ContainSingle().Subject;
        row.Output.Select(static line => line.Text).Should().Equal("line one", "line two");
        coding.CommandState.Commands.Should().ContainSingle();
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

/// <summary>ExecuteCommand events for one command, with cumulative byte counts as the harness sends them.</summary>
internal sealed class CommandEvents(string commandId = "cmd-1", string toolCallId = "call-1")
{
    public static readonly DateTimeOffset StartedAt = DateTimeOffset.Parse("2026-06-06T12:00:00Z");

    private long _combined;
    private long _stdout;
    private long _stderr;

    public ExecuteCommandProcessStartedEvent Started(string command, bool background = false)
        => new()
        {
            EventFlowId = commandId,
            ToolCallId = toolCallId,
            FunctionName = "ExecuteCommand",
            CommandId = commandId,
            Command = command,
            BaseCommand = BaseOf(command),
            Category = ExecuteCommandCategory.Test,
            WorkingDirectory = "/repo",
            Shell = "zsh",
            StartedAt = StartedAt,
            Background = background,
            AutoBackgroundEligible = true,
            ProcessId = 123,
            TimeoutMilliseconds = 120_000
        };

    public ExecuteCommandOutputChunkEvent Output(
        string text,
        string command = "dotnet test",
        ExecuteCommandStreamKind stream = ExecuteCommandStreamKind.Stdout,
        bool truncated = false,
        bool suppressed = false,
        bool binary = false)
    {
        _combined += text.Length;
        var streamBytes = stream == ExecuteCommandStreamKind.Stderr ? _stderr += text.Length : _stdout += text.Length;
        return new()
        {
            EventFlowId = commandId,
            ToolCallId = toolCallId,
            FunctionName = "ExecuteCommand",
            CommandId = commandId,
            Command = command,
            BaseCommand = BaseOf(command),
            Category = ExecuteCommandCategory.Test,
            WorkingDirectory = "/repo",
            Stream = stream,
            Text = text,
            ObservedAt = StartedAt.AddSeconds(1),
            StreamBytesObserved = streamBytes,
            CombinedBytesObserved = _combined,
            Truncated = truncated,
            Suppressed = suppressed,
            Binary = binary
        };
    }

    public ExecuteCommandProgressEvent Progress(long elapsedMilliseconds, string command = "dotnet test", long stdoutBytes = 0, long stderrBytes = 0)
        => new()
        {
            EventFlowId = commandId,
            ToolCallId = toolCallId,
            FunctionName = "ExecuteCommand",
            CommandId = commandId,
            Command = command,
            BaseCommand = BaseOf(command),
            Category = ExecuteCommandCategory.Test,
            WorkingDirectory = "/repo",
            ElapsedMilliseconds = elapsedMilliseconds,
            StdoutBytes = stdoutBytes,
            StderrBytes = stderrBytes,
            CombinedOutputBytes = stdoutBytes + stderrBytes,
            CombinedBytesDiscarded = 0,
            OutputObserved = stdoutBytes + stderrBytes > 0,
            OutputEventsSuppressed = false
        };

    public ExecuteCommandAutoBackgroundedEvent Backgrounded()
        => new()
        {
            EventFlowId = commandId,
            ToolCallId = toolCallId,
            FunctionName = "ExecuteCommand",
            CommandId = commandId,
            Command = "npm run dev",
            BaseCommand = "npm",
            Category = ExecuteCommandCategory.Server,
            WorkingDirectory = "/repo",
            OperationId = "bg-1",
            BackgroundedAt = StartedAt.AddSeconds(2),
            ElapsedMilliseconds = 2_000
        };

    public ExecuteCommandProcessExitedEvent Exited(string command = "dotnet test", int? exitCode = 0, long durationMilliseconds = 0)
        => new()
        {
            EventFlowId = commandId,
            ToolCallId = toolCallId,
            FunctionName = "ExecuteCommand",
            CommandId = commandId,
            Command = command,
            BaseCommand = BaseOf(command),
            Category = ExecuteCommandCategory.Test,
            WorkingDirectory = "/repo",
            ExitCode = exitCode,
            CompletionKind = ExecuteCommandCompletionKind.Completed,
            DurationMilliseconds = durationMilliseconds,
            StdoutBytes = 0,
            StderrBytes = 0,
            CombinedOutputBytes = 0,
            StdoutBytesDiscarded = 0,
            StderrBytesDiscarded = 0,
            CombinedBytesDiscarded = 0,
            OutputTruncated = false,
            OutputDrainTimedOut = false,
            OutputEventsSuppressed = false,
            MaxPersistedOutputBytes = 0,
            CombinedOutputFormat = "hpd.execute-command.interleaved.v1"
        };

    public static ToolCallResultEvent Result(string text, string callId = "call-1")
        => new(callId, new ToolResultPayload(Text: text), ToolHarnessName: "CodingToolHarness", Name: "ExecuteCommand")
        {
            Disposition = FunctionInvocationDisposition.Success
        };

    private static string BaseOf(string command) => command.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? command;
}
