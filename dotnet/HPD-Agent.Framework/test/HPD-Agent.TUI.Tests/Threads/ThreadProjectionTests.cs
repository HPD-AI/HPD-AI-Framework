using HPD.Agent.Hosting.Data;
using HPD.Agent.TUI.Threads;
using Microsoft.Extensions.AI;
using static HPD.Agent.TUI.Tests.Threads.Ev;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>Ported from typescript/hpd-agent-headless-ui/__tests__/thread-projection.test.ts.</summary>
public sealed class ThreadProjectionTests
{
    [Fact]
    public void SubAgentInvocationLifecycle_IsProjected()
    {
        var projection = new ThreadProjection().Project(
            SubAgentStarted("inv-1", "call-1", "reviewer-agent", "session-1", "child-1", "Reviewer").WithTime(At(0)),
            new SubAgentInvocationCompletedEvent("inv-1", "Looks good").WithTime(At(1)));

        var invocation = Assert.Single(projection.SubAgentInvocations);
        Assert.Equal("inv-1", invocation.InvocationId);
        Assert.Equal("call-1", invocation.ParentToolCallId);
        Assert.Equal("reviewer-agent", invocation.ChildAgentId);
        Assert.Equal(new ThreadKey("session-1", "child-1"), invocation.ChildThread);
        Assert.Equal("Reviewer", invocation.RoleName);
        Assert.Equal(AgentInvocationMode.Synchronous, invocation.Mode);
        Assert.Equal(SubAgentInvocationStatus.Completed, invocation.Status);
        Assert.Equal("Looks good", invocation.Summary);
        Assert.Equal(At(0), invocation.StartedAt);
        Assert.Equal(At(1), invocation.CompletedAt);
    }

    [Fact]
    public void TurnUsage_GoesToContextUsageAndTheWorkGroup()
    {
        var projection = new ThreadProjection().Project(
            TurnStarted("turn-1"),
            TurnFinished("turn-1", Usage(Tokens(900, 100, 1000, 250, 40))));

        var usage = projection.ContextUsage!;
        Assert.Equal("turn-1", usage.TurnId);
        Assert.Equal(900, usage.Usage.InputTokenCount);
        Assert.Equal(100, usage.Usage.OutputTokenCount);
        Assert.Equal(1000, usage.Usage.TotalTokenCount);
        Assert.Equal(250, usage.Usage.CachedInputTokenCount);
        Assert.Equal(40, usage.Usage.ReasoningTokenCount);
        Assert.Equal(1000, projection.WorkGroups[0].Usage!.TotalTokenCount);
    }

    [Fact]
    public void PerCallUsage_Accumulates_AndTheTurnTotalReconciles()
    {
        var projection = new ThreadProjection().Project(
            TurnStarted("turn-1"),
            AgentTurnFinished("turn-1", 0, Tokens(100, 20, cached: 40, reasoning: 5)),
            AgentTurnFinished("turn-1", 1, Tokens(200, 30, cached: 80, reasoning: 10)));

        var usage = projection.ContextUsage!.Usage;
        Assert.Equal(300, usage.InputTokenCount);
        Assert.Equal(50, usage.OutputTokenCount);
        Assert.Equal(120, usage.CachedInputTokenCount);
        Assert.Equal(15, usage.ReasoningTokenCount);

        projection.Project(TurnFinished("turn-1", Usage(Tokens(300, 50, 350, 120, 15))));

        Assert.Equal(350, projection.ContextUsage!.Usage.TotalTokenCount);
        Assert.Equal(350, projection.WorkGroups[0].Usage!.TotalTokenCount);
    }

