using HPD.Agent.Hosting.Data;
using HPD.Agent.TUI.Tests.Infrastructure;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Components;
using HPD.TUI.Models;
using HPD.TUI.Transcript;
using static HPD.Agent.TUI.Tests.TestSupport;
using static HPD.Agent.TUI.Tests.Threads.Ev;
using static HPD.Agent.TUI.Tests.Threads.ThreadExtensionRowsTests;

namespace HPD.Agent.TUI.Tests;

/// <summary>How <see cref="AgentTranscriptMapping"/> shows extension rows and leaves claimed calls out.</summary>
public sealed class ExtensionRowsMappingTests
{
    private const string RowKey = "extension:8:my.tests:tests:r1";

    private interface ITestRow;

    private record BaseRow(string Text) : ITestRow;

    private sealed record DerivedRow(string Text) : BaseRow(Text);

    private sealed record OtherRow(string Text) : ITestRow;

    private sealed record HiddenRow;

    private sealed record RowEvent(string Id, object Payload) : AgentEvent;

    private static readonly ThreadEventExtension<int> Rows = ThreadEventExtension.Create<int>("rows", 0, (state, e, context) =>
    {
        var row = (RowEvent)e;
        context.Items.Upsert(row.Id, row.Payload);
        return state + 1;
    }, static e => e is RowEvent);

    private static AgentTranscriptOptions WithTestRuns(AgentTranscriptOptions? options = null)
        => (options ?? new AgentTranscriptOptions()).Item<TestRunRow>(row => new NoticeCell($"tests {row.RunId}: {row.Passed} passed"));

