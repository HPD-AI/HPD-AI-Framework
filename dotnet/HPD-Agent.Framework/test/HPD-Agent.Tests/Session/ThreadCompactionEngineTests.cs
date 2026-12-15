using FluentAssertions;
using HPD.Events.Core;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;
using Xunit;

namespace HPD.Agent.Tests.Session;

public sealed class ThreadCompactionEngineTests
{
    [Fact]
    public async Task Prepare_DoesNotMutateThreadBeforeCommit()
    {
        var thread = CreateThread(4);
        var original = thread.Messages.Select(static message => message.MessageId).ToArray();
        var engine = new ThreadCompactionEngine();

        var prepared = await engine.PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead());

        prepared.Should().NotBeNull();
        thread.Messages.Select(static message => message.MessageId).Should().Equal(original);
    }

    [Fact]
    public async Task CurrentHead_WithNoPreservation_SelectsEntireHistory()
    {
        var thread = CreateThread(4);
        var engine = new ThreadCompactionEngine();

        var prepared = await engine.PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead());

        prepared!.CompactedMessageIds.Should().Equal("message-0", "message-1", "message-2", "message-3");
        prepared.ResultingMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task PreservePreviousTurns_KeepsConfiguredSemanticTail()
    {
        var thread = CreateThread(6);
        var engine = new ThreadCompactionEngine();
        var specification = RemoveAtHead() with
        {
            Preservation = new PreservePreviousTurns(2)
        };

        var prepared = await engine.PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            specification);

        prepared!.CompactedMessageIds.Should().Equal("message-0", "message-1");
        prepared.PreservedMessageIds.Should().Equal("message-2", "message-3", "message-4", "message-5");
        prepared.ResultingMessages.Select(static message => message.MessageId)
            .Should().Equal("message-2", "message-3", "message-4", "message-5");
    }

    [Fact]
    public async Task CompactAtMessage_UsesContainingTurnAsExclusiveCutPoint()
    {
        var thread = CreateThread(5);
        var engine = new ThreadCompactionEngine();
        var specification = RemoveAtHead() with
        {
            Point = new CompactAtMessage("message-3")
        };

        var prepared = await engine.PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            specification);

        prepared!.CompactedMessageIds.Should().Equal("message-0", "message-1");
        prepared.AfterPointMessageIds.Should().Equal("message-2", "message-3", "message-4");
    }

    [Fact]
    public async Task SoftCommit_AppliesPreparedProjection()
    {
        var thread = CreateThread(4);
        var engine = new ThreadCompactionEngine();
        var context = new ThreadCompactionContext(thread, thread.Messages, null, null);
        var specification = RemoveAtHead() with
        {
            Preservation = new PreservePreviousTurns(1)
        };
        var prepared = await engine.PrepareAsync(context, specification);

        var result = await engine.CommitAsync(context, prepared!);

        result.CommittedCheckpoint.Should().BeSameAs(prepared!.Checkpoint);
        thread.Messages.Select(static message => message.MessageId).Should().Equal("message-2", "message-3");
    }

    [Fact]
    public async Task Execute_SoftCommitsCompleteLifecycleAroundCheckpoint()
    {
        var thread = CreateThread(4);
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var key = new ThreadKey(thread.SessionId, thread.Id);
        await store.AppendThreadEventsAsync(key, ThreadJournalEncoder.Encode(thread, thread.Messages));
        var context = new ThreadCompactionContext(
            thread,
            thread.Messages,
            new AgentEventPublisher(store, new EventCoordinator()),
            null);

        var result = await new ThreadCompactionEngine().ExecuteAsync(
            context,
            RemoveAtHead(),
            "agent",
            2,
            CompactionOrigin.Automatic,
            CompactionContinuation.Continue);

        result.TerminalEvent.Status.Should().Be(CompactionStatus.Completed);
        result.TerminalEvent.OriginalMessageCount.Should().Be(4);
        result.TerminalEvent.Summarizer.Should().BeNull();
        var replay = new List<AgentEvent>();
        await foreach (var batch in store.ReadThreadEventsAsync(
            key,
            new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            replay.AddRange(batch.Events);
        replay.OfType<CompactionEvent>().Select(static evt => evt.Status)
            .Should().Equal(CompactionStatus.Started, CompactionStatus.Completed);
        replay.Should().ContainSingle(evt => evt is ThreadHistoryCompactionCheckpointEvent);
    }

    [Fact]
    public async Task SummarizingCompaction_UsesAnIsolatedTextOnlyModelRequest()
    {
        var thread = new Thread("session", "thread");
        thread.Messages.Add(new ChatMessage(ChatRole.System, "You are the coding agent."));
        thread.Messages.Add(new ChatMessage(ChatRole.User, "Inspect the workspace."));
        thread.Messages.Add(new ChatMessage(
            ChatRole.Assistant,
            [new TextContent("Reading the workspace file"),
             new FunctionCallContent("call-1", "ReadFile", new Dictionary<string, object?> { ["path"] = "workspace.cs" })]));
        thread.Messages.Add(new ChatMessage(
            ChatRole.Tool,
            [new FunctionResultContent("call-1", "file contents"), new ErrorContent("partial read failed")]));
        thread.Messages.Add(new ChatMessage(
            ChatRole.Assistant,
            [new TestInputRequestContent("input-1")]));
        thread.Messages.Add(new ChatMessage(
            ChatRole.User,
            [new TestInputResponseContent("input-1")]));
        thread.Messages.Add(new ChatMessage(ChatRole.Assistant, "The workspace uses .NET."));
        foreach (var (message, index) in thread.Messages.Select((message, index) => (message, index)))
            message.MessageId = $"message-{index}";
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "Continuation handoff"));

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client),
            SummarizeAtHead());

        prepared.Should().NotBeNull();
        client.Options.Should().NotBeNull();
        client.Options!.ToolMode.Should().Be(ChatToolMode.None);
        client.Options.Tools.Should().BeEmpty();
        client.Messages.Should().HaveCount(2);
        client.Messages[1].Text.Should().Contain("Inspect the workspace.")
            .And.Contain("The workspace uses .NET.").And.Contain("ReadFile")
            .And.Contain("file contents").And.Contain("partial read failed")
            .And.Contain("Reading the workspace file").And.Contain("workspace.cs")
            .And.NotContain("You are the coding agent.");
        client.Messages[0].Role.Should().Be(ChatRole.System);
        client.Messages.SelectMany(static message => message.Contents)
            .Should().NotContain(content =>
                content.GetType() == typeof(FunctionCallContent) ||
                content.GetType() == typeof(FunctionResultContent) ||
                content.GetType() == typeof(TestInputRequestContent) ||
                content.GetType() == typeof(TestInputResponseContent));
        // The system instruction is not compacted and stays ahead of the handoff.
        prepared!.ResultingMessages.Select(static m => m.Text).Should().Equal("You are the coding agent.", "Continuation handoff");
        prepared.CompactedMessageIds.Should().NotContain("message-0");
    }

    [Fact]
    public async Task SummarizingCompaction_IncorporatesAPreviousHandoff()
    {
        var thread = new Thread("session", "thread");
        thread.Messages.Add(new ChatMessage(ChatRole.Assistant, "Earlier continuation handoff")
        {
            MessageId = "summary-1",
            AdditionalProperties = new() { [CompactionEvidence.PriorSummaryKey] = true }
        });
        thread.Messages.Add(new ChatMessage(ChatRole.User, "Continue the implementation")
        {
            MessageId = "message-1"
        });
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "Updated continuation handoff"));

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client),
            SummarizeAtHead());

        client.Messages[1].Text.Should().Contain("[prior-summary]").And.Contain("Earlier continuation handoff")
            .And.Contain("Continue the implementation");
        client.Messages[0].Role.Should().Be(ChatRole.System);
        prepared!.ResultingMessages.Should().ContainSingle().Which.Text.Should().Be("Updated continuation handoff");
    }

    [Fact]
    public void Evidence_CanOmitToolCategoriesWithoutDroppingMixedText()
    {
        ChatMessage[] messages = [new(ChatRole.Assistant,
            [new TextContent("Observed state"), new FunctionCallContent("id", "secret-call"),
             new FunctionResultContent("id", "secret-result"), new ErrorContent("secret-error")])];
        var evidence = CompactionEvidence.Serialize(messages, new()
        {
            IncludeToolCalls = false, IncludeToolResults = false, IncludeErrors = false,
            MaxContentCharacters = 256, MaxEvidenceCharacters = 1024
        });
        evidence.Should().Contain("Observed state").And.Contain("tool call omitted by configuration")
            .And.Contain("tool result omitted by configuration").And.Contain("error omitted by configuration")
            .And.NotContain("secret-");
        messages[0].Contents.Should().HaveCount(4);
    }

    [Theory]
    [InlineData(255, 1024)]
    [InlineData(256, 1023)]
    public void Evidence_RejectsInvalidLimits(int part, int total)
    {
        var act = () => CompactionEvidence.Serialize([], new()
            { MaxContentCharacters = part, MaxEvidenceCharacters = total });
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Evidence_BoundsMixedPartsAndRetainsLatestCorrection()
    {
        var messages = Enumerable.Range(0, 100).Select(i => new ChatMessage(ChatRole.Assistant,
            [new TextContent(new string('x', 8000)),
             new FunctionResultContent($"call-{i}", new string('y', 8000))])).ToList();
        messages.Add(new ChatMessage(ChatRole.User, "Correction: only inspect; do not implement."));
        var evidence = CompactionEvidence.Serialize(messages);
        evidence.Length.Should().BeLessThanOrEqualTo(CompactionEvidence.EvidenceLimit);
        evidence.Should().Contain("truncated").And.Contain("earlier evidence omitted")
            .And.Contain("Correction: only inspect; do not implement.").And.Contain("tool result");
    }

    [Fact]
    public async Task SummarizingCompaction_PropagatesCancellationToTheClient()
    {
        var thread = CreateThread(2);
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "unused"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var action = async () => await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client),
            SummarizeAtHead(),
            cancellation.Token);

        await action.Should().ThrowAsync<OperationCanceledException>();
        client.CancellationToken.Should().Be(cancellation.Token);
        thread.Messages.Should().HaveCount(2);
    }

    [Fact]
    public async Task SummarizingCompaction_RejectsAStructuredToolRequest()
    {
        var thread = CreateThread(2);
        var client = new CapturingChatClient(new ChatMessage(
            ChatRole.Assistant,
            [new FunctionCallContent("call-1", "ReadFile", new Dictionary<string, object?>())]));

        var action = async () => await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client),
            SummarizeAtHead());

        await action.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*tool request instead of a continuation handoff*");
        thread.Messages.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(CompactionOrigin.Explicit, "error")]
    [InlineData(CompactionOrigin.Automatic, "error")]
    [InlineData(CompactionOrigin.Fork, "error")]
    [InlineData(CompactionOrigin.Explicit, "length")]
    [InlineData(CompactionOrigin.Automatic, "content_filter")]
    [InlineData(CompactionOrigin.Fork, "incomplete")]
    [InlineData(CompactionOrigin.Explicit, "tool")]
    [InlineData(CompactionOrigin.Automatic, "empty")]
    [InlineData(CompactionOrigin.Fork, "reasoning")]
    public async Task InvalidSummary_DoesNotCommitHistoryOrCheckpoint(CompactionOrigin origin, string outcome)
    {
        var thread = CreateThread(4);
        var originals = thread.Messages.ToArray();
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var key = new ThreadKey(thread.SessionId, thread.Id);
        await store.AppendThreadEventsAsync(key, ThreadJournalEncoder.Encode(thread, thread.Messages));
        var message = new ChatMessage(ChatRole.Assistant, "Partial handoff");
        if (outcome == "error") message.Contents.Add(new ErrorContent("refused") { ErrorCode = "Refusal" });
        if (outcome == "tool") message.Contents.Add(new FunctionCallContent("call", "ReadFile"));
        if (outcome is "empty" or "reasoning") message.Contents.Clear();
        if (outcome == "reasoning") message.Contents.Add(new TextReasoningContent("Thinking only"));
        var client = new CapturingChatClient(message)
        {
            FinishReason = outcome is "length" or "content_filter" or "incomplete" ? new ChatFinishReason(outcome) : null
        };
        var context = new ThreadCompactionContext(thread, thread.Messages,
            new AgentEventPublisher(store, new EventCoordinator()), client);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await new ThreadCompactionEngine().ExecuteAsync(
            context, SummarizeAtHead(), "agent", 0, origin, CompactionContinuation.Continue));

        Assert.Equal(originals, thread.Messages);
        var replay = new List<AgentEvent>();
        await foreach (var batch in store.ReadThreadEventsAsync(key, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            replay.AddRange(batch.Events);
        Assert.Empty(replay.OfType<ThreadHistoryCompactionCheckpointEvent>());
        Assert.Equal(CompactionStatus.Failed, replay.OfType<CompactionEvent>().Last().Status);
        var projected = await store.ProjectThreadAsync(thread.SessionId, thread.Id, ThreadProjectionPurpose.ThreadHistory);
        Assert.Equal(originals.Select(m => m.MessageId), projected!.Messages.Select(m => m.MessageId));
    }

    [Theory]
    [InlineData(CompactionOrigin.Explicit)]
    [InlineData(CompactionOrigin.Automatic)]
    [InlineData(CompactionOrigin.Fork)]
    public async Task CompletedSummary_CommitsForEveryOrigin(CompactionOrigin origin)
    {
        var thread = CreateThread(4);
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "Completed handoff"))
        { FinishReason = ChatFinishReason.Stop, ModelId = "reported-model" };
        var result = await new ThreadCompactionEngine().ExecuteAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client,
                SummarizerIdentity: HPD.Agent.Providers.ProviderClientExecutionIdentity.CreateSafe(
                    "provider", "backend", HPD.Agent.Providers.ProviderClientFamily.Chat, "selected-model", "chat", "usage")), SummarizeAtHead(),
            "agent", 0, origin, CompactionContinuation.Continue);
        Assert.Equal(CompactionStatus.Completed, result.TerminalEvent.Status);
        Assert.Equal("Completed handoff", Assert.Single(thread.Messages).Text);
        Assert.Equal(4, result.TerminalEvent.OriginalMessageCount);
        Assert.Equal("selected-model", result.TerminalEvent.Summarizer!.Model);
        Assert.Equal("reported-model", result.TerminalEvent.Summarizer.ResponseModel);
        Assert.Equal("provider", result.TerminalEvent.Summarizer.Provider);
        Assert.Equal("backend", result.TerminalEvent.Summarizer.Backend);
        Assert.Equal(result.TerminalEvent.Summarizer, result.Compaction!.Checkpoint.Summarizer);
    }

    [Fact]
    public async Task PreparedCheckpoint_RoundTripsProvenancePolicyAndPriorSummaryMarker()
    {
        var thread = CreateThread(2);
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "Verified handoff"))
            { ModelId = "reported-model" };
        var specification = SummarizeAtHead() with
        {
            Strategy = new SummarizingCompaction
            {
                Evidence = new() { IncludeToolResults = false, MaxContentCharacters = 512 }
            }
        };
        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client,
                SummarizerIdentity: HPD.Agent.Providers.ProviderClientExecutionIdentity.CreateSafe(
                    "provider", "backend", HPD.Agent.Providers.ProviderClientFamily.Chat, "selected-model", "chat", "usage")),
            specification);
        var codec = TestEventApplication.Codec;
        var restored = (ThreadHistoryCompactionCheckpointEvent)codec.DeserializeEvent(codec.Serialize(prepared!.Checkpoint));
        restored.Summarizer.Should().Be(prepared.Checkpoint.Summarizer);
        restored.Strategy.Evidence.Should().Be(((SummarizingCompaction)specification.Strategy).Evidence);
        var evidence = CompactionEvidence.Serialize(restored.ReplacementMessages);
        evidence.Should().Contain("[prior-summary]").And.Contain("Verified handoff");
        // Fork encoding must retain the same marker through ordinary message events.
        var encoded = ThreadJournalEncoder.Encode(thread, restored.ReplacementMessages, [restored])
            .Select(evt => codec.DeserializeEvent(codec.Serialize(evt))).ToArray();
        var projected = ThreadProjector.Project(thread.SessionId, thread.Id, encoded, ThreadProjectionPurpose.ThreadHistory);
        CompactionEvidence.Serialize(projected.Messages).Should().Contain("[prior-summary]");
    }

    [Fact]
    public async Task CancellationAfterClientReturns_DoesNotCommit()
    {
        var thread = CreateThread(4);
        var original = thread.Messages.ToArray();
        using var cancellation = new CancellationTokenSource();
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "too late"))
        { BeforeReturn = cancellation.Cancel };
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var key = new ThreadKey(thread.SessionId, thread.Id);
        await store.AppendThreadEventsAsync(key, ThreadJournalEncoder.Encode(thread, thread.Messages));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await new ThreadCompactionEngine().ExecuteAsync(
            new ThreadCompactionContext(thread, thread.Messages, new AgentEventPublisher(store, new EventCoordinator()), client),
            SummarizeAtHead(), "agent", 0, CompactionOrigin.Explicit,
            CompactionContinuation.Continue, cancellation.Token));
        Assert.Equal(original, thread.Messages);
        var replay = new List<AgentEvent>();
        await foreach (var batch in store.ReadThreadEventsAsync(key, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            replay.AddRange(batch.Events);
        Assert.Empty(replay.OfType<ThreadHistoryCompactionCheckpointEvent>());
    }

    // 038 defect 4: messages with no turn id are keyed per message, but the boundary check compares raw ids.
    [Fact]
    public async Task PreservePreviousTurns_WithoutTurnIds_StillStopsAtTheCount()
    {
        var thread = CreateThread(6);
        foreach (var message in thread.Messages)
            message.AdditionalProperties = null;

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead() with { Preservation = new PreservePreviousTurns(2) });

        // 038 Groups: without turn ids a turn runs from one user message to the next, so 2 turns are 4 messages.
        prepared!.CompactedMessageIds.Should().Equal("message-0", "message-1");
        prepared.PreservedMessageIds.Should().HaveCount(4);
    }

    // 038 defect 9: evidence is collected newest first, so a small budget drops the prior summary.
    [Fact]
    public void Evidence_UnderABudget_KeepsThePriorSummary()
    {
        var summary = new ChatMessage(ChatRole.Assistant, "PRIOR-SUMMARY-MARKER")
        {
            MessageId = "summary",
            AdditionalProperties = new AdditionalPropertiesDictionary { [CompactionEvidence.PriorSummaryKey] = true }
        };
        var messages = new List<ChatMessage> { summary };
        for (var i = 0; i < 30; i++)
            messages.Add(new ChatMessage(ChatRole.User, new string('x', 400)) { MessageId = $"m{i}" });

        var evidence = CompactionEvidence.Serialize(
            messages,
            new CompactionEvidenceOptions { MaxEvidenceCharacters = 2_000 });

        evidence.Should().Contain("PRIOR-SUMMARY-MARKER");
    }

    // 038 defect 11: some backends require the system message first.
    [Fact]
    public async Task SummarizerRequest_PutsTheSystemMessageFirst()
    {
        var thread = CreateThread(4);
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "handoff"))
        {
            FinishReason = ChatFinishReason.Stop
        };

        await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client),
            SummarizeAtHead());

        client.Messages[0].Role.Should().Be(ChatRole.System);
    }

    // 038 defect 10 and Placement: summary, carried users, preserved, after point; the request ends on user material.
    [Fact]
    public async Task UserMessagePreservation_PlacesSummaryBeforeCarriedUsers()
    {
        var thread = CreateThread(4);
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "handoff"))
        {
            FinishReason = ChatFinishReason.Stop
        };

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client),
            SummarizeAtHead() with { Preservation = new PreservePreviousUserMessages(new PreviousItemCountLimit(1)) });

        prepared!.ResultingMessages.Select(static m => m.Role).Should().Equal(ChatRole.Assistant, ChatRole.User);
        prepared.ResultingMessages[1].Text.Should().Be("message 2");
    }

    // The journal must replay to the same history the thread holds, carried copies included.
    [Fact]
    public async Task UserMessagePreservation_ReplaysToTheCommittedHistory()
    {
        var thread = CreateThread(4);
        var original = thread.Messages.ToArray();
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "handoff"))
        {
            FinishReason = ChatFinishReason.Stop
        };
        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client),
            SummarizeAtHead() with { Preservation = new PreservePreviousUserMessages(new PreviousItemCountLimit(1)) });
        var events = ThreadJournalEncoder.Encode(thread, original).ToList();
        events.Add(prepared!.Checkpoint);

        var replay = ThreadProjector.Project("session", "thread", events, ThreadProjectionPurpose.ModelContext);

        replay.Messages.Select(static m => m.MessageId).Should().Equal(prepared.ResultingMessages.Select(static m => m.MessageId));
    }

    // A system message is not compactable, but it must not vanish when the result replaces the history.
    [Fact]
    public async Task SystemMessages_SurviveCompactionInPlace()
    {
        var thread = CreateThread(4);
        var system = new ChatMessage(ChatRole.System, "be brief") { MessageId = "system-0" };
        thread.Messages.Insert(0, system);

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead() with { Preservation = new PreservePreviousTurns(1) });

        prepared!.ResultingMessages.Select(static m => m.MessageId)
            .Should().Equal("system-0", "message-2", "message-3");
        prepared.CompactedMessageIds.Should().NotContain("system-0");

        await new ThreadCompactionEngine().CommitAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null), prepared);
        thread.Messages.Select(static m => m.MessageId).Should().Equal("system-0", "message-2", "message-3");
    }

    // The loop list handed to the engine is provider-bound (projected, plus uncommitted run messages).
    // Committing must apply the checkpoint to the thread's own history, not adopt that list.
    [Fact]
    public async Task Commit_DoesNotAdoptTheProviderBoundProjectionAsThreadHistory()
    {
        var thread = CreateThread(4);
        var projected = thread.Messages
            .Select(static m => new ChatMessage(m.Role, "PROJECTED " + m.Text)
            {
                MessageId = m.MessageId, CreatedAt = m.CreatedAt, AdditionalProperties = m.AdditionalProperties
            })
            // A user message would start a new turn under 038 Groups; the run-only message continues turn-1.
            .Append(new ChatMessage(ChatRole.Assistant, "uncommitted") { MessageId = "run-only", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-1" } })
            .ToList();
        var context = new ThreadCompactionContext(thread, projected, null, null);
        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            context, RemoveAtHead() with { Preservation = new PreservePreviousTurns(1) });

        await new ThreadCompactionEngine().CommitAsync(context, prepared!);

        thread.Messages.Select(static m => m.MessageId).Should().Equal("message-2", "message-3");
        thread.Messages.Select(static m => m.Text).Should().NotContain(text => text.StartsWith("PROJECTED"));
    }

    // 038 'Not re-running': automatic compaction never re-summarizes a lone prior summary and writes one Skipped.
    [Fact]
    public async Task Automatic_WithOnlyAPriorSummaryEligible_SkipsOnceWithoutCallingTheSummarizer()
    {
        var thread = new Thread("session", "thread");
        thread.Messages.Add(new ChatMessage(ChatRole.Assistant, "earlier handoff")
        {
            MessageId = "summary",
            AdditionalProperties = new AdditionalPropertiesDictionary { [CompactionEvidence.PriorSummaryKey] = true }
        });
        thread.Messages.Add(new ChatMessage(ChatRole.User, "recent") { MessageId = "recent" });
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var key = new ThreadKey(thread.SessionId, thread.Id);
        await store.AppendThreadEventsAsync(key, ThreadJournalEncoder.Encode(thread, thread.Messages));
        var publisher = new AgentEventPublisher(store, new EventCoordinator());
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "must not be requested"))
        {
            FinishReason = ChatFinishReason.Stop
        };
        var engine = new ThreadCompactionEngine();
        var specification = SummarizeAtHead() with { Preservation = new PreservePreviousTurns(1) };

        for (var iteration = 0; iteration < 3; iteration++)
        {
            var result = await engine.ExecuteAsync(
                new ThreadCompactionContext(thread, thread.Messages, publisher, client),
                specification, "agent", iteration, CompactionOrigin.Automatic, CompactionContinuation.Continue);
            result.TerminalEvent.Status.Should().Be(CompactionStatus.Skipped);
            result.Compaction.Should().BeNull();
        }

        client.Messages.Should().BeEmpty("the summarizer was never called");
        var replay = new List<AgentEvent>();
        await foreach (var batch in store.ReadThreadEventsAsync(key, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            replay.AddRange(batch.Events);
        replay.OfType<CompactionEvent>().Select(static evt => evt.Status).Should().Equal(CompactionStatus.Skipped);
    }

    // Explicit compaction is a request, so it still runs when only a prior summary is selectable.
    [Fact]
    public async Task Explicit_WithOnlyAPriorSummaryEligible_StillSummarizes()
    {
        var thread = new Thread("session", "thread");
        thread.Messages.Add(new ChatMessage(ChatRole.Assistant, "earlier handoff")
        {
            MessageId = "summary",
            AdditionalProperties = new AdditionalPropertiesDictionary { [CompactionEvidence.PriorSummaryKey] = true }
        });
        var client = new CapturingChatClient(new ChatMessage(ChatRole.Assistant, "new handoff"))
        {
            FinishReason = ChatFinishReason.Stop
        };

        var result = await new ThreadCompactionEngine().ExecuteAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client),
            SummarizeAtHead(), "agent", 0, CompactionOrigin.Explicit, CompactionContinuation.Continue);

        result.TerminalEvent.Status.Should().Be(CompactionStatus.Completed);
    }

    // 038 defect 6: one long agent turn is one "turn", so PreservePreviousTurns(1) used to keep all of it.
    [Fact]
    public async Task PreservePreviousTurns_CompactsOlderToolGroupsOfASingleLongTurn()
    {
        var thread = new Thread("session", "thread");
        thread.Messages.Add(new ChatMessage(ChatRole.User, "do the long task") { MessageId = "user", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-1" } });
        for (var i = 0; i < 200; i++)
        {
            thread.Messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call-{i}", "Tool", new Dictionary<string, object?>())])
            { MessageId = $"call-msg-{i}", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-1" } });
            thread.Messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"call-{i}", "result")])
            { MessageId = $"result-msg-{i}", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-1" } });
        }

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead() with { Preservation = new PreservePreviousTurns(1) });

        prepared.Should().NotBeNull("the older tool groups of the in-progress turn are compactable");
        prepared!.CompactedMessageIds.Should().HaveCount(196 * 2);
        prepared.CompactedMessageIds.Should().NotContain("user");
        prepared.CompactedMessageIds.Should().NotContain("call-msg-196").And.NotContain("result-msg-199");
        prepared.ResultingMessages.Select(static m => m.MessageId).Should().Equal(
            new[] { "user" }.Concat(Enumerable.Range(196, 4).SelectMany(i => new[] { $"call-msg-{i}", $"result-msg-{i}" })));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(0)]
    public async Task InProgressTurn_KeepsTheConfiguredNumberOfNewestToolGroups(int recent)
    {
        var thread = new Thread("session", "thread");
        thread.Messages.Add(new ChatMessage(ChatRole.User, "do the long task") { MessageId = "user", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-1" } });
        for (var i = 0; i < 20; i++)
        {
            thread.Messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"call-{i}", "Tool", new Dictionary<string, object?>())])
            { MessageId = $"call-msg-{i}", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-1" } });
            thread.Messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"call-{i}", "result")])
            { MessageId = $"result-msg-{i}", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-1" } });
        }

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead() with { Preservation = new PreservePreviousTurns(1, recent) });

        prepared.Should().NotBeNull();
        prepared!.CompactedMessageIds.Should().HaveCount((20 - recent) * 2);
        prepared.CompactedMessageIds.Should().NotContain("user");
        prepared.ResultingMessages.Select(static m => m.MessageId).Should().Equal(
            new[] { "user" }.Concat(Enumerable.Range(20 - recent, recent).SelectMany(i => new[] { $"call-msg-{i}", $"result-msg-{i}" })));
    }

    [Fact]
    public async Task NegativeRecentToolCallGroups_IsRejected()
    {
        var thread = CreateThread(2);

        var act = async () => await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead() with { Preservation = new PreservePreviousTurns(1, -1) });

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task InProgressTurn_WithFewToolGroups_StaysWhole_AndEarlierTurnsAreCompacted()
    {
        var thread = CreateThread(2);
        thread.Messages.Add(new ChatMessage(ChatRole.User, "go") { MessageId = "u2", AdditionalProperties = new() { ["hpd.messageTurnId"] = "turn-9" } });
        thread.Messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c", "Tool", new Dictionary<string, object?>())]) { MessageId = "c-msg" });
        thread.Messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", "r")]) { MessageId = "r-msg" });

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead() with { Preservation = new PreservePreviousTurns(1) });

        prepared!.CompactedMessageIds.Should().Equal("message-0", "message-1");
        prepared.PreservedMessageIds.Should().Equal("u2", "c-msg", "r-msg");
    }

    [Fact]
    public async Task CompletedLongTurn_IsProtectedWhole()
    {
        var thread = new Thread("session", "thread");
        thread.Messages.Add(new ChatMessage(ChatRole.User, "task") { MessageId = "user" });
        for (var i = 0; i < 10; i++)
        {
            thread.Messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"c{i}", "Tool", new Dictionary<string, object?>())]) { MessageId = $"c-msg-{i}" });
            thread.Messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{i}", "r")]) { MessageId = $"r-msg-{i}" });
        }
        thread.Messages.Add(new ChatMessage(ChatRole.Assistant, "finished") { MessageId = "final" });

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead() with { Preservation = new PreservePreviousTurns(1) });

        prepared.Should().BeNull("the only turn is complete and protected");
    }

    [Fact]
    public async Task InFlightToolGroup_IsNeverSelected()
    {
        var thread = CreateThread(2);
        thread.Messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("pending", "Tool", new Dictionary<string, object?>())]) { MessageId = "pending-msg" });

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead());

        prepared!.CompactedMessageIds.Should().Equal("message-0", "message-1");
        prepared.PreservedMessageIds.Should().Equal("pending-msg");
        prepared.ResultingMessages.Select(static m => m.MessageId).Should().Equal("pending-msg");
    }

    [Fact]
    public async Task ToolGroups_AreSelectedAtomically_WhenResultsAreNotAdjacent()
    {
        var thread = new Thread("session", "thread");
        thread.Messages.Add(new ChatMessage(ChatRole.User, "q") { MessageId = "u" });
        thread.Messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("a", "Tool", new Dictionary<string, object?>()), new FunctionCallContent("b", "Tool", new Dictionary<string, object?>())]) { MessageId = "calls" });
        thread.Messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("b", "r")]) { MessageId = "rb" });
        thread.Messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("a", "r")]) { MessageId = "ra" });
        thread.Messages.Add(new ChatMessage(ChatRole.Assistant, "done") { MessageId = "done" });

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null),
            RemoveAtHead());

        prepared!.CompactedMessageIds.Should().Equal("u", "calls", "rb", "ra", "done");
    }

    private static CompactionSpecification RemoveAtHead() => new()
    {
        Point = new CompactAtCurrentHead(),
        Strategy = new RemovalCompaction()
    };

    private static CompactionSpecification SummarizeAtHead() => new()
    {
        Point = new CompactAtCurrentHead(),
        Strategy = new SummarizingCompaction()
    };

    private static Thread CreateThread(int messageCount)
    {
        var thread = new Thread("session", "thread");
        for (var i = 0; i < messageCount; i++)
        {
            thread.Messages.Add(new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"message {i}")
            {
                MessageId = $"message-{i}",
                CreatedAt = DateTimeOffset.UtcNow,
                AdditionalProperties = new AdditionalPropertiesDictionary
                {
                    ["hpd.messageTurnId"] = $"turn-{i / 2}"
                }
            });
        }
        return thread;
    }

    private sealed class CapturingChatClient(ChatMessage response) : IChatClient
    {
        public Action? BeforeReturn { get; init; }
        public ChatFinishReason? FinishReason { get; init; }
        public string? ModelId { get; init; }
        public IReadOnlyList<ChatMessage> Messages { get; private set; } = [];
        public ChatOptions? Options { get; private set; }
        public CancellationToken CancellationToken { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Messages = messages.ToArray();
            Options = options;
            CancellationToken = cancellationToken;
            cancellationToken.ThrowIfCancellationRequested();
            BeforeReturn?.Invoke();
            return Task.FromResult(new ChatResponse(response) { FinishReason = FinishReason, ModelId = ModelId });
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class TestInputRequestContent(string requestId) : InputRequestContent(requestId);
    private sealed class TestInputResponseContent(string requestId) : InputResponseContent(requestId);
}