    [Fact]
    public void Rehydrate_TakesTheSamePathAsLive()
    {
        var quote = new AdditionalPropertiesDictionary { ["quote"] = "quoted context" };
        AgentEvent[] events =
        [
            Start("m1", "user", properties: quote),
            Content("m1", "user", new TextContent("hello")),
            End("m1"),
            Start("m2"),
            Content("m2", "assistant", new TextReasoningContent("thinking")),
            Content("m2", "assistant", new TextContent("hi there")),
            End("m2")
        ];

        var replayed = new ThreadProjection();
        replayed.Rehydrate(Snapshot(events));
        var live = new ThreadProjection().Project(events);

        Assert.Equal(Describe(live.Transcript), Describe(replayed.Transcript));
        Assert.Equal(2, replayed.Transcript.Count);
        Assert.Equal("hello", replayed.Transcript[0].Text);
        Assert.Equal("quoted context", replayed.Transcript[0].AdditionalProperties!["quote"]);
        Assert.Equal("hi there", replayed.Transcript[1].Text);
        Assert.Equal("thinking", replayed.Transcript[1].Reasoning);
        Assert.Equal([ThreadTimelineItemKind.Message, ThreadTimelineItemKind.Message], replayed.Kinds());
        Assert.False(replayed.Activity.IsStreaming);
        Assert.True(replayed.CanSend);
    }

    [Fact]
    public void TextDeltasOutsideATurn_FormATranscriptMessage()
    {
        var projection = new ThreadProjection().Project(Start("a1"), Delta("a1", "hel"), Delta("a1", "lo"), End("a1"));

        Assert.Equal("hello", projection.Transcript[0].Text);
        Assert.False(projection.Transcript[0].IsStreaming);
        Assert.False(projection.Activity.IsStreaming);
    }

    [Fact]
    public void HiddenMessages_AreNotShown_LiveOrRehydrated()
    {
        AgentEvent[] events =
        [
            Start("bg1", "system", AgentMessageSource.BackgroundNotification, AgentMessageVisibility.Hidden),
            Delta("bg1", "<background-task-notifications />"),
            End("bg1")
        ];
        var live = new ThreadProjection().Project(events);
        var hydrated = new ThreadProjection();
        hydrated.Rehydrate(Snapshot(events));

        foreach (var projection in new[] { live, hydrated })
        {
            Assert.Empty(projection.Transcript);
            Assert.Empty(projection.Timeline);
            Assert.Empty(projection.WorkGroups);
            Assert.False(projection.Activity.IsStreaming);
        }
    }

    [Fact]
    public void MessagePolicy_IsKept()
    {
        var projection = new ThreadProjection().Project(Start("u1", "user"), Delta("u1", "hello"));

        var message = Assert.Single(projection.Transcript);
        Assert.Equal("u1", message.Id);
        Assert.Equal(AgentMessageSource.UserInput, message.Source);
        Assert.Equal(AgentMessageVisibility.Transcript, message.Visibility);
        Assert.Equal("hello", message.Text);
    }

    [Fact]
    public void DurableUserMessage_IsProjectedOnRehydrate()
    {
        var projection = new ThreadProjection();
        projection.Rehydrate(new ThreadSnapshot
        {
            Events = [User("user-1", "reload this message").Seq(1).Execution("run-1")],
            ObservedCursor = new ThreadJournalCursor(1)
        });

        var message = Assert.Single(projection.Transcript);
        Assert.Equal("user-1", message.Id);
        Assert.Equal("user", message.Role);
        Assert.Equal("reload this message", message.Text);
        Assert.Equal(MessagePlacement.Transcript, message.Placement);
        Assert.Equal(AgentMessageSource.UserInput, message.Source);
        Assert.Equal(AgentMessageVisibility.Transcript, message.Visibility);
        Assert.Equal(AgentMessagePersistence.ThreadHistory, message.Persistence);
        Assert.False(message.IsStreaming);
        Assert.Equal(["message:user-1"], projection.Ids());
    }

