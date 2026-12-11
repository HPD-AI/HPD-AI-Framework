using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.TUI.Tests.Infrastructure;
using HPD.Agent.TUI.Threads;
using Microsoft.Extensions.AI;
using static HPD.Agent.TUI.Tests.TestSupport;
using static HPD.Agent.TUI.Tests.Threads.Ev;
using ClientToolText = HPD.Agent.ClientTools.TextContent;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>
/// Ported from typescript/hpd-agent-headless-ui/__tests__/thread-controller.test.ts,
/// thread-lifecycle.scenario.test.ts and load-thread-snapshot.test.ts. The TypeScript tests use a fake client; these
/// use the in-process runtime behind the hosting services, with scripted observations where the test feeds events.
/// </summary>
public sealed class AgentThreadControllerTests
{
    private static async Task<(AgentThread Thread, ScriptedObservation Observation, ThreadKey Key)> OpenScriptedAsync(
        AgentTestHost host,
        string? agentId = AgentTestHost.AgentId,
        long head = 0,
        AgentThreadOptions? options = null)
    {
        var key = await CreateThreadAsync(host);
        var observation = new ScriptedObservation(key);
        host.Streaming.Observe = _ => observation;
        host.Streaming.State = anchor => new ThreadRuntimeStateDto(new ThreadJournalCursor(head), null, []);
        var thread = await host.OpenAsync(ThreadTarget.Existing(key.SessionId, key.ThreadId, agentId), options);
        await host.Dispatcher.WaitUntilAsync(() => observation.ReadFrom is not null, "the thread is observed");
        return (thread, observation, key);
    }

