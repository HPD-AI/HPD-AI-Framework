using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Data;
using HPD.Agent.TUI.Tests.Infrastructure;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Markdown;
using HPD.TUI.Transcript;
using static HPD.Agent.TUI.Tests.TestSupport;

namespace HPD.Agent.TUI.Tests;

/// <summary>
/// The thread scenarios, written once and run in both hosting modes: <see cref="AgentThreadTests"/> against the
/// in-process services, <see cref="AgentThreadRemoteTests"/> against a server over HTTP. Both modes must satisfy the
/// same assertions.
/// </summary>
public abstract class AgentThreadScenarios(HostMode mode)
{
    protected HostMode Mode { get; } = mode;

    protected Task<AgentTestHost> CreateHostAsync(Action<AgentConfig>? configure = null, bool permissions = false)
        => AgentTestHost.CreateAsync(configure, permissions, Mode);

    [Fact]
    public async Task Draft_FirstSubmitCreatesSessionAndThread_ThenObserves()
    {
        await using var host = await CreateHostAsync();
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;

        Assert.True(thread.Target.IsDraft);
        Assert.Null(thread.Key);
        Assert.Equal(0, host.Streaming.ObserveCalls);
        Assert.Equal(AgentThreadFeed.Idle, await host.ReadAsync(thread, _ => thread.Feed));

        var submitted = await thread.Actions.SubmitAsync("hello");

        Assert.Equal(AgentServiceStatus.Success, submitted.Status);
        Assert.False(thread.Target.IsDraft);
        Assert.NotNull(thread.Key);
        var thread0 = await host.Services.Threads.GetThreadAsync(thread.Key!.Value.SessionId, thread.Key.Value.ThreadId);
        Assert.Equal(AgentServiceStatus.Success, thread0.Status);

        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the answer is shown");
        // Observing starts beside the submit. The answer can only have come through it.
        Assert.Equal(1, host.Streaming.ObserveCalls);
        Assert.Equal(AgentThreadFeed.Live, await host.ReadAsync(thread, _ => thread.Feed));
        var entries = await host.EntriesAsync(transcript);
        Assert.Contains(entries, entry => entry.Key?.StartsWith("user:", StringComparison.Ordinal) == true && Plain(entry).Contains("hello"));
    }

    [Fact]
    public async Task Existing_ReadsHistoryThenLive()
    {
        await using var host = await CreateHostAsync();
        ThreadKey key;
        {
            var (first, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
            await using var _ = first;
            await first.Actions.SubmitAsync("one");
            await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the first answer is shown");
            await host.WaitIdleAsync(first);
            key = first.Key!.Value;
        }
        var observedBefore = host.Streaming.ObserveCalls;

        var log = new ThreadEventLogExtension();
        var thread = await host.OpenAsync(ThreadTarget.Existing(key.SessionId, key.ThreadId, AgentTestHost.AgentId),
            new AgentThreadOptions { Extensions = [log] });
        await using var __ = thread;
        var reopened = new TranscriptModel();
        await host.Dispatcher.Run(() => thread.MapTranscript(reopened));
        await host.WaitForEntryAsync(reopened, entry => IsFinalAssistant(entry, "ok"), "history is shown");

        host.Chat.Text("two");
        await thread.Actions.SubmitAsync("again");
        await host.WaitForEntryAsync(reopened, entry => IsFinalAssistant(entry, "two"), "the live answer is shown");

        var entriesLog = await host.ReadAsync(thread, projection => projection.GetExtensionState(log).Entries.ToArray());
        var firstLive = Array.FindIndex(entriesLog, entry => entry.Phase == ThreadEventPhase.Live);
        Assert.True(firstLive > 0, "history comes first");
        Assert.All(entriesLog[..firstLive], entry => Assert.Equal(ThreadEventPhase.Replay, entry.Phase));
        Assert.Contains(entriesLog[..firstLive], entry => entry.Event is UserMessageEvent { Text: "one" });
        Assert.Contains(entriesLog[firstLive..], entry => entry.Event is UserMessageEvent { Text: "again" });
        Assert.Equal(1, host.Streaming.ObserveCalls - observedBefore);
        var entries = await host.EntriesAsync(reopened);
        Assert.Equal(4, entries.Count);
    }

    [Fact]
    public async Task StreamingText_GivesOneFinalizedMarkdownEntry()
    {
        await using var host = await CreateHostAsync();
        host.Chat.Text("Hel", "lo ", "**world**");
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;

        await thread.Actions.SubmitAsync("hi");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "Hello **world**"), "the answer completes");