    [Fact]
    public void RehydratedUserMessage_GoesBeforeTheWorkOfItsTurn()
    {
        // The journal records the turn start before the user message that the turn answers.
        AgentEvent[] events =
        [
            ExecutionStarted("run1"),
            TurnStarted("turn1"),
            User("user-1", "list the files"),
            ToolStart("tool1", "Content", "a0").In("turn1"),
            ToolResult("tool1", "contents").In("turn1"),
            .. Message("a1", "assistant", "done", "turn1"),
            TurnFinished("turn1")
        ];
        var projection = new ThreadProjection();
        projection.Rehydrate(Snapshot(events));

        Assert.Equal(["message:user-1", "timeline:turn:turn1", "message:a1"], projection.Ids());
    }

    [Fact]
    public void UserInputAfterTheTurnWorked_StaysAfterThatWork()
    {
        var projection = new ThreadProjection();
        projection.Rehydrate(Snapshot(
            TurnStarted("turn1"),
            ToolStart("tool1", "Content", "a0").In("turn1"),
            User("steer-1", "only markdown files")));

        Assert.Equal(["timeline:turn:turn1", "message:steer-1"], projection.Ids());
    }

    [Fact]
    public void OptimisticUserRow_IsReplacedByTheDurableUserMessage()
    {
        var projection = new ThreadProjection();
        projection.AddOptimisticUserMessage("client-1", [new TextContent("send this once")]);
        projection.Project(User("durable-user-1", "send this once").Seq(2));

        var message = Assert.Single(projection.Transcript);
        Assert.Equal("durable-user-1", message.Id);
        Assert.Equal("send this once", message.Text);
        Assert.Equal("client-1", message.ClientInputId);
        Assert.Equal(MessagePlacement.Transcript, message.Placement);
        Assert.Single(projection.Timeline);
    }

    [Fact]
    public void OptimisticUserRow_IsReconciledByClientInputId()
    {
        var projection = new ThreadProjection();
        projection.AddOptimisticUserMessage("client-1", [new TextContent("what tools do you have")]);
        projection.Project(Start("m-user-1", "user", clientInputId: "client-1"), Delta("m-user-1", "what tools do you have"), End("m-user-1"));

        var message = Assert.Single(projection.Transcript);
        Assert.Equal("m-user-1", message.Id);
        Assert.Equal("what tools do you have", message.Text);
        Assert.Equal(MessagePlacement.Transcript, message.Placement);
        Assert.Equal("client-1", message.ClientInputId);
        Assert.False(message.IsStreaming);
        var item = Assert.IsType<ThreadMessageItem>(Assert.Single(projection.Timeline));
        Assert.Equal("message:m-user-1", item.Id);
        Assert.Equal("m-user-1", item.Message.Id);
    }

    [Fact]
    public void LiveUserInputDuringATurn_StaysInTheTranscript()
    {
        var projection = new ThreadProjection().Project(
            [ExecutionStarted("run1"), TurnStarted("turn1"), .. Message("u1", "user", "list files", "turn1")]);

        var user = Assert.Single(projection.Transcript);
        Assert.Equal("u1", user.Id);
        Assert.Equal(MessagePlacement.Transcript, user.Placement);
        Assert.Equal("turn1", user.TurnId);
        Assert.Empty(projection.WorkGroups[0].Parts);
        Assert.Equal([ThreadTimelineItemKind.Message, ThreadTimelineItemKind.Work], projection.Kinds());

        projection.Project([.. Message("a1", "assistant", "Here are the files.", "turn1"), TurnFinished("turn1")]);

        Assert.Equal(["list files", "Here are the files."], projection.Transcript.Select(message => message.Text));
        Assert.Equal([ThreadTimelineItemKind.Message, ThreadTimelineItemKind.Work, ThreadTimelineItemKind.Message], projection.Kinds());
    }

    [Fact]
    public void DurableContentLive_DoesNotDuplicateText()
    {
        var projection = new ThreadProjection().Project(
            Start("m1", authorName: "Agent"),
            Content("m1", "assistant", new TextContent("hello")),
            Content("m1", "assistant", new TextContent("hello")),
            End("m1"));

        var message = Assert.Single(projection.Transcript);
        Assert.Equal("m1", message.Id);
        Assert.Equal("Agent", message.AuthorName);
        Assert.Equal("hello", message.Text);
        Assert.False(message.IsStreaming);
    }

