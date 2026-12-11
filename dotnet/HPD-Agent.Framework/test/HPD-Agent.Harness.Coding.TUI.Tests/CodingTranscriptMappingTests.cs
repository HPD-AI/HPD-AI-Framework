using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.Hosting.Data;
using HPD.Agent.TUI;
using HPD.Agent.TUI.Tests.Infrastructure;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Transcript;
using static HPD.Agent.TUI.Tests.TestSupport;
using static HPD.Agent.TUI.Tests.Threads.Ev;

namespace HPD.Agent.Harness.Coding.TUI.Tests;

/// <summary>The coding extensions on a real <see cref="AgentThread"/>, shown by <see cref="CodingTranscript.AddCodingItems"/>.</summary>
public sealed class CodingTranscriptMappingTests
{
    private static readonly TranscriptRenderers Renderers = new TranscriptRenderers().AddAgentCells().AddCodingCells();

    private static string Shown(TranscriptEntry entry)
        => HPD.TUI.Rendering.TuiCapture.RenderToString(
            Renderers.Create(entry, 100, HPD.TUI.Core.Theme.Default, HPD.TUI.Core.ColorSystem.TrueColor), 100, 20, trimTrailingBlankLines: true);

    private static string Key(string extension, string id) => $"extension:{extension.Length}:{extension}:{id}";

    private static ThreadEventExtension[] Extensions()
        =>
        [
            new CodingExploration(), new CodingCommands(), new CodingFileChanges(), new CodingDebugger(),
            new CodingLanguageServers(), new CodingSubAgents(), new CodingHarnessTools()
        ];

