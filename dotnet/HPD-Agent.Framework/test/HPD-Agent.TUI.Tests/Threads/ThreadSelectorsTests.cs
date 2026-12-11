using HPD.Agent.TUI.Threads;
using static HPD.Agent.TUI.Tests.Threads.Ev;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>
/// Ported from typescript/hpd-agent-headless-ui/__tests__/thread-selectors.test.ts (its non-branch parts). The
/// TypeScript tests build snapshots by hand; a C# projection is only built from events, so these drive one.
/// </summary>
public sealed class ThreadSelectorsTests
{
    [Fact]
    public void LatestMessage_IsTheLastTranscriptMessage()
    {
        var projection = new ThreadProjection().Project([.. Message("u1", "user", "hello"), .. Message("a1", "assistant", "hi")]);

        Assert.Equal("a1", projection.GetLatestMessage()?.Id);
        Assert.Equal(["u1", "a1"], projection.Transcript.Select(message => message.Id));
        Assert.Null(new ThreadProjection().GetLatestMessage());
    }

    [Fact]
    public void Messages_AreFoundByRoleAndId()
    {
        var projection = new ThreadProjection().Project(
            [.. Message("u1", "user", "a"), .. Message("a1", "assistant", "b"), .. Message("u2", "user", "c")]);

        Assert.Equal("u2", projection.GetLastUserMessage()?.Id);
        Assert.Equal("a1", projection.GetLastAssistantMessage()?.Id);
        Assert.Equal("user", projection.FindMessage("u1")?.Role);
        Assert.Null(projection.FindMessage("missing"));
    }

    [Fact]
    public void MessageStatus_FollowsThinkingStreamingAndActiveTools()
    {
        Assert.Equal(MessageStatus.Thinking, new ThreadMessage("m", "assistant") { IsThinking = true, IsStreaming = true }.Status);
        Assert.Equal(MessageStatus.Streaming, new ThreadMessage("m", "assistant") { IsStreaming = true }.Status);
        var executing = new ThreadMessage("m", "assistant");
        executing.PutToolCall(new ToolCall("call1", "Bash", "m") { Status = ToolCallStatus.Executing });
        Assert.Equal(MessageStatus.Executing, executing.Status);
        var complete = new ThreadMessage("m", "assistant");
        complete.PutToolCall(new ToolCall("call1", "Bash", "m") { Status = ToolCallStatus.Completed });
        Assert.Equal(MessageStatus.Complete, complete.Status);
        Assert.Equal(MessageStatus.Complete, new ThreadMessage("m", "assistant").Status);
    }

    [Fact]
    public void ActiveTools_AreTheRunningCalls()
    {
        var projection = new ThreadProjection().Project(TurnStarted("t1"), ToolStart("call1", "Bash").In("t1"));

        var tool = Assert.Single(projection.ActiveTools);
        Assert.Equal("call1", tool.CallId);
        Assert.True(tool.IsActive);
    }

    [Fact]
    public void ToolActiveState_AndCompletedDuration()
    {
        Assert.True(new ToolCall("c", "Bash", "m") { Status = ToolCallStatus.Pending }.IsActive);
        Assert.True(new ToolCall("c", "Bash", "m") { Status = ToolCallStatus.Executing }.IsActive);
        Assert.False(new ToolCall("c", "Bash", "m") { Status = ToolCallStatus.Completed }.IsActive);
        Assert.False(new ToolCall("c", "Bash", "m") { Status = ToolCallStatus.Failed }.IsActive);
        Assert.Equal(TimeSpan.FromMilliseconds(2500),
            new ToolCall("c", "Bash", "m") { StartTime = T0, EndTime = T0.AddMilliseconds(2500) }.Duration);
        Assert.Null(new ToolCall("c", "Bash", "m") { StartTime = T0 }.Duration);
    }