    [Fact]
    public void Turn_GoesToWork_KeepsCompletedTools_AndPromotesTheFinalText()
    {
        AgentEvent[] events =
        [
            ExecutionStarted("run1"),
            TurnStarted("turn1"),
            ReasoningStart("r1").In("turn1"),
            ReasoningDelta("r1", "thinking").In("turn1"),
            ReasoningEnd("r1").In("turn1"),
            Start("a1").In("turn1"),
            Delta("a1", "done").In("turn1"),
            ToolStart("tool1", "ReadFile").In("turn1"),
            ToolArgs("tool1", """{"path":"README.md"}""").In("turn1"),
            ToolResult("tool1", "contents").In("turn1")
        ];
        var projection = new ThreadProjection().Project(events);

        var work = Assert.Single(projection.WorkGroups);
        Assert.Equal("turn1", work.TurnId);
        Assert.Equal("run1", work.ExecutionId);
        Assert.Equal(ThreadWorkStatus.Working, work.Status);
        Assert.Equal([ThreadWorkPartKind.Reasoning, ThreadWorkPartKind.AssistantDraft, ThreadWorkPartKind.Tool], work.PartKinds());
        var tool = work.Parts.OfType<ThreadToolPart>().Single().Tool;
        Assert.Equal("tool1", tool.CallId);
        Assert.Equal(ToolCallStatus.Completed, tool.Status);
        Assert.Equal("contents", tool.ResultText);
        Assert.Equal("turn1", tool.TurnId);
        Assert.Equal("run1", tool.ExecutionId);
        Assert.Empty(projection.ActiveTools);
        Assert.Empty(projection.Transcript);

        AgentEvent[] completion = [End("a1").In("turn1"), TurnFinished("turn1")];
        projection.Project(completion);

        Assert.Equal(ThreadWorkStatus.Worked, work.Status);
        Assert.False(work.OpenByDefault);
        Assert.Equal("a1", work.FinalMessageId);
        var final = Assert.Single(projection.Transcript);
        Assert.Equal("a1", final.Id);
        Assert.Equal("done", final.Text);
        Assert.Equal(MessagePlacement.Final, final.Placement);
        Assert.Equal("turn1", final.TurnId);
        Assert.Equal("run1", final.ExecutionId);
        Assert.Equal([ThreadTimelineItemKind.Work, ThreadTimelineItemKind.Message], projection.Kinds());

        var rehydrated = new ThreadProjection();
        rehydrated.Rehydrate(Snapshot([.. events, .. completion]));

        Assert.Equal(projection.Ids(), rehydrated.Ids());
        Assert.Equal(Describe(projection.WorkGroups), Describe(rehydrated.WorkGroups));
        Assert.Equal(Describe(projection.Transcript), Describe(rehydrated.Transcript));
    }

    [Fact]
    public void ReasoningAndAnswerSharingAMessageId_KeepReasoningInWork()
    {
        AgentEvent[] events =
        [
            ExecutionStarted("run1"),
            TurnStarted("turn1"),
            ReasoningStart("shared-message").In("turn1"),
            ReasoningDelta("shared-message", "private chain of thought").In("turn1"),
            ReasoningEnd("shared-message").In("turn1"),
            .. Message("shared-message", "assistant", "public answer", "turn1"),
            TurnFinished("turn1")
        ];
        var live = new ThreadProjection().Project(events);
        var hydrated = new ThreadProjection();
        hydrated.Rehydrate(Snapshot(events));

        foreach (var projection in new[] { live, hydrated })
        {
            Assert.Equal([ThreadTimelineItemKind.Work, ThreadTimelineItemKind.Message], projection.Kinds());
            var work = projection.WorkGroups[0];
            Assert.Equal("Agent", work.Label);
            Assert.Equal(ThreadWorkStatus.Worked, work.Status);
            Assert.Equal([ThreadWorkPartKind.Reasoning, ThreadWorkPartKind.AssistantDraft], work.PartKinds());
            Assert.Equal("private chain of thought", ((ThreadReasoningPart)work.Parts[0]).Text);
            Assert.Equal("public answer", ((ThreadAssistantDraftPart)work.Parts[1]).Message.Text);
            var final = Assert.Single(projection.Transcript);
            Assert.Equal("shared-message", final.Id);
            Assert.Equal("public answer", final.Text);
            Assert.Equal(MessagePlacement.Final, final.Placement);
            Assert.Null(final.Reasoning);
        }
        Assert.Equal(live.Ids(), hydrated.Ids());
    }