        var assistants = (await host.EntriesAsync(transcript)).Where(entry => entry.Key!.StartsWith("assistant:", StringComparison.Ordinal)).ToArray();
        var entry = Assert.Single(assistants);
        Assert.Equal(MarkdownMessageState.Completed, ((MarkdownCell)entry.Cell).Stream.State);
        Assert.Equal(0, entry.Depth);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reasoning_ShownOrHidden(bool show)
    {
        await using var host = await CreateHostAsync();
        host.Chat.Reasoning("pondering", "answer");
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId),
            new AgentTranscriptOptions { ShowReasoning = show, ReasoningTitle = "Mulling" });
        await using var _ = thread;

        await thread.Actions.SubmitAsync("hi");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "answer"), "the answer completes");

        var reasoning = (await host.EntriesAsync(transcript)).Where(entry => entry.Key!.StartsWith("reasoning:", StringComparison.Ordinal)).ToArray();
        if (!show)
        {
            Assert.Empty(reasoning);
            return;
        }
        var cell = Assert.IsType<MarkdownCell>(Assert.Single(reasoning).Cell);
        Assert.Equal("Mulling", cell.Title);
        Assert.Equal("pondering", cell.Stream.Document.Source);
    }

    [Fact]
    public async Task ToolCall_IsOneEntryUpdatedInPlace_AndRenders()
    {
        await using var host = await CreateHostAsync(config => config.WithNativeFunction(HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>("found it"),
            new HPDAIFunctionFactoryOptions { Name = "lookup", Description = "Looks things up." })));
        host.Chat.ToolCall("lookup", "call-1", new Dictionary<string, object?> { ["query"] = "cats" });
        host.Chat.Text("done");
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        var toolStates = new List<ToolCallStatus>();
        var ids = new HashSet<string>();
        transcript.Changed += _ =>
        {
            foreach (var entry in transcript.Snapshot().Entries.Where(entry => entry.Cell is ToolCallCell))
            {
                ids.Add(entry.Id);
                var status = ((ToolCallCell)entry.Cell).Call.Status;
                if (toolStates.Count == 0 || toolStates[^1] != status)
                    toolStates.Add(status);
            }
        };

        await thread.Actions.SubmitAsync("find cats");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "done"), "the run completes");

        var entries = await host.EntriesAsync(transcript);
        var tool = Assert.Single(entries, entry => entry.Cell is ToolCallCell);
        var call = ((ToolCallCell)tool.Cell).Call;
        Assert.Equal("call-1", call.CallId);
        Assert.Equal("lookup", call.Name);
        Assert.Equal(ToolCallStatus.Completed, call.Status);
        Assert.Equal("found it", call.Result?.Text);
        Assert.True(call.Arguments.Root.TryGetString("query", out var query));
        Assert.Equal("cats", query);
        Assert.Equal(TranscriptEntryState.Final, tool.State);
        Assert.Single(await host.Dispatcher.Run(() => ids.ToArray()));
        Assert.Equal(ToolCallStatus.Completed, (await host.Dispatcher.Run(() => toolStates.ToArray()))[^1]);

        var rendered = Plain(tool);
        Assert.Contains("lookup", rendered);
        Assert.Contains("cats", rendered);
        Assert.Contains("found it", rendered);
    }

    [Fact]
    public async Task ToolCell_Option_ReplacesOrHidesTheCell()
    {
        await using var host = await CreateHostAsync(config => config.WithNativeFunction(HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>("x"),
            new HPDAIFunctionFactoryOptions { Name = "quiet", Description = "Quiet." })));
        host.Chat.ToolCall("quiet", "call-1");
        host.Chat.Text("done");
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId),
            new AgentTranscriptOptions { ToolCell = call => call.Name == "quiet" ? null : new ToolCallCell(call) });
        await using var _ = thread;

        await thread.Actions.SubmitAsync("go");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "done"), "the run completes");

        Assert.DoesNotContain(await host.EntriesAsync(transcript), entry => entry.Cell is ToolCallCell);
    }

    [Fact]
    public async Task ListenerThatThrows_IsDisabled_OthersKeepRunning()
    {
        await using var host = await CreateHostAsync();
        host.Chat.Text("a", "b", "c");
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        var faults = new List<AgentThreadFault>();
        var broken = 0;
        var working = 0;
        await host.Dispatcher.Run(() =>
        {
            thread.Faulted += faults.Add;
            thread.Changed += _ =>
            {
                broken++;
                throw new InvalidOperationException("boom");
            };
            thread.Changed += _ => working++;
        });

        await thread.Actions.SubmitAsync("hi");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "abc"), "the answer completes");

        Assert.Equal(1, await host.Dispatcher.Run(() => broken));
        Assert.True(await host.Dispatcher.Run(() => working) > 1);
        var fault = Assert.Single(await host.Dispatcher.Run(() => faults.ToArray()));
        Assert.Equal(AgentThreadFaultKind.Handler, fault.Kind);
        Assert.Equal("boom", fault.Exception.Message);
        Assert.Empty(host.Dispatcher.Errors);
    }

    [Fact]
    public async Task Cancel_StopsTheRun()
    {
        await using var host = await CreateHostAsync();
        var never = new TaskCompletionSource();
        host.Chat.Gated(never.Task, ["Hel"], ["lo"]);
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;

        Assert.Equal(AgentServiceStatus.ValidationError, (await thread.Actions.CancelAsync()).Status);
        await host.SubmitFollowedAsync(thread, "hi");
        await host.WaitUntilAsync(thread, projection => projection.Activity.IsBusy, "the run starts");
        await host.WaitForEntryAsync(transcript, entry => entry.Cell is MarkdownCell { Stream.Document.Source: "Hel" }, "the partial answer is shown");

        var cancelled = await thread.Actions.CancelAsync();

        Assert.True(cancelled.Status == AgentServiceStatus.Success, $"{cancelled.Status} {cancelled.ErrorCode} {cancelled.ErrorMessage}");
        Assert.IsType<CancelInputEvent>(host.Streaming.Submitted.Last());
        await host.WaitIdleAsync(thread);
        Assert.Null(await host.ReadAsync(thread, projection => projection.Error));
        await host.WaitForEntryAsync(
            transcript,
            entry => entry.Cell is MarkdownCell markdown && markdown.Stream.State != MarkdownMessageState.Streaming,
            "the partial answer is closed");
    }

    [Fact]
    public async Task NewThreadAndNavigate_SwitchWithANewHistoryEpoch()
    {
        await using var host = await CreateHostAsync();
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        await thread.Actions.SubmitAsync("first");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the answer is shown");
        await host.WaitIdleAsync(thread);
        var original = thread.Target;
        var epoch = await host.Dispatcher.Run(() => transcript.HistoryEpoch);

        var created = await thread.Actions.NewThreadAsync();

        Assert.Equal(AgentServiceStatus.Success, created.Status);
        Assert.Equal(original.SessionId, thread.Target.SessionId);
        Assert.Equal(created.Value!.Id, thread.Target.ThreadId);
        Assert.NotEqual(original.ThreadId, thread.Target.ThreadId);
        await host.Dispatcher.WaitUntilAsync(() => transcript.HistoryEpoch > epoch && transcript.Count == 0, "the transcript is cleared");
        epoch = await host.Dispatcher.Run(() => transcript.HistoryEpoch);

        var navigated = await thread.Actions.NavigateAsync(original);

        Assert.Equal(AgentServiceStatus.Success, navigated.Status);
        Assert.Equal(original, thread.Target);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the original history is shown");
        Assert.True(await host.Dispatcher.Run(() => transcript.HistoryEpoch) > epoch);
        Assert.Equal(2, (await host.EntriesAsync(transcript)).Count);

        var missing = await thread.Actions.NavigateAsync(ThreadTarget.Existing(original.SessionId!, "missing"));
        Assert.NotEqual(AgentServiceStatus.Success, missing.Status);
        Assert.Equal(original, thread.Target);
    }

    [Fact]
    public async Task Fork_SwitchesToTheFork()
    {
        await using var host = await CreateHostAsync();
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        await thread.Actions.SubmitAsync("keep me");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the answer is shown");
        await host.WaitIdleAsync(thread);
        var original = thread.Target;

        var forked = await thread.Actions.ForkAsync();

        Assert.Equal(AgentServiceStatus.Success, forked.Status);
        Assert.Equal(forked.Value!.Target.Id, thread.Target.ThreadId);
        Assert.NotEqual(original.ThreadId, thread.Target.ThreadId);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the fork's history is shown");
        Assert.Contains(await host.EntriesAsync(transcript), entry => entry.Key?.StartsWith("user:", StringComparison.Ordinal) == true && Plain(entry).Contains("keep me"));
    }

    [Fact]
    public async Task RunConfig_IsLayeredUnderTheCallsSettings()
    {
        await using var host = await CreateHostAsync();
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        thread.Actions.RunConfig = new AgentRunConfig { AllowUserQuestions = true, Streaming = new StreamingSettings() };

        var submitted = await thread.Actions.SubmitAsync("one", new AgentRunConfig { AllowUserQuestions = false });
        Assert.Equal(AgentServiceStatus.Success, submitted.Status);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the answer is shown");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the answer is shown");

        var input = Assert.IsType<UserMessagesInputEvent>(Assert.Single(host.Streaming.Submitted));
        Assert.False(input.RunConfig!.AllowUserQuestions);
        Assert.NotNull(input.RunConfig.Streaming);
        Assert.Equal(AgentTestHost.AgentId, input.AgentId);
    }

    [Fact]
    public async Task RenameSession_SetsTheTitle()
    {
        await using var host = await CreateHostAsync();
        var (thread, _) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var __ = thread;
        Assert.Null(await thread.Actions.RenameSessionAsync("nothing yet"));
        await thread.Actions.SubmitAsync("hi");

        var session = await thread.Actions.RenameSessionAsync("Cats");

        Assert.NotNull(session);
        Assert.Equal("Cats", session!.Metadata?[SessionDto.TitleMetadataKey].ToString());

        var other = await host.Services.Sessions.CreateSessionAsync(new CreateSessionRequest());
        var renamed = await thread.Actions.RenameSessionAsync("Dogs", other!.Id);
        Assert.Equal("Dogs", renamed!.Metadata?[SessionDto.TitleMetadataKey].ToString());
    }

    [Fact]
    public async Task SendMessage_CommitsTheUserMessage_AndShowsTheAssistant()
    {
        await using var host = await CreateHostAsync();
        var (thread, _) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;

        var submitted = await thread.Actions.SubmitAsync("hello");
        Assert.Equal(AgentServiceStatus.Success, submitted.Status);
        await host.WaitUntilAsync(thread, projection => projection.Execution?.Status == ThreadExecutionViewStatus.Succeeded, "the run ends");

        var (messages, execution, error, canSend) = await host.ReadAsync(thread, projection => (
            projection.Transcript.Select(message => (message.Role, message.Text, message.IsStreaming, message.Placement)).ToArray(),
            projection.Execution?.Status,
            projection.Error,
            projection.CanSend));
        Assert.Equal(
            [("user", "hello", false, MessagePlacement.Transcript), ("assistant", "ok", false, MessagePlacement.Final)],
            messages);
        Assert.Equal(ThreadExecutionViewStatus.Succeeded, execution);
        Assert.Null(error);
        Assert.True(canSend);
        Assert.Equal(AgentThreadFeed.Live, await host.ReadAsync(thread, _ => thread.Feed));
    }

    [Fact]
    public async Task StreamingText_ArrivesLive_AndTheCommittedMessageReplacesThePartial()
    {
        await using var host = await CreateHostAsync();
        var gate = new TaskCompletionSource();
        host.Chat.Gated(gate.Task, ["Hel", "lo "], ["world"]);
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;

        await host.SubmitFollowedAsync(thread, "hi");
        await host.WaitForEntryAsync(transcript,
            entry => entry.Key!.StartsWith("assistant:", StringComparison.Ordinal) && entry.State != TranscriptEntryState.Final &&
                     entry.Cell is MarkdownCell { Stream: { State: MarkdownMessageState.Streaming, Document.Source: "Hello " } },
            "the partial answer arrives");
        var live = Assert.Single(await host.EntriesAsync(transcript), entry => entry.Key!.StartsWith("assistant:", StringComparison.Ordinal));
        Assert.True(await host.ReadAsync(thread, projection => projection.Activity.IsStreaming));
        Assert.Equal(1, await host.ReadAsync(thread, projection => projection.Transcript.Count(message => message.Role == "user")));

        gate.SetResult();
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "Hello world"), "the committed answer replaces the partial");
        // The row is final when the message ends; the message is in the transcript when its turn does.
        await host.WaitUntilAsync(thread, projection => projection.Execution?.Status == ThreadExecutionViewStatus.Succeeded, "the run ends");

        var assistants = await host.ReadAsync(thread, projection => projection.Transcript.Where(message => message.Role == "assistant").ToArray());
        var committed = Assert.Single(assistants);
        Assert.Equal(live.Key, "assistant:" + committed.Id);
        Assert.Equal("Hello world", committed.Text);
        Assert.False(committed.IsStreaming);
        Assert.Single((await host.EntriesAsync(transcript)).Where(entry => entry.Key!.StartsWith("assistant:", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(ObservationFaultKind.Drop)]
    [InlineData(ObservationFaultKind.FellBehind)]
    public async Task ObservationCutMidRun_ResumesFromTheLastCommittedCursor_WithoutDuplicatesOrGaps(ObservationFaultKind fault)
    {
        await using var host = await CreateHostAsync();
        var gate = new TaskCompletionSource();
        host.Chat.Gated(gate.Task, ["Hel"], ["lo"]);
        var log = new ThreadEventLogExtension();
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId),
            threadOptions: new AgentThreadOptions { Extensions = [log] });
        await using var _ = thread;
        var feeds = new List<AgentThreadFeed>();
        var faults = new List<AgentThreadFault>();
        await host.Dispatcher.Run(() =>
        {
            thread.FeedChanged += feeds.Add;
            thread.Faulted += faults.Add;
        });

        await host.SubmitFollowedAsync(thread, "hi");
        await host.WaitForEntryAsync(transcript, entry => entry.Cell is MarkdownCell { Stream.Document.Source: "Hel" }, "the partial answer is shown");
        await host.Dispatcher.WaitUntilAsync(() => host.Faults.Open == 1, "one observation is being read");
        var started = host.Faults.Started;

        if (fault == ObservationFaultKind.Drop)
            host.Faults.Drop();
        else
            host.Faults.FellBehind();

        await host.Dispatcher.WaitUntilAsync(() => host.Faults.Started == started + 1 && host.Faults.Open == 1, "the thread reads again");
        await host.Dispatcher.WaitUntilAsync(() => thread.Feed == AgentThreadFeed.Live && feeds.Contains(AgentThreadFeed.Reconnecting), "the feed recovers");
        gate.SetResult();
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "Hello"), "the answer completes");
        await host.WaitUntilAsync(thread, projection => projection.Execution?.Status == ThreadExecutionViewStatus.Succeeded, "the run ends");

        var entries = await host.EntriesAsync(transcript);
        Assert.Equal(2, entries.Count);
        Assert.Single(entries, entry => entry.Key!.StartsWith("user:", StringComparison.Ordinal));
        Assert.Single(entries, entry => entry.Key!.StartsWith("assistant:", StringComparison.Ordinal));
        var messages = await host.ReadAsync(thread, projection => projection.Transcript.Select(message => (message.Role, message.Text)).ToArray());
        Assert.Equal([("user", "hi"), ("assistant", "Hello")], messages);

        // Every committed event of the journal was applied once and in order: no duplicate and no missing sequence.
        var sequences = (await host.ReadAsync(thread, projection => projection.GetExtensionState(log).Entries.ToArray()))
            .Select(entry => entry.Event.ThreadSequenceNumber).Where(sequence => sequence > 0).ToArray();
        Assert.Equal(Enumerable.Range(1, sequences.Length).Select(sequence => (long)sequence), sequences);
        var key = thread.Key!.Value;
        var journal = (await ThreadSnapshotLoader.LoadAsync(host.Services, key)).Value!.Events.Count;
        Assert.Equal(journal, sequences.Length);

        var seen = await host.ReadAsync(thread, _ => feeds.ToArray());
        Assert.True(Array.IndexOf(seen, AgentThreadFeed.Reconnecting) >= 0, $"Reconnecting was reported: {string.Join(", ", seen)}");
        Assert.Equal(AgentThreadFeed.Live, seen[^1]);
        // A lost connection is a feed fault; a reader that fell behind just resumes.
        var reported = await host.Dispatcher.Run(() => faults.Select(item => item.Kind).ToArray());
        Assert.Equal(fault == ObservationFaultKind.Drop ? [AgentThreadFaultKind.Feed] : [], reported);
    }

    [Fact]
    public async Task Cancel_ProjectionShowsTheCancelledRun()
    {
        await using var host = await CreateHostAsync();
        var never = new TaskCompletionSource();
        host.Chat.Gated(never.Task, ["Hel"], ["lo"]);
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        await host.SubmitFollowedAsync(thread, "hi");
        await host.WaitForEntryAsync(transcript, entry => entry.Cell is MarkdownCell { Stream.Document.Source: "Hel" }, "the partial answer is shown");

        var cancelled = await thread.Actions.CancelAsync("stop");

        Assert.Equal(AgentServiceStatus.Success, cancelled.Status);
        await host.WaitUntilAsync(thread, projection => projection.Execution?.Status == ThreadExecutionViewStatus.Cancelled, "the run is cancelled");
        var (busy, streaming, error, canSend) = await host.ReadAsync(thread, projection => (
            projection.Activity.IsBusy, projection.Transcript.Any(message => message.IsStreaming), projection.Error, projection.CanSend));
        Assert.False(busy);
        Assert.False(streaming);
        Assert.Null(error);
        Assert.True(canSend);
        var executions = (await host.Services.ThreadExecutions.ListExecutionsAsync(thread.Key!.Value.SessionId, thread.Key.Value.ThreadId)).Value!;
        Assert.All(executions, execution => Assert.NotNull(execution.FinishedAt));
    }

    [Fact]
    public async Task Fork_AtAMessage_KeepsTheHistoryUpToIt()
    {
        await using var host = await CreateHostAsync();
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        host.Chat.Text("first answer");
        await thread.Actions.SubmitAsync("one");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "first answer"), "the first answer is shown");
        await host.WaitIdleAsync(thread);
        host.Chat.Text("second answer");
        await thread.Actions.SubmitAsync("two");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "second answer"), "the second answer is shown");
        await host.WaitIdleAsync(thread);
        var original = thread.Target;
        var firstAnswer = (await host.ReadAsync(thread, projection => projection.Transcript.ToArray()))[1];
        Assert.Equal("first answer", firstAnswer.Text);

        var forked = await thread.Actions.ForkAsync(firstAnswer.Id);

        Assert.Equal(AgentServiceStatus.Success, forked.Status);
        Assert.Equal(forked.Value!.Target.Id, thread.Target.ThreadId);
        Assert.Equal(original.SessionId, thread.Target.SessionId);
        Assert.NotEqual(original.ThreadId, thread.Target.ThreadId);
        await host.Dispatcher.WaitUntilAsync(
            () => thread.Projection.Thread?.ThreadId == forked.Value.Target.Id && thread.Projection.Transcript.Count == 2 &&
                  thread.Projection.Transcript.All(message => !message.IsStreaming),
            "the fork's history is shown");
        Assert.Equal(["one", "first answer"], await host.ReadAsync(thread, projection => projection.Transcript.Select(message => message.Text).ToArray()));

        var kept = (await ThreadSnapshotLoader.LoadAsync(host.Services, new ThreadKey(original.SessionId!, original.ThreadId!))).Value!;
        var untouched = new ThreadProjection();
        untouched.Rehydrate(kept);
        Assert.Equal(["one", "first answer", "two", "second answer"], untouched.Transcript.Select(message => message.Text));
    }

    [Fact]
    public async Task Compact_ShowsTheNotice_AndTheThreadStaysUsable()
    {
        await using var host = await CreateHostAsync(config => config.WithCompaction());
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        await thread.Actions.SubmitAsync("remember this");
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the answer is shown");
        await host.WaitUntilAsync(thread, projection => projection.Execution?.Status == ThreadExecutionViewStatus.Succeeded, "the run ends");
        var firstExecution = await host.ReadAsync(thread, projection => projection.Execution!.ThreadExecutionId);
        host.Chat.Text("a summary");

        var compacted = await thread.Actions.CompactAsync();

        Assert.Equal(AgentServiceStatus.Success, compacted.Status);
        var started = Assert.IsType<AgentAdmission.Started>(compacted.Value!.Admission);
        var key = thread.Key!.Value;
        var deadline = DateTime.UtcNow + WaitLimit;
        ThreadExecutionDto? compaction = null;
        while (compaction?.FinishedAt is null)
        {
            Assert.True(DateTime.UtcNow < deadline, "the compaction execution ends");
            await Task.Delay(20);
            compaction = (await host.Services.ThreadExecutions.ListExecutionsAsync(key.SessionId, key.ThreadId)).Value!
                .SingleOrDefault(execution => execution.ThreadExecutionId == started.ThreadExecutionId);
        }
        Assert.Null(compaction.Error);
        Assert.NotEqual(firstExecution, started.ThreadExecutionId);
        await host.WaitForEntryAsync(transcript, entry => entry.Key?.StartsWith("compaction:", StringComparison.Ordinal) == true, "the compaction notice is shown");
        Assert.Null(await host.ReadAsync(thread, projection => projection.Error));

        host.Chat.Text("still here");
        Assert.Equal(AgentServiceStatus.Success, (await thread.Actions.SubmitAsync("again")).Status);
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "still here"), "the thread answers after compaction");
    }

    [Fact]
    public async Task LoadSnapshot_ReadsTheHistoryAndTheState_OfAnExistingThread()
    {
        await using var host = await CreateHostAsync();
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using (thread)
        {
            await thread.Actions.SubmitAsync("hi");
            await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the answer is shown");
            await host.WaitUntilAsync(thread, projection => projection.Execution?.Status == ThreadExecutionViewStatus.Succeeded, "the run ends");
        }
        var key = thread.Key!.Value;

        var plain = await ThreadSnapshotLoader.LoadAsync(host.Services, key);
        var withExecutions = await ThreadSnapshotLoader.LoadAsync(host.Services, key, new ThreadSnapshotOptions { IncludeExecutions = true });

        Assert.Equal(AgentServiceStatus.Success, plain.Status);
        var snapshot = plain.Value!;
        Assert.Equal(key.ThreadId, snapshot.Thread!.Id);
        Assert.Equal(key.SessionId, snapshot.Thread.SessionId);
        Assert.True(snapshot.ObservedCursor!.Value.SequenceNumber > 0);
        Assert.Empty(snapshot.PendingRequests ?? []);
        Assert.Contains(snapshot.Events, item => item.Event is UserMessageEvent { Text: "hi" });
        Assert.Empty(snapshot.Executions);
        Assert.NotEmpty(withExecutions.Value!.Executions);
        var projection = new ThreadProjection();
        projection.Rehydrate(withExecutions.Value);
        Assert.Equal(["hi", "ok"], projection.Transcript.Select(message => message.Text));

        var missing = await ThreadSnapshotLoader.LoadAsync(host.Services, new ThreadKey(key.SessionId, "missing"));
        Assert.Equal(AgentServiceStatus.NotFound, missing.Status);
    }
}

