using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Data;
using HPD.Agent.TUI.Tests.Infrastructure;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Markdown;
using HPD.TUI.Transcript;
using static HPD.Agent.TUI.Tests.TestSupport;

namespace HPD.Agent.TUI.Tests;

public sealed class AgentThreadTests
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
    public async Task Draft_FirstSubmitCreatesSessionAndThread_ThenObserves()
    {
        await using var host = await AgentTestHost.CreateAsync();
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
        Assert.Equal(1, host.Streaming.ObserveCalls);
        var thread0 = await host.Services.Threads.GetThreadAsync(thread.Key!.Value.SessionId, thread.Key.Value.ThreadId);
        Assert.Equal(AgentServiceStatus.Success, thread0.Status);

        await host.WaitForEntryAsync(transcript, entry => IsFinalAssistant(entry, "ok"), "the answer is shown");
        Assert.Equal(AgentThreadFeed.Live, await host.ReadAsync(thread, _ => thread.Feed));
        var entries = await host.EntriesAsync(transcript);
        Assert.Contains(entries, entry => entry.Key?.StartsWith("user:", StringComparison.Ordinal) == true && Plain(entry).Contains("hello"));
    }

    [Fact]
    public async Task Existing_ReadsHistoryThenLive()
    {
        await using var host = await AgentTestHost.CreateAsync();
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
        await using var host = await AgentTestHost.CreateAsync();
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
        await using var host = await AgentTestHost.CreateAsync();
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
        await using var host = await AgentTestHost.CreateAsync(config => config.WithNativeFunction(HPDAIFunctionFactory.Create(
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
        await using var host = await AgentTestHost.CreateAsync(config => config.WithNativeFunction(HPDAIFunctionFactory.Create(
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
    public async Task ListenerThatThrows_IsDisabled_OthersKeepRunning()
    {
        await using var host = await AgentTestHost.CreateAsync();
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

    [Fact]
    public async Task Cancel_StopsTheRun()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var never = new TaskCompletionSource();
        host.Chat.Gated(never.Task, ["Hel"], ["lo"]);
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;

        Assert.Equal(AgentServiceStatus.ValidationError, (await thread.Actions.CancelAsync()).Status);
        await thread.Actions.SubmitAsync("hi");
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
        await using var host = await AgentTestHost.CreateAsync();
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
        await using var host = await AgentTestHost.CreateAsync();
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
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, transcript) = await OpenMappedAsync(host, ThreadTarget.Draft(AgentTestHost.AgentId));
        await using var _ = thread;
        thread.Actions.RunConfig = new AgentRunConfig { AllowUserQuestions = true, Streaming = new StreamingRunConfig() };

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
        await using var host = await AgentTestHost.CreateAsync();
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

}