    [Fact]
    public void ManyToolCalls_KeepTheirOrder_ThroughCompletionAndTheTurnsEnd()
    {
        var projection = new ThreadProjection().Project(ExecutionStarted("run1"), TurnStarted("turn1"), Start("a1").In("turn1"));
        for (var index = 1; index <= 5; index++)
        {
            projection.Project(
                ToolStart($"tool-{index}", "EditFile").In("turn1"),
                ToolArgs($"tool-{index}", $$"""{"index":{{index}}}""").In("turn1"));
        }
        string[] ids = ["tool-1", "tool-2", "tool-3", "tool-4", "tool-5"];

        Assert.Equal(ids, ToolIds(projection.WorkGroups[0]));
        Assert.Equal(ids, projection.ActiveTools.Select(tool => tool.CallId));

        for (var index = 5; index >= 1; index--)
            projection.Project(ToolResult($"tool-{index}", $"result {index}").In("turn1"));

        Assert.Equal(ids, ToolIds(projection.WorkGroups[0]));
        Assert.All(Tools(projection.WorkGroups[0]), tool => Assert.Equal(ToolCallStatus.Completed, tool.Status));
        Assert.Empty(projection.ActiveTools);

        projection.Project(Delta("a1", "Finished edits").In("turn1"), End("a1").In("turn1"), TurnFinished("turn1"));

        Assert.False(projection.WorkGroups[0].OpenByDefault);
        Assert.Equal(ThreadWorkStatus.Worked, projection.WorkGroups[0].Status);
        Assert.Equal(ids, ToolIds(projection.WorkGroups[0]));
        Assert.Equal([ThreadTimelineItemKind.Work, ThreadTimelineItemKind.Message], projection.Kinds());
    }

    [Fact]
    public void PermissionRequest_IsPendingUntilAnswered()
    {
        var projection = new ThreadProjection().Project(Permission("p1", "Bash"));

        var request = Assert.IsType<PermissionRuntimeRequest>(Assert.Single(projection.PendingRequests));
        Assert.Equal("p1", request.Id);
        Assert.Equal(RuntimeRequestKind.Permission, request.Kind);
        Assert.Equal("p1", request.Request.RequestId);

        projection.Project(PermissionAnswer("p1"));

        Assert.Empty(projection.PendingRequests);
        // Deviation from TypeScript: the answered request stays in the timeline, settled.
        var item = Assert.IsType<ThreadRequestItem>(Assert.Single(projection.Timeline));
        Assert.Equal(RuntimeRequestStatus.Answered, item.Request.Status);
    }

    [Fact]
    public void RestoredPendingRequest_EndsWithItsTerminalFact()
    {
        var projection = new ThreadProjection();
        projection.Rehydrate(new ThreadSnapshot
        {
            ObservedCursor = new ThreadJournalCursor(4),
            PendingRequests = [new PendingAgentRequestDto(Permission("p1", "Bash").Execution("run-1"), T0, new ThreadKey("s1", "main"))]
        });

        var restored = Assert.Single(projection.PendingRequests);
        Assert.True(restored.IsRestored);
        Assert.Equal(new ThreadKey("s1", "main"), restored.Thread);

        projection.Project(new AgentRequestTerminatedEvent("p1", "permissions", AgentRequestTerminalKind.Abandoned, "Execution ended.", At(60))
            .Execution("run-1"));

        Assert.Empty(projection.PendingRequests);
        Assert.Equal(RuntimeRequestStatus.Terminated, restored.Status);
        Assert.Equal("Execution ended.", restored.Termination!.Reason);
    }