/// <summary>The scenarios against the in-process services, and those that script the observation itself.</summary>
public sealed class AgentThreadTests() : AgentThreadScenarios(HostMode.InProcess)
{
    [Fact]
    public async Task HostingServicesCreate_BuildsEveryService()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var services = HPDAgentHostingServices.Create(host.Host);

        Assert.NotNull(services.Sessions);
        Assert.NotNull(services.Threads);
        Assert.NotNull(services.ThreadExecutions);
        Assert.NotNull(services.Content);
        Assert.NotNull(services.Agents);
        Assert.NotNull(services.MiddlewareResponses);
        Assert.NotNull(services.Streaming);
        Assert.NotNull(services.Capabilities);
        Assert.NotNull(services.Composition);
        Assert.NotNull(services.ProviderAccounts);
        Assert.Throws<ArgumentNullException>(() => HPDAgentHostingServices.Create(null!));

        var session = await services.Sessions.CreateSessionAsync(new HPD.Agent.Hosting.Data.CreateSessionRequest());
        Assert.NotNull(session);
    }

    [Fact]
    public async Task HiddenMessage_IsSkipped_AndChildEventsAreIndented()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var key = await CreateThreadAsync(host);
        var observation = new ScriptedObservation(key);
        host.Streaming.Observe = _ => observation;
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Existing(key.SessionId, key.ThreadId),
            threadOptions: new AgentThreadOptions { Hierarchy = AgentEventHierarchy.ThreadAndDescendants });
        await using var _ = thread;
        var child = new ThreadKey(key.SessionId, "child");

        observation
            .Send(new TextMessageStartEvent("hidden", "assistant", Visibility: AgentMessageVisibility.Hidden), sequence: 1)
            .Send(new TextDeltaEvent("secret", "hidden"))
            .Send(new TextMessageEndEvent("hidden"), sequence: 2)
            .Send(new TextMessageStartEvent("shown", "assistant"), sequence: 1, origin: child, path: [key, child])
            .Send(new TextDeltaEvent("visible", "shown"), origin: child, path: [key, child])
            .Send(new TextMessageEndEvent("shown"), sequence: 2, origin: child, path: [key, child]);

        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "visible"), "the child message is shown");
        var entry = Assert.Single(await host.EntriesAsync(transcript));
        Assert.Equal(1, entry.Depth);
    }

    [Fact]
    public async Task FellBehind_ReconnectsWithoutDuplicates()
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
        var thread = await host.OpenAsync(ThreadTarget.Existing(key.SessionId, key.ThreadId));
        await using var _ = thread;
        var transcript = new TranscriptModel();
        var feeds = new List<AgentThreadFeed>();
        await host.Dispatcher.Run(() =>
        {
            thread.MapTranscript(transcript);
            thread.FeedChanged += feeds.Add;
        });
        await host.Dispatcher.WaitUntilAsync(() => { lock (observations) return observations.Count == 1; }, "the thread is observed");

        var first = observations[0];
        first
            .Send(new UserMessageEvent("question", "u1"), sequence: 1)
            .Send(new TextMessageStartEvent("a1", "assistant"), sequence: 2)
            .Send(new TextDeltaEvent("Hello ", "a1"));
        await host.WaitForEntryAsync(transcript, entry => entry.Cell is MarkdownCell { Stream.Document.Source: "Hello " }, "the partial answer is shown");
        first.FallBehind();

        await host.Dispatcher.WaitUntilAsync(() => { lock (observations) return observations.Count == 2 && observations[1].ReadFrom is not null; }, "the thread reads again");
        var second = observations[1];
        // The journal again holds everything from where the reader resumes: the history it already showed and the
        // finished message as one stored delta.
        second
            .Send(new UserMessageEvent("question", "u1"), isLive: false, sequence: 1)
            .Send(new TextMessageStartEvent("a1", "assistant"), isLive: false, sequence: 2)
            .Send(new TextDeltaEvent("Hello world", "a1"), isLive: false, sequence: 3)
            .Send(new TextMessageEndEvent("a1"), isLive: false, sequence: 4);

        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "Hello world"), "the answer completes");
        var entries = await host.EntriesAsync(transcript);
        Assert.Equal(2, entries.Count);
        Assert.Single(entries, entry => entry.Key == "user:u1");
        Assert.Single(entries, entry => entry.Key == "assistant:a1");
        Assert.Equal(["u1", "a1"], await host.ReadAsync(thread, projection => projection.Transcript.Select(message => message.Id).ToArray()));

        // The feed reports the gap and the recovery, so an app can show "reconnecting" and clear it again.
        var seen = await host.ReadAsync(thread, _ => feeds.ToArray());
        var gap = Array.IndexOf(seen, AgentThreadFeed.Reconnecting);
        Assert.True(gap >= 0, $"Reconnecting was reported: {string.Join(", ", seen)}");
        Assert.Equal(AgentThreadFeed.Live, seen[^1]);
        Assert.Equal(AgentThreadFeed.Live, await host.ReadAsync(thread, _ => thread.Feed));
    }
}