    private static async Task<(AgentThread Thread, TranscriptModel Transcript, ScriptedObservation Observation)> OpenAsync(
        AgentTestHost host,
        AgentTranscriptOptions options,
        params ThreadEventExtension[] extensions)
    {
        var key = await CreateThreadAsync(host);
        var observation = new ScriptedObservation(key);
        host.Streaming.Observe = _ => observation;
        host.Streaming.State = _ => new ThreadRuntimeStateDto(new ThreadJournalCursor(0), null, []);
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Existing(key.SessionId, key.ThreadId), options,
            new AgentThreadOptions { Extensions = extensions.Length == 0 ? [new TestRuns()] : extensions });
        return (thread, transcript, observation);
    }

    private static void SendTurnWithClaimedCall(ScriptedObservation observation)
        => observation
            .Send(ExecutionStarted("run1"), sequence: 1)
            .Send(TurnStarted("t1").In("t1"), sequence: 2)
            .Send(ToolStart("c1", "ReadFile").In("t1"), sequence: 3)
            .Send(ToolResult("c1", "text").In("t1"), sequence: 4)
            // Claimed by a domain event before the call starts.
            .Send(new TestStartedEvent("r1", CallId: "c2"), sequence: 5)
            .Send(ToolStart("c2", "Bash").In("t1"), sequence: 6)
            .Send(new TestPassedEvent("r1"), sequence: 7)
            .Send(ToolResult("c2", "ok").In("t1"), sequence: 8)
            // Claimed by its own start.
            .Send(ToolStart("c3", "RunTests").In("t1"), sequence: 9)
            .Send(ToolResult("c3", "ok").In("t1"), sequence: 10)
            .Send(ToolStart("c4", "ReadFile").In("t1"), sequence: 11)
            .Send(ToolResult("c4", "text").In("t1"), sequence: 12)
            .Send(Start("a1").In("t1"), sequence: 13)
            .Send(Delta("a1", "Done").In("t1"))
            .Send(End("a1").In("t1"), sequence: 14)
            .Send(TurnFinished("t1").In("t1"), sequence: 15)
            .Send(ExecutionFinished("run1"), sequence: 16);

    [Theory]
    [InlineData(WorkDisplay.Expanded)]
    [InlineData(WorkDisplay.Grouped)]
    [InlineData(WorkDisplay.Collapsed)]
    public async Task ClaimedCalls_AreNotShown_InAnyWorkDisplay(WorkDisplay display)
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript, observation) = await OpenAsync(host, WithTestRuns(new AgentTranscriptOptions { Work = display }));
        await using var _ = thread;

        SendTurnWithClaimedCall(observation);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "Done"), "the reply is shown");

        var entries = await host.EntriesAsync(transcript);
        var keys = entries.Select(entry => entry.Key!).ToArray();
        Assert.DoesNotContain(entries, entry => entry.Cell is ToolCallCell { Call.CallId: "c2" or "c3" });
        Assert.DoesNotContain(entries, entry => entry.Cell is ToolGroupCell group &&
            group.Group.Tools.Any(tool => tool.IsClaimed));
        switch (display)
        {
            case WorkDisplay.Expanded:
                Assert.Equal(["tool:c1", RowKey, "tool:c4", "assistant:a1"], keys);
                break;
            case WorkDisplay.Grouped:
                // The extension's row splits the run; the claimed calls around it do not count.
                Assert.Equal(["tools:c1", RowKey, "tools:c4", "assistant:a1"], keys);
                break;
            case WorkDisplay.Collapsed:
                Assert.Equal(["work:turn:t1", "assistant:a1"], keys);
                Assert.Contains("Used 2 tools", Plain(entries[0]));
                Assert.Contains("ReadFile ×2", Plain(entries[0]));
                break;
        }
        if (display != WorkDisplay.Collapsed)
        {
            var row = Assert.Single(entries, entry => entry.Key == RowKey);
            Assert.Contains("tests r1: 1 passed", Plain(row));
            Assert.Equal(TranscriptEntryState.Final, row.State);
        }
    }

    [Fact]
    public async Task Rows_UpdateInPlace_AndAReconnectDoesNotDuplicateThem()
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
        var thread = await host.OpenAsync(ThreadTarget.Existing(key.SessionId, key.ThreadId),
            new AgentThreadOptions { Extensions = [new TestRuns()] });
        await using var _ = thread;
        var transcript = new TranscriptModel();
        await host.Dispatcher.Run(() => thread.MapTranscript(transcript, WithTestRuns()));
        await host.Dispatcher.WaitUntilAsync(() => { lock (observations) return observations.Count == 1; }, "the thread is observed");

        observations[0]
            .Send(new UserMessageEvent("test it", "u1"), sequence: 1)
            .Send(new TestStartedEvent("r1"), sequence: 2)
            .Send(new UserMessageEvent("and then", "u2"), sequence: 3)
            .Send(new TestPassedEvent("r1"), sequence: 4);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == RowKey && Plain(entry).Contains("1 passed"), "the row updates");
        observations[0].FallBehind();

        await host.Dispatcher.WaitUntilAsync(() => { lock (observations) return observations.Count == 2 && observations[1].ReadFrom is not null; },
            "the thread reads again");
        observations[1]
            .Send(new UserMessageEvent("test it", "u1"), isLive: false, sequence: 1)
            .Send(new TestStartedEvent("r1"), isLive: false, sequence: 2)
            .Send(new UserMessageEvent("and then", "u2"), isLive: false, sequence: 3)
            .Send(new TestPassedEvent("r1"), isLive: false, sequence: 4)
            .Send(new TestPassedEvent("r1"), sequence: 5);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == RowKey && Plain(entry).Contains("2 passed"), "the row updates again");

        var entries = await host.EntriesAsync(transcript);
        Assert.Equal(["user:u1", RowKey, "user:u2"], entries.Select(entry => entry.Key));
        Assert.Equal(["message:u1", RowKey, "message:u2"], await host.ReadAsync(thread, projection => projection.Ids()));
    }

    [Fact]
    public async Task Item_TheMostSpecificRegistrationWins_NullHides_AndUnregisteredIsNotShown()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var options = new AgentTranscriptOptions()
            .Item<DerivedRow>(row => new NoticeCell("derived " + row.Text))
            .Item<ITestRow>(_ => new NoticeCell("interface"))
            .Item<BaseRow>(row => new NoticeCell("base " + row.Text))
            .Item<object>(_ => new NoticeCell("object"))
            .Item<HiddenRow>(_ => null);
        var (thread, transcript, observation) = await OpenAsync(host, options, Rows);
        await using var _ = thread;

        observation
            .Send(new RowEvent("1", new DerivedRow("a")), sequence: 1)
            .Send(new RowEvent("2", new BaseRow("b")), sequence: 2)
            .Send(new RowEvent("3", new OtherRow("c")), sequence: 3)
            .Send(new RowEvent("4", new HiddenRow()), sequence: 4)
            .Send(new RowEvent("5", "text"), sequence: 5)
            .Send(new UserMessageEvent("end", "u1"), sequence: 6);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == "user:u1", "every event is applied");

        var entries = await host.EntriesAsync(transcript);
        Assert.Equal(["extension:4:rows:1", "extension:4:rows:2", "extension:4:rows:3", "extension:4:rows:5", "user:u1"],
            entries.Select(entry => entry.Key));
        Assert.Contains("derived a", Plain(entries[0]));
        Assert.Contains("base b", Plain(entries[1]));
        Assert.Contains("interface", Plain(entries[2]));
        Assert.Contains("object", Plain(entries[3]));
        Assert.Equal(5, await host.ReadAsync(thread, projection => projection.GetState(Rows)));

        // Without an object registration, a payload no registration fits is not shown.
        Assert.Empty(new AgentTranscriptOptions().ItemRenderers);
        var narrow = new AgentTranscriptOptions().Item<BaseRow>(row => new NoticeCell(row.Text));
        Assert.Single(narrow.ItemRenderers);
        var transcript2 = new TranscriptModel();
        await host.Dispatcher.Run(() => thread.MapTranscript(transcript2, narrow));
        var shown = await host.EntriesAsync(transcript2);
        Assert.Equal(["extension:4:rows:1", "extension:4:rows:2", "user:u1"], shown.Select(entry => entry.Key));
    }

    [Fact]
    public async Task RowsInWork_StayLiveWhileTheTurnRuns_AndTheModelReportsLayout()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript, observation) = await OpenAsync(host, WithTestRuns(new AgentTranscriptOptions { Work = WorkDisplay.Expanded }));
        await using var _ = thread;
        using var model = await host.Dispatcher.Run(() => thread.AsTuiModel());

        observation
            .Send(ExecutionStarted("run1"), sequence: 1)
            .Send(TurnStarted("t1").In("t1"), sequence: 2)
            .Send(new TestStartedEvent("r1"), sequence: 3);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == RowKey && entry.State == TranscriptEntryState.Live, "the row is live");

        var changes = new List<ModelChange>();
        await host.Dispatcher.Run(() => model.Changed += changes.Add);
        observation.Send(new TestPassedEvent("r1"), sequence: 4);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == RowKey && Plain(entry).Contains("1 passed"), "the row updates");
        Assert.Contains(ModelChange.Layout, await host.Dispatcher.Run(() => changes.ToArray()));

        observation.Send(TurnFinished("t1").In("t1"), sequence: 5);
        await host.WaitForEntryAsync(transcript, entry => entry.Key == RowKey && entry.State == TranscriptEntryState.Final, "the row is final");
    }

    [Fact]
    public async Task ChildThreadRows_AreKeyedWithTheirThread()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript, observation) = await OpenAsync(host, WithTestRuns());
        await using var _ = thread;
        var key = await host.ReadAsync(thread, projection => projection.Thread!.Value);
        var child = new ThreadKey(key.SessionId, "child");

        observation.Send(new TestStartedEvent("r1"), sequence: 1, origin: child, path: [key, child]);

        await host.WaitForEntryAsync(transcript, entry => entry.Key == $"{RowKey}@{child.SessionId}/child", "the child's row is shown");
        var entry = Assert.Single(await host.EntriesAsync(transcript));
        Assert.Equal(1, entry.Depth);
        Assert.Empty(await host.ReadAsync(thread, projection => projection.Timeline));
    }
}