    [Fact]
    public async Task Open_ObservesTheExactThreadFromItsBeginning()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, observation, key) = await OpenScriptedAsync(host);
        await using var _ = thread;

        Assert.Equal(1, host.Streaming.ObserveCalls);
        Assert.Equal(ThreadSetReadStart.Beginning, observation.ReadFrom);
        Assert.Equal(key, thread.Key);
        Assert.Equal(key, await host.ReadAsync(thread, projection => projection.Thread));
    }

    [Fact]
    public async Task History_IsProjectedOnce()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, observation, _) = await OpenScriptedAsync(host, head: 4);
        await using var __ = thread;

        observation
            .Send(Start("a1"), isLive: false, sequence: 1)
            .Send(Delta("a1", "Hel"), isLive: false, sequence: 2)
            .Send(Delta("a1", "lo"), isLive: false, sequence: 3)
            .Send(End("a1"), isLive: false, sequence: 4);

        await host.WaitUntilAsync(thread, projection => projection.Transcript.Any(message => message.Text == "Hello" && !message.IsStreaming),
            "the history is shown");
        var assistants = await host.ReadAsync(thread, projection => projection.Transcript.Where(message => message.Id == "a1").ToArray());
        Assert.Equal("Hello", Assert.Single(assistants).Text);
    }

    [Fact]
    public async Task Submit_NamesNoAgent_WhenTheTargetNamesNone()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, _, key) = await OpenScriptedAsync(host, agentId: null);
        await using var __ = thread;

        await thread.Actions.SubmitAsync("hello");

        var input = Assert.IsType<UserMessagesInputEvent>(Assert.Single(host.Streaming.Submitted));
        Assert.Null(input.AgentId);
    }

    [Fact]
    public async Task Submit_GoesToTheAgentRunningTheExecution()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, observation, _) = await OpenScriptedAsync(host, agentId: "agent-a");
        await using var __ = thread;
        observation.Send(ExecutionStarted("exec-b", "agent-b"), sequence: 1);
        await host.WaitUntilAsync(thread, projection => projection.Execution is { Status: ThreadExecutionViewStatus.Active }, "the run starts");

        await thread.Actions.SubmitAsync("also check the refund");

        var input = Assert.IsType<UserMessagesInputEvent>(Assert.Single(host.Streaming.Submitted));
        Assert.Equal("agent-b", input.AgentId);
    }

    [Fact]
    public async Task Submit_CarriesTheContent_ItsProperties_AndAClientInputId()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, _, _) = await OpenScriptedAsync(host);
        await using var __ = thread;
        var quote = new AdditionalPropertiesDictionary { ["quote"] = "selected text" };
        var image = new UriContent("https://assets.example/content-1", "image/png");

        await thread.Actions.SubmitAsync([new TextContent("inspect this"), image], additionalProperties: quote);

        var input = Assert.IsType<UserMessagesInputEvent>(Assert.Single(host.Streaming.Submitted));
        Assert.Equal(AgentTestHost.AgentId, input.AgentId);
        Assert.False(string.IsNullOrEmpty(input.ClientInputId));
        Assert.Null(input.RunConfig);
        var message = Assert.Single(input.Messages);
        Assert.Equal(ChatRole.User, message.Role);
        Assert.Equal("inspect this", Assert.IsType<TextContent>(message.Contents[0]).Text);
        Assert.Same(image, message.Contents[1]);
        Assert.Equal("selected text", message.AdditionalProperties!["quote"]);
    }

    [Fact]
    public async Task Submit_ShowsTheTextAtOnce_AsAnOptimisticMessage()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, _, _) = await OpenScriptedAsync(host);
        await using var __ = thread;

        await thread.Actions.SubmitAsync("hello now");

        var message = Assert.Single(await host.ReadAsync(thread, projection => projection.Transcript.ToArray()));
        Assert.Equal("user", message.Role);
        Assert.Equal("hello now", message.Text);
        Assert.False(message.IsStreaming);
        Assert.Equal(MessagePlacement.Optimistic, message.Placement);
        Assert.False(string.IsNullOrEmpty(message.ClientInputId));
    }

    [Fact]
    public async Task OptimisticText_IsReconciledByTheRuntimesMessage()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, observation, _) = await OpenScriptedAsync(host);
        await using var __ = thread;

        await thread.Actions.SubmitAsync("hello durable");
        var input = Assert.Single(host.Streaming.Submitted);
        observation
            .Send(Start("m-user-1", "user", clientInputId: input.ClientInputId), sequence: 1)
            .Send(Start("m-user-1", "user", clientInputId: input.ClientInputId), sequence: 1)
            .Send(Delta("m-user-1", "hello durable"))
            .Send(End("m-user-1"), sequence: 2);

        await host.WaitUntilAsync(thread, projection => projection.Transcript.Any(message => message.Id == "m-user-1" && !message.IsStreaming),
            "the runtime's message replaces the optimistic one");
        var (messages, timeline) = await host.ReadAsync(thread, projection => (projection.Transcript.ToArray(), projection.Timeline.ToArray()));
        var message = Assert.Single(messages);
        Assert.Equal("hello durable", message.Text);
        Assert.Equal(MessagePlacement.Transcript, message.Placement);
        Assert.Equal(input.ClientInputId, message.ClientInputId);
        var item = Assert.IsType<ThreadMessageItem>(Assert.Single(timeline));
        Assert.Equal("m-user-1", item.Message.Id);
    }

    [Fact]
    public async Task Submit_IsNotBlockedWhileTheThreadIsBusy()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, observation, _) = await OpenScriptedAsync(host);
        await using var __ = thread;
        observation.Send(ExecutionStarted("run-1"), sequence: 1);
        await host.WaitUntilAsync(thread, projection => projection.Activity.IsBusy, "the run starts");

        var submitted = await thread.Actions.SubmitAsync("busy submit");

        Assert.NotEqual("RequestPending", submitted.ErrorCode);
        var input = Assert.IsType<UserMessagesInputEvent>(Assert.Single(host.Streaming.Submitted));
        Assert.Equal("agent", input.AgentId);
    }

    [Fact]
    public async Task ClientToolAnswer_GoesToTheThreadThatAsked()
    {
        await using var host = await AgentTestHost.CreateAsync();
        host.Responses.AcceptAll = true;
        var (thread, observation, key) = await OpenScriptedAsync(host);
        await using var __ = thread;
        observation.Send(new ClientTools.ClientToolInvokeRequestEvent("tool-1", "pickFile", "call-1",
            new Dictionary<string, object?> { ["accept"] = "image/*" }, AgentInvocationMode.Synchronous), sequence: 1);
        await host.WaitUntilAsync(thread, projection => projection.PendingRequests.Count == 1, "the request is pending");

        var answered = await thread.Actions.AnswerClientToolAsync("tool-1", ClientTools.ClientToolInvokeOutcomeKind.Completed,
            [new ClientToolText("selected screenshot.png")]);

        Assert.True(answered.Value!.Accepted);
        var (asked, response) = Assert.Single(host.Responses.Answers);
        Assert.Equal(key, asked);
        var outcome = Assert.IsType<ClientTools.ClientToolInvokeOutcomeEvent>(response);
        Assert.Equal("tool-1", outcome.RequestId);
        Assert.Equal(ClientTools.ClientToolInvokeOutcomeKind.Completed, outcome.Outcome);
        Assert.Equal("selected screenshot.png", Assert.IsType<ClientToolText>(Assert.Single(outcome.Content!)).Text);
    }

    [Fact]
    public async Task Approve_IsAllowed_WhileTextWaitsOnARequest()
    {
        await using var host = await AgentTestHost.CreateAsync();
        host.Responses.AcceptAll = true;
        var (thread, observation, _) = await OpenScriptedAsync(host);
        await using var __ = thread;
        observation.Send(ExecutionStarted("run-1"), sequence: 1).Send(Permission("p1", "Bash", "permission"), sequence: 2);
        await host.WaitUntilAsync(thread, projection => projection.PendingRequests.Count == 1, "the request is pending");

        var blocked = await thread.Actions.SubmitAsync("not now");
        Assert.Equal(AgentServiceStatus.ValidationError, blocked.Status);
        Assert.Equal("RequestPending", blocked.ErrorCode);

        await thread.Actions.ApproveAsync("p1");

        var response = Assert.IsType<PermissionResponseEvent>(Assert.Single(host.Responses.Answers).Response);
        Assert.Equal("p1", response.RequestId);
        Assert.Equal("permission", response.SourceName);
        Assert.Equal("allow", response.ChoiceId);
    }

    [Fact]
    public async Task UnknownRequest_IsNotAnswered()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, _, _) = await OpenScriptedAsync(host);
        await using var __ = thread;

        var answered = await thread.Actions.AnswerClientToolAsync("missing", ClientTools.ClientToolInvokeOutcomeKind.Completed);

        Assert.Equal(AgentRespondStatus.NotFound, answered.Value!.Status);
        Assert.Empty(host.Responses.Answers);
        Assert.Empty(host.Streaming.Submitted);
    }

    [Fact]
    public async Task Dispose_StopsApplyingEvents()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var (thread, observation, _) = await OpenScriptedAsync(host);

        await thread.DisposeAsync();
        observation.Send(Start("a1"), sequence: 1);
        await Task.Delay(50);

        Assert.Empty(await host.ReadAsync(thread, projection => projection.Transcript.ToArray()));
    }

    [Fact]
    public async Task ApplicationEvents_ReachExtensions()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var analysis = ThreadEventExtension.Create(
            "analysis",
            (Latest: (string?)null, Count: 0),
            (state, evt, context) => evt is AnalysisCompletedEvent completed
                ? (completed.DatasetId, state.Count + (context.Phase == ThreadEventPhase.Live ? 1 : 0))
                : state,
            evt => evt is AnalysisCompletedEvent);
        var (thread, observation, _) = await OpenScriptedAsync(host, options: new AgentThreadOptions { Extensions = [analysis] });
        await using var _ = thread;

        observation.Send(new AnalysisCompletedEvent("dataset-42"), sequence: 7);

        await host.WaitUntilAsync(thread, projection => projection.GetExtensionState(analysis).Count == 1, "the extension sees the event");
        Assert.Equal("dataset-42", await host.ReadAsync(thread, projection => projection.GetExtensionState(analysis).Latest));
    }

    [Fact]
    public async Task Lifecycle_HistoryThenARunWithAPermission()
    {
        await using var host = await AgentTestHost.CreateAsync();
        host.Responses.AcceptAll = true;
        var (thread, observation, _) = await OpenScriptedAsync(host, head: 3);
        await using var __ = thread;
        var changes = 0;
        thread.Changed += _ => changes++;

        observation
            .Send(Start("u1", "user"), isLive: false, sequence: 1)
            .Send(Delta("u1", "hello"), isLive: false, sequence: 2)
            .Send(End("u1"), isLive: false, sequence: 3);
        await host.WaitUntilAsync(thread, projection => projection.Transcript.Count == 1, "the history is shown");
        Assert.Equal(["u1"], await host.ReadAsync(thread, projection => projection.Transcript.Select(message => message.Id).ToArray()));

        observation
            .Send(ExecutionStarted("run1"), sequence: 4)
            .Send(Start("a1"), sequence: 5)
            .Send(Delta("a1", "hi"))
            .Send(Permission("p1", "Bash", "permission"), sequence: 6);
        await host.WaitUntilAsync(thread, projection => projection.PendingRequests.Count == 1, "the request is pending");

        var state = await host.ReadAsync(thread, projection => (projection.Execution?.Status, projection.Activity.IsStreaming,
            projection.Transcript[^1].Text, projection.PendingRequests[0].Kind, projection.CanSend));
        Assert.Equal((ThreadExecutionViewStatus.Active, true, "hi", RuntimeRequestKind.Permission, false), state);

        var approval = await thread.Actions.ApproveAsync("p1");
        Assert.Equal(new AgentRespondResult(AgentRespondStatus.Accepted, "p1"), approval.Value);

        observation
            .Send(PermissionAnswer("p1", "allow", "permission"), sequence: 7)
            .Send(End("a1"), sequence: 8)
            .Send(ExecutionFinished("run1"), sequence: 9);
        await host.WaitUntilAsync(thread, projection => projection.Execution?.Status == ThreadExecutionViewStatus.Succeeded, "the run ends");

        var finished = await host.ReadAsync(thread, projection => (projection.PendingRequests.Count, projection.Activity.IsStreaming, projection.CanSend));
        Assert.Equal((0, false, true), finished);
        Assert.True(await host.Dispatcher.Run(() => changes) > 0);
    }

    [Fact]
    public async Task LoadSnapshot_ReadsTheThreadAndItsState_WithoutObservingAnEmptyJournal()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var key = await CreateThreadAsync(host);
        host.Streaming.State = anchor => new ThreadRuntimeStateDto(new ThreadJournalCursor(0), null,
            [new PendingAgentRequestDto(Permission("p1", "Bash"), T0, anchor)]);

        var loaded = await ThreadSnapshotLoader.LoadAsync(host.Services, key);

        Assert.Equal(AgentServiceStatus.Success, loaded.Status);
        var snapshot = loaded.Value!;
        Assert.Equal(key.ThreadId, snapshot.Thread!.Id);
        Assert.Equal(key.SessionId, snapshot.Thread.SessionId);
        Assert.Empty(snapshot.Events);
        Assert.Equal(new ThreadJournalCursor(0), snapshot.ObservedCursor);
        Assert.Empty(snapshot.Executions);
        Assert.Null(snapshot.ActiveExecution);
        Assert.Equal("p1", Assert.IsType<PermissionRequestEvent>(Assert.Single(snapshot.PendingRequests!).Request).RequestId);
        Assert.Equal(0, host.Streaming.ObserveCalls);
    }

    [Fact]
    public async Task LoadSnapshot_IncludesExecutionsOnRequest()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var thread = await host.OpenAsync(ThreadTarget.Draft(AgentTestHost.AgentId));
        await using (thread)
        {
            await thread.Actions.SubmitAsync("hi");
            await host.WaitUntilAsync(thread, projection => projection.Execution?.Status == ThreadExecutionViewStatus.Succeeded, "the run ends");
        }
        var key = thread.Key!.Value;

        var plain = await ThreadSnapshotLoader.LoadAsync(host.Services, key);
        var withExecutions = await ThreadSnapshotLoader.LoadAsync(host.Services, key, new ThreadSnapshotOptions { IncludeExecutions = true });

        Assert.Empty(plain.Value!.Executions);
        Assert.NotEmpty(withExecutions.Value!.Executions);
        Assert.NotEmpty(plain.Value.Events);
        var projection = new ThreadProjection();
        projection.Rehydrate(withExecutions.Value);
        Assert.Equal(["hi", "ok"], projection.Transcript.Select(message => message.Text));
    }

    [Fact]
    public async Task LoadSnapshot_ReadsTheJournalUpToTheStatesHead()
    {
        await using var host = await AgentTestHost.CreateAsync();
        var key = await CreateThreadAsync(host);
        var observation = new ScriptedObservation(key);
        host.Streaming.Observe = _ => observation;
        host.Streaming.State = _ => new ThreadRuntimeStateDto(new ThreadJournalCursor(2), null, []);
        observation
            .Send(User("user-1", "restore this message"), isLive: false, sequence: 2)
            .Send(User("user-2", "after the head"), isLive: false, sequence: 3);

        var snapshot = (await ThreadSnapshotLoader.LoadAsync(host.Services, key)).Value!;

        Assert.Equal(ThreadSetReadStart.Beginning, observation.ReadFrom);
        var item = Assert.Single(snapshot.Events);
        Assert.Equal("restore this message", Assert.IsType<UserMessageEvent>(item.Event).Text);
        Assert.Equal(key, item.Thread);
        Assert.Equal(0, item.Depth);
        Assert.Equal(new ThreadJournalCursor(2), snapshot.ObservedCursor);
    }
}

internal sealed record AnalysisCompletedEvent(string DatasetId) : AgentEvent;
