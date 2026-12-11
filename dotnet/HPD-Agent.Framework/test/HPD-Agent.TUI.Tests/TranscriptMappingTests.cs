using HPD.Agent.Hosting.Data;
using HPD.Agent.TUI.Tests.Infrastructure;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Models;
using HPD.TUI.Transcript;
using static HPD.Agent.TUI.Tests.TestSupport;
using static HPD.Agent.TUI.Tests.Threads.Ev;

namespace HPD.Agent.TUI.Tests;

public sealed class TranscriptMappingTests
{
    private static async Task<(AgentThread Thread, TranscriptModel Transcript, ScriptedObservation Observation)> OpenAsync(
        AgentTestHost host,
        AgentTranscriptOptions? options = null)
    {
        var key = await CreateThreadAsync(host);
        var observation = new ScriptedObservation(key);
        host.Streaming.Observe = _ => observation;
        host.Streaming.State = _ => new ThreadRuntimeStateDto(new ThreadJournalCursor(0), null, []);
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Existing(key.SessionId, key.ThreadId), options);
        return (thread, transcript, observation);
    }

    private static void SendTurnWithTwoTools(ScriptedObservation observation)
        => observation
            .Send(ExecutionStarted("run1"), sequence: 1)
            .Send(TurnStarted("t1").In("t1"), sequence: 2)
            .Send(ToolStart("c1", "multiply").In("t1"), sequence: 3)
            .Send(ToolResult("c1", "6").In("t1"), sequence: 4)
            .Send(ToolStart("c2", "add").In("t1"), sequence: 5)
            .Send(ToolResult("c2", "8").In("t1"), sequence: 6)
            .Send(Start("a1").In("t1"), sequence: 7)
            .Send(Delta("a1", "Total: 8").In("t1"))
            .Send(End("a1").In("t1"), sequence: 8)
            .Send(TurnFinished("t1").In("t1"), sequence: 9)
            .Send(ExecutionFinished("run1"), sequence: 10);

    [Fact]
    public async Task Grouped_ShowsARunOfCallsAsOneRowThatGrowsInPlace()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript, observation) = await OpenAsync(host);
        await using var _ = thread;
        var cellsAtKey = new List<Type>();
        await host.Dispatcher.Run(() => transcript.Changed += _ =>
        {
            if (transcript.Snapshot().Entries.FirstOrDefault(entry => entry.Key == "tools:c1") is { } row &&
                (cellsAtKey.Count == 0 || cellsAtKey[^1] != row.Cell.GetType()))
                cellsAtKey.Add(row.Cell.GetType());
        });

        observation
            .Send(ExecutionStarted("run1"), sequence: 1)
            .Send(TurnStarted("t1").In("t1"), sequence: 2)
            .Send(ToolStart("c1", "multiply").In("t1"), sequence: 3);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == "tools:c1", "the first call is shown");
        observation
            .Send(ToolResult("c1", "6").In("t1"), sequence: 4)
            .Send(ToolStart("c2", "add").In("t1"), sequence: 5)
            .Send(ToolResult("c2", "8").In("t1"), sequence: 6)
            .Send(Start("a1").In("t1"), sequence: 7)
            .Send(Delta("a1", "Total: 8").In("t1"))
            .Send(End("a1").In("t1"), sequence: 8)
            .Send(TurnFinished("t1").In("t1"), sequence: 9)
            .Send(ExecutionFinished("run1"), sequence: 10);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "Total: 8"), "the reply is shown");

        var entries = await host.EntriesAsync(transcript);
        var tools = Assert.Single(entries, entry => entry.Key == "tools:c1");
        var group = Assert.IsType<ToolGroupCell>(tools.Cell);
        Assert.Equal(["c1", "c2"], group.Group.Tools.Select(tool => tool.CallId));
        Assert.Equal(TranscriptEntryState.Final, tools.State);
        Assert.Contains("Used 2 tools", Plain(tools));
        Assert.Contains("multiply, add", Plain(tools));
        Assert.Equal([typeof(ToolCallCell), typeof(ToolGroupCell)], await host.Dispatcher.Run(() => cellsAtKey.ToArray()));
        Assert.DoesNotContain(entries, entry => entry.Cell is ToolCallCell);
        // The draft and the promoted final reply share one row.
        Assert.Single(entries, entry => entry.Key == "assistant:a1");
    }

    [Fact]
    public async Task Expanded_ShowsEachCallOnItsOwnRow()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript, observation) = await OpenAsync(host, new AgentTranscriptOptions { Work = WorkDisplay.Expanded });
        await using var _ = thread;

        SendTurnWithTwoTools(observation);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "Total: 8"), "the reply is shown");

        var entries = await host.EntriesAsync(transcript);
        Assert.Equal(["tool:c1", "tool:c2"], entries.Where(entry => entry.Cell is ToolCallCell).Select(entry => entry.Key));
        Assert.DoesNotContain(entries, entry => entry.Cell is ToolGroupCell);
    }

    [Fact]
    public async Task Collapsed_ShowsOneSummaryRowPerTurn_ThenTheReply()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript, observation) = await OpenAsync(host, new AgentTranscriptOptions { Work = WorkDisplay.Collapsed });
        await using var _ = thread;

        SendTurnWithTwoTools(observation);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "Total: 8"), "the reply is shown");

        var entries = await host.EntriesAsync(transcript);
        Assert.Equal(["work:turn:t1", "assistant:a1"], entries.Select(entry => entry.Key));
        var summary = Plain(entries[0]);
        Assert.Contains("done", summary);
        Assert.Contains("Used 2 tools", summary);
        Assert.Contains("multiply, add", summary);
    }

    [Fact]
    public async Task StoppedReply_IsClosedAsCancelled()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript, observation) = await OpenAsync(host);
        await using var _ = thread;

        observation
            .Send(ExecutionStarted("run1"), sequence: 1)
            .Send(TurnStarted("t1").In("t1"), sequence: 2)
            .Send(Start("a1").In("t1"), sequence: 3)
            .Send(Delta("a1", "Hal").In("t1"));
        await host.WaitForEntryAsync(transcript, entry => entry.Key == "assistant:a1", "the partial reply is shown");
        observation.Send(ExecutionFinished("run1", ThreadExecutionOutcome.Cancelled), sequence: 4);

        await host.WaitForEntryAsync(transcript,
            entry => entry.Key == "assistant:a1" && entry.Cell is MarkdownCell { Stream.State: HPD.TUI.Markdown.MarkdownMessageState.Cancelled },
            "the partial reply is closed as cancelled");
    }

    [Fact]
    public async Task Compaction_RedrawsTheTranscriptWithANotice()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript, observation) = await OpenAsync(host);
        await using var _ = thread;
        observation
            .Send(Start("u1", "user"), sequence: 1).Send(Delta("u1", "hello")).Send(End("u1"), sequence: 2);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == "user:u1", "the message is shown");

        observation.Send(new ThreadHistoryCompactionCheckpointEvent("c1", null!, null!, ["u1"], [], [], [], [], null!, T0), sequence: 3);

        await host.WaitForEntryAsync(transcript, entry => entry.Key == "compaction:c1", "the notice is shown");
        var entries = await host.EntriesAsync(transcript);
        Assert.Contains("History compacted (1 message)", Plain(Assert.Single(entries)));
    }

    [Fact]
    public async Task AsTuiModel_ChangesWithTheThread()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, _, observation) = await OpenAsync(host);
        await using var __ = thread;
        using var model = await host.Dispatcher.Run(() => thread.AsTuiModel());
        var changes = new List<ModelChange>();
        await host.Dispatcher.Run(() => model.Changed += changes.Add);

        observation.Send(Start("a1"), sequence: 1).Send(Delta("a1", "x"));

        await host.Dispatcher.WaitUntilAsync(() => changes.Count >= 1, "the model changes");
        Assert.Same(thread.Projection, model.Projection);
        Assert.Contains(ModelChange.Layout, await host.Dispatcher.Run(() => changes.ToArray()));
    }
}