    private static async Task<(AgentThread Thread, TranscriptModel Transcript, ScriptedObservation Observation)> OpenAsync(
        AgentTestHost host,
        AgentTranscriptOptions? options = null)
    {
        var key = await CreateThreadAsync(host);
        var observation = new ScriptedObservation(key);
        host.Streaming.Observe = _ => observation;
        host.Streaming.State = _ => new ThreadRuntimeStateDto(new ThreadJournalCursor(0), null, []);
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Existing(key.SessionId, key.ThreadId),
            (options ?? new AgentTranscriptOptions()).AddCodingItems(), new AgentThreadOptions { Extensions = Extensions() });
        return (thread, transcript, observation);
    }

    [Theory]
    [InlineData(WorkDisplay.Expanded)]
    [InlineData(WorkDisplay.Grouped)]
    public async Task CodingRows_AreShown_AndClaimedCallsHaveNoToolRow(WorkDisplay display)
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript, observation) = await OpenAsync(host, new AgentTranscriptOptions { Work = display });
        await using var _ = thread;
        var command = new CommandEvents("cmd-1", "c2");

        observation
            .Send(ExecutionStarted("run1"), sequence: 1)
            .Send(TurnStarted("t1").In("t1"), sequence: 2)
            .Send(ToolStart("c1", "ReadFile").In("t1"), sequence: 3)
            .Send(ToolArgs("c1", """{"path":"src/Agent.cs"}""").In("t1"), sequence: 4)
            .Send(ToolResult("c1", """<file path="src/Agent.cs" lines_read="10" />""").In("t1"), sequence: 5)
            .Send(ToolStart("c2", "ExecuteCommand").In("t1"), sequence: 6)
            .Send(command.Started("dotnet test"), sequence: 7)
            .Send(command.Output("all passed\n"), sequence: 8)
            .Send(command.Exited(exitCode: 0, durationMilliseconds: 900), sequence: 9)
            .Send(ToolResult("c2", "<execute_command exit_code=\"0\" />").In("t1"), sequence: 10)
            .Send(ToolStart("c3", "WebFetch").In("t1"), sequence: 11)
            .Send(ToolResult("c3", "fetched").In("t1"), sequence: 12)
            .Send(Start("a1").In("t1"), sequence: 13)
            .Send(Delta("a1", "Done").In("t1"))
            .Send(End("a1").In("t1"), sequence: 14)
            .Send(TurnFinished("t1").In("t1"), sequence: 15)
            .Send(ExecutionFinished("run1"), sequence: 16);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "Done"), "the reply is shown");

        var entries = await host.EntriesAsync(transcript);
        entries.Should().ContainSingle(entry => entry.Cell is CodingExplorationCell)
            .Which.Key.Should().Be(Key(CodingExploration.ExtensionKey, "message:a1"));
        entries.Should().ContainSingle(entry => entry.Cell is CodingCommandCell)
            .Which.Key.Should().Be(Key(CodingCommands.ExtensionKey, "cmd-1"));
        entries.Should().NotContain(entry => entry.Cell is ToolCallCell && ((ToolCallCell)entry.Cell).Call.CallId != "c3");
        entries.Should().NotContain(entry => entry.Cell is ToolGroupCell && ((ToolGroupCell)entry.Cell).Group.Tools.Any(tool => tool.IsClaimed));
        entries.Should().Contain(entry =>
            (entry.Cell is ToolCallCell && ((ToolCallCell)entry.Cell).Call.CallId == "c3") ||
            (entry.Cell is ToolGroupCell && ((ToolGroupCell)entry.Cell).Group.Tools.Any(tool => tool.CallId == "c3")));
        var shown = Shown(entries.Single(entry => entry.Cell is CodingCommandCell));
        shown.Should().Contain("• Ran dotnet test").And.Contain("all passed");
    }

    [Fact]
    public async Task RunningCommand_StaysLiveAfterItsTurn_UntilItEnds()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript, observation) = await OpenAsync(host);
        await using var _ = thread;
        var command = new CommandEvents("cmd-1", "c1");
        var key = Key(CodingCommands.ExtensionKey, "cmd-1");

        observation
            .Send(ExecutionStarted("run1"), sequence: 1)
            .Send(TurnStarted("t1").In("t1"), sequence: 2)
            .Send(ToolStart("c1", "ExecuteCommand").In("t1"), sequence: 3)
            .Send(command.Started("npm run dev", background: true), sequence: 4)
            .Send(command.Output("ready on 5173\n", command: "npm run dev"), sequence: 5)
            .Send(ToolResult("c1", "<execute_command status=\"running\" />").In("t1"), sequence: 6)
            .Send(Start("a1").In("t1"), sequence: 7)
            .Send(Delta("a1", "Started").In("t1"))
            .Send(End("a1").In("t1"), sequence: 8)
            .Send(TurnFinished("t1").In("t1"), sequence: 9)
            .Send(ExecutionFinished("run1"), sequence: 10);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "Started"), "the turn ends");

        (await host.EntriesAsync(transcript)).Single(entry => entry.Key == key).State.Should().Be(TranscriptEntryState.Live);

        observation.Send(command.Exited(command: "npm run dev", exitCode: 0, durationMilliseconds: 5_000), sequence: 11);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == key && entry.State == TranscriptEntryState.Final,
            "the command ends");
        Shown((await host.EntriesAsync(transcript)).Single(entry => entry.Key == key))
            .Should().Contain("Background command completed npm run dev");
    }

    [Fact]
    public async Task AReconnect_ReadingTheJournalAgain_DuplicatesNothing()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var key = await CreateThreadAsync(host);
        var observations = new List<ScriptedObservation>();
        host.Streaming.Observe = anchor =>
        {
            var observation = new ScriptedObservation(anchor);
            lock (observations)
                observations.Add(observation);
            return observation;
        };
        var extensions = Extensions();
        var commands = (CodingCommands)extensions[1];
        var thread = await host.OpenAsync(ThreadTarget.Existing(key.SessionId, key.ThreadId), new AgentThreadOptions { Extensions = extensions });
        await using var _ = thread;
        var transcript = new TranscriptModel();
        await host.Dispatcher.Run(() => thread.MapTranscript(transcript, new AgentTranscriptOptions().AddCodingItems()));
        await host.Dispatcher.WaitUntilAsync(() => { lock (observations) return observations.Count == 1; }, "the thread is observed");
        var command = new CommandEvents("cmd-1", "c1");
        AgentEvent[] history =
        [
            new UserMessageEvent("run the tests", "u1"),
            command.Started("dotnet test"),
            command.Output("line one\n"),
            command.Output("line two\n"),
            CodingFileChangesTests.EditMutation()
        ];
        for (var i = 0; i < history.Length; i++)
            observations[0].Send(history[i], sequence: i + 1);
        var commandKey = Key(CodingCommands.ExtensionKey, "cmd-1");
        await host.WaitForEntryAsync(transcript, entry => entry.Cell is CodingFileChangeCell, "the history is shown");
        observations[0].FallBehind();

        await host.Dispatcher.WaitUntilAsync(() => { lock (observations) return observations.Count == 2 && observations[1].ReadFrom is not null; },
            "the thread reads again");
        for (var i = 0; i < history.Length; i++)
            observations[1].Send(history[i], isLive: false, sequence: i + 1);
        observations[1].Send(command.Exited(exitCode: 0, durationMilliseconds: 900), sequence: history.Length + 1);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == commandKey && Shown(entry).Contains("exit 0"),
            "the command ends");

        var entries = await host.EntriesAsync(transcript);
        entries.Select(entry => entry.Key).Should().OnlyHaveUniqueItems();
        entries.Should().ContainSingle(entry => entry.Cell is CodingCommandCell);
        entries.Should().ContainSingle(entry => entry.Cell is CodingFileChangeCell);
        var row = ((CodingCommandCell)entries.Single(entry => entry.Cell is CodingCommandCell).Cell).Row;
        row.Output.Select(static line => line.Text).Should().Equal("line one", "line two");
        (await host.ReadAsync(thread, projection => projection.GetState(commands).Commands.Count)).Should().Be(1);
    }
}