    [Fact]
    public void CustomRequests_UseTheGenericRequestModel()
    {
        var projection = new ThreadProjection().Project(
            new TargetedCustomRequestEvent("custom-1", "custom-source"),
            new CustomReviewRequestEvent("custom-2", "custom-source", "Approve this custom operation?"));

        var first = Assert.IsType<CustomRuntimeRequest>(projection.PendingRequests[0]);
        Assert.Equal("custom-1", first.Id);
        Assert.Equal(RuntimeRequestKind.Custom, first.Kind);
        Assert.Equal("custom-source", first.SourceName);
        Assert.IsType<TargetedCustomRequestEvent>(first.Event);
        Assert.Equal(HPD.Events.ResponsePolicy.TargetedResponder, first.ResponsePolicy);
        Assert.Equal("reviewers", first.Target!.ResponderGroup);
        Assert.Equal(HPD.Events.RequestVisibility.EligibleRespondersOnly, first.Visibility);

        var second = Assert.IsType<CustomRuntimeRequest>(projection.PendingRequests[1]);
        Assert.Equal("custom-2", second.Id);
        Assert.Equal(HPD.Events.ResponsePolicy.FirstValidResponseWins, second.ResponsePolicy);
        Assert.Equal(HPD.Events.RequestVisibility.AllObservers, second.Visibility);
        Assert.Equal("Approve this custom operation?", Assert.IsType<CustomReviewRequestEvent>(second.Event).Prompt);
    }

    [Fact]
    public void ExecutionLifecycle_IsTracked()
    {
        var thread = new ThreadKey("s1", "main");
        var projection = new ThreadProjection().Project(ExecutionStarted("run1").From(thread));

        Assert.Equal(ThreadExecutionViewStatus.Active, projection.Execution!.Status);
        Assert.True(projection.Activity.IsStreaming);

        projection.Project(ExecutionFinished("run1").From(thread));

        Assert.Equal(ThreadExecutionViewStatus.Succeeded, projection.Execution!.Status);
        Assert.False(projection.Activity.IsStreaming);
    }

    [Fact]
    public void AnyErrorEvent_IsTheThreadError()
    {
        var projection = new ThreadProjection().Project(new CustomDomainErrorEvent("custom failure"));

        Assert.Equal("custom failure", projection.Error);
        Assert.False(projection.CanSend);
    }

    [Fact]
    public void RehydratedInterruptedExecution_IsNotStreaming()
    {
        var projection = new ThreadProjection();
        projection.Rehydrate(new ThreadSnapshot { Executions = [ExecutionDto("run1", "interrupted")] });

        Assert.Equal(ThreadExecutionViewStatus.Interrupted, projection.Execution!.Status);
        Assert.False(projection.Activity.IsStreaming);
        Assert.True(projection.CanSend);
    }

    [Fact]
    public void CancelledExecution_AllowsANewMessage()
    {
        var projection = new ThreadProjection().Project(ExecutionStarted("run1"), ExecutionFinished("run1", ThreadExecutionOutcome.Cancelled));

        Assert.Equal(ThreadExecutionViewStatus.Cancelled, projection.Execution!.Status);
        Assert.Equal(ThreadActivityStatus.Cancelled, projection.Activity.Status);
        Assert.True(projection.CanSend);
    }