/// <summary>The same scenarios against a server over HTTP, through the remote hosting services.</summary>
public sealed class AgentThreadRemoteTests() : AgentThreadScenarios(HostMode.Remote)
{
    [Fact]
    public async Task Services_AreTheRemoteOnes_OverTheSameRuntime()
    {
        await using var host = await AgentTestHost.CreateAsync(mode: HostMode.Remote);

        Assert.StartsWith("Remote", host.Services.Threads.GetType().Name);
        var created = await host.Services.Sessions.CreateSessionAsync(new CreateSessionRequest());
        // What was created over HTTP is in the server's runtime.
        Assert.NotNull(await HPDAgentHostingServices.Create(host.Host).Sessions.GetSessionAsync(created!.Id));
    }

    [Fact]
    public async Task Draft_SlowEventStream_StillShowsTheWholeRun()
    {
        await using var host = await AgentTestHost.CreateAsync(mode: HostMode.Remote);
        host.Connection!.ConnectDelay = TimeSpan.FromMilliseconds(400);
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;

        await thread.Actions.SubmitAsync("hello");

        // The run may finish before the event stream connects: its committed events are read from the journal.
        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the answer is shown");
        await host.WaitUntilAsync(thread, projection => projection.Execution?.Status == ThreadExecutionViewStatus.Succeeded, "the run ends");
        Assert.Equal(["hello", "ok"], await host.ReadAsync(thread, projection => projection.Transcript.Select(message => message.Text).ToArray()));
        Assert.Equal(2, (await host.EntriesAsync(transcript)).Count);
    }
}