    [Fact]
    public void PendingRequests_HaveStableKinds()
    {
        var projection = new ThreadProjection().Project(
            Permission("p1", "Bash"),
            Question("c1", new AgentQuestion("q1", "Which tenant?")),
            new ClientTools.ClientToolInvokeRequestEvent("t1", "pickFile", "call2", new Dictionary<string, object?>(), AgentInvocationMode.Synchronous));

        Assert.Equal([RuntimeRequestKind.Permission, RuntimeRequestKind.Question, RuntimeRequestKind.ClientTool],
            projection.PendingRequests.Select(request => request.Kind));
        var permission = Assert.IsType<PermissionRuntimeRequest>(projection.PendingRequests[0]);
        Assert.Equal("p1", permission.Id);
        Assert.Equal("p1", permission.Request.RequestId);
        Assert.Equal(ThreadActivityStatus.Requesting, projection.Activity.Status);
        Assert.Equal(3, projection.Activity.PendingRequestCount);
        Assert.Empty(new ThreadProjection().PendingRequests);
    }

    [Fact]
    public void TimelineAndWorkGroups_HideCompletedWorkOnRequest()
    {
        var projection = new ThreadProjection().Project(TurnStarted("t1"), TurnFinished("t1"));

        Assert.Equal(["turn:t1"], projection.GetWorkGroups().Select(work => work.Id));
        Assert.Equal(["timeline:turn:t1"], projection.GetTimeline().Select(item => item.Id));
        var hidden = new ThreadTimelineOptions { CompletedWork = CompletedWorkDisplay.Hidden };
        Assert.Empty(projection.GetWorkGroups(hidden));
        Assert.Empty(projection.GetTimeline(hidden));
    }

    [Fact]
    public void ActiveWork_Executions_Tools_AndRequests_AreBusy()
    {
        Assert.False(new ThreadProjection().IsBusy());
        Assert.True(new ThreadProjection().Project(TurnStarted("t1")).IsBusy());
        Assert.True(new ThreadProjection().Project(ExecutionStarted("run1")).IsBusy());
        Assert.True(new ThreadProjection().Project(ToolStart("call1", "Bash")).IsBusy());
        Assert.True(new ThreadProjection().Project(new CustomReviewRequestEvent("t1", "custom", "?")).IsBusy());
    }

    [Fact]
    public void TextSubmission_IsAllowedWhileBusy()
    {
        Assert.True(new ThreadProjection().CanSend);
        Assert.True(new ThreadProjection().Project(TurnStarted("t1")).CanSend);
        Assert.True(new ThreadProjection().Project(ExecutionStarted("run1")).CanSend);
        Assert.False(new ThreadProjection().Project(new CustomDomainErrorEvent("boom")).CanSend);
    }

    [Fact]
    public void TextSubmissionState_ExplainsWhy()
    {
        Assert.Equal(new TextSubmissionState(true, null), new ThreadProjection().TextSubmission);
        Assert.Equal(new TextSubmissionState(false, TextSubmissionBlockedReason.Error),
            new ThreadProjection().Project(new CustomDomainErrorEvent("boom")).TextSubmission);
        Assert.Equal(new TextSubmissionState(true, null), new ThreadProjection().Project(TurnStarted("t1")).TextSubmission);
        Assert.Equal(new TextSubmissionState(false, TextSubmissionBlockedReason.RuntimeRequest),
            new ThreadProjection().Project(new CustomReviewRequestEvent("r1", "custom", "?")).TextSubmission);
    }

    [Fact]
    public void Errors_AreListedExecutionWorkToolThenThread()
    {
        var projection = new ThreadProjection().Project(
            ExecutionStarted("run1"),
            TurnStarted("t1"),
            ToolStart("call1", "Bash").In("t1"),
            ToolResult("call1", "tool failed", isError: true).In("t1"),
            TurnError("t1", "work failed").In("t1"),
            ExecutionFinished("run1", ThreadExecutionOutcome.Failed, "model failed"),
            new CustomDomainErrorEvent("turn failed"));

        Assert.Equal(
            [(ThreadErrorKind.Execution, "model failed"), (ThreadErrorKind.Work, "work failed"), (ThreadErrorKind.Tool, "tool failed"),
                (ThreadErrorKind.Thread, "turn failed")],
            projection.Errors.Select(error => (error.Kind, error.Message)));
        var latest = new ThreadProjection().Project(new CustomDomainErrorEvent("turn failed")).GetLatestError()!;
        Assert.Equal(ThreadErrorKind.Thread, latest.Kind);
        Assert.Equal("turn failed", latest.Message);
        Assert.Empty(new ThreadProjection().Errors);
    }
}