    [Fact]
    public void RehydratedActiveExecution_KeepsItsBackgroundOperations()
    {
        var operation = new ThreadExecutionOperationDto("op1", null, "Long task", "Provider", "InProgress", "Observed", "Background",
            "Status, Read, Stop", "handle1", 1, T0, At(1), At(2), null, null, null, null, null, null);
        var projection = new ThreadProjection();
        projection.Rehydrate(new ThreadSnapshot { ActiveExecution = ExecutionDto("run1", "active", [operation]) });

        Assert.Equal(ThreadExecutionViewStatus.Active, projection.Execution!.Status);
        var restored = Assert.Single(projection.Execution.Operations!);
        Assert.Equal("handle1", restored.ControlHandleId);
        Assert.Equal("InProgress", restored.ProviderStatus);
        Assert.True(projection.Activity.IsStreaming);
    }

    [Fact]
    public void FailedToolResult_IsAnError_AndStaysOneAfterItsEnd()
    {
        var projection = new ThreadProjection().Project(
            TurnStarted("turn1"),
            ToolStart("ok", "add").In("turn1"),
            ToolStart("bad", "divide").In("turn1"),
            ToolResult("ok", "3").In("turn1"),
            ToolResult("bad", "Error invoking function 'divide': Cannot divide by zero.", isError: true).In("turn1"),
            ToolEnd("bad", "divide").In("turn1"));

        var work = projection.WorkGroups[0];
        Assert.Equal([ToolCallStatus.Completed, ToolCallStatus.Failed], Tools(work).Select(tool => tool.Status));
        Assert.Equal("Error invoking function 'divide': Cannot divide by zero.", Tools(work).Single(tool => tool.CallId == "bad").Error);
    }

    internal static ThreadExecutionDto ExecutionDto(string id, string status, IReadOnlyList<ThreadExecutionOperationDto>? operations = null)
        => new(id, "agent", "s1", "main", status, T0, null, null, operations ?? [], []);

    internal static IEnumerable<ToolCall> Tools(ThreadWorkGroup work) => work.Parts.OfType<ThreadToolPart>().Select(part => part.Tool);

    internal static string[] ToolIds(ThreadWorkGroup work) => Tools(work).Select(tool => tool.CallId).ToArray();

    internal static string Describe(IEnumerable<ThreadMessage> messages)
        => string.Join("\n", messages.Select(message =>
            $"{message.Id}|{message.Role}|{message.Text}|{message.Reasoning}|{message.Placement}|{message.IsStreaming}|" +
            $"{message.TurnId}|{message.ExecutionId}|{message.ClientInputId}|" +
            string.Join(",", message.ToolCalls.Select(tool => tool.CallId + ":" + tool.Status))));

    internal static string Describe(IEnumerable<ThreadWorkGroup> groups)
        => string.Join("\n", groups.Select(work =>
            $"{work.Id}|{work.Status}|{work.Label}|{work.FinalMessageId}|{work.OpenByDefault}|{work.Error}|" +
            string.Join(",", work.Parts.Select(part => part switch
            {
                ThreadReasoningPart reasoning => $"reasoning:{reasoning.Text}:{reasoning.IsStreaming}",
                ThreadAssistantDraftPart draft => $"draft:{draft.Message.Id}:{draft.Message.Text}",
                ThreadToolPart tool => $"tool:{tool.Tool.CallId}:{tool.Tool.Status}:{tool.Tool.ResultText}",
                _ => part.Id
            }))));
}

internal sealed record TargetedCustomRequestEvent(string RequestId, string SourceName) : AgentEvent, IAgentRequestEvent
{
    HPD.Events.ResponsePolicy HPD.Events.IRequestEvent.ResponsePolicy => HPD.Events.ResponsePolicy.TargetedResponder;

    HPD.Events.ResponderTarget? HPD.Events.IRequestEvent.Target => new() { ResponderGroup = "reviewers" };

    HPD.Events.RequestVisibility HPD.Events.IRequestEvent.Visibility => HPD.Events.RequestVisibility.EligibleRespondersOnly;
}

internal sealed record CustomReviewRequestEvent(string RequestId, string SourceName, string Prompt) : AgentEvent, IAgentRequestEvent;

internal sealed record CustomDomainErrorEvent(string ErrorMessage) : AgentEvent, IErrorEvent
{
    public Exception? Exception => null;
}
