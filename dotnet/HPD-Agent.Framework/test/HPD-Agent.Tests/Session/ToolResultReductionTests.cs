using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Session;

public sealed class ToolResultReductionTests
{
    private static readonly string Big = string.Join(' ', Enumerable.Range(0, 2000).Select(i => $"line{i}"));

    private static ChatMessage User(string id, string turn = "t") =>
        new(ChatRole.User, id) { MessageId = id, AdditionalProperties = new() { ["hpd.messageTurnId"] = turn } };
    private static ChatMessage Call(string id, string callId, string tool = "ReadFile") =>
        new(ChatRole.Assistant, [new FunctionCallContent(callId, tool, new Dictionary<string, object?> { ["p"] = "x" })]) { MessageId = id };
    private static ChatMessage Result(string id, string callId, string text) =>
        new(ChatRole.Tool, [new FunctionResultContent(callId, text)]) { MessageId = id };

    /// <summary>User, then n call/result pairs c0..c(n-1); even pairs are large, odd pairs small.</summary>
    private static List<ChatMessage> History(int pairs)
    {
        var list = new List<ChatMessage> { User("u") };
        for (var i = 0; i < pairs; i++)
        {
            list.Add(Call($"call-{i}", $"c{i}", $"Tool{i}"));
            list.Add(Result($"res-{i}", $"c{i}", i % 2 == 0 ? Big : "ok"));
        }
        return list;
    }

    private static string ResultText(ChatMessage m) => m.Contents.OfType<FunctionResultContent>().Single().Result!.ToString()!;

    [Fact]
    public void ReducesOnlyOldLargeResults()
    {
        var history = History(10);
        var outcome = ToolResultReducer.Reduce(history, new ToolResultReduction { RecentToolCallGroups = 4 });

        // Groups 0..5 are older than the newest four; of those, only even indexes are large (0, 2, 4).
        outcome.ReducedResults.Should().Be(3);
        var byId = outcome.Messages.ToDictionary(static m => m.MessageId!);
        foreach (var i in new[] { 0, 2, 4 })
            ResultText(byId[$"res-{i}"]).Should().StartWith(ToolResultReducer.StubPrefix);
        ResultText(byId["res-6"]).Should().Be(Big);   // recent, large: untouched
        ResultText(byId["res-8"]).Should().Be(Big);
        ResultText(byId["res-1"]).Should().Be("ok");  // old, small: untouched
        outcome.Messages.Where(m => m.AdditionalProperties?.ContainsKey(ToolResultReducer.ReducedKey) == true)
            .Select(static m => m.MessageId).Should().Equal("res-0", "res-2", "res-4");
    }

    [Fact]
    public void StubKeepsPairingNameCallIdSizeAndHash()
    {
        var outcome = ToolResultReducer.Reduce(History(6), new ToolResultReduction { RecentToolCallGroups = 1 });

        outcome.Messages.Select(static m => m.MessageId).Should().Equal(History(6).Select(static m => m.MessageId));
        var stub = outcome.Messages.First(static m => m.MessageId == "res-2");
        var content = stub.Contents.OfType<FunctionResultContent>().Single();
        content.CallId.Should().Be("c2");
        var text = (string)content.Result!;
        text.Should().Contain("tool=Tool2").And.Contain("callId=c2").And.Contain("sha256=").And.Contain("tokens").And.Contain("line0");
        // The originating call is untouched and still pairs by CallId.
        outcome.Messages.First(static m => m.MessageId == "call-2").Contents.OfType<FunctionCallContent>().Single().CallId.Should().Be("c2");
        CompactionGroupIndex.Build(outcome.Messages).Groups.Where(static g => g.Kind == CompactionGroupKind.ToolCall)
            .Should().OnlyContain(static g => g.Selectable);
    }

    [Fact]
    public void SecondPassIsIdempotent()
    {
        var options = new ToolResultReduction { RecentToolCallGroups = 1 };
        var first = ToolResultReducer.Reduce(History(8), options);
        var second = ToolResultReducer.Reduce(first.Messages, options);

        first.Changed.Should().BeTrue();
        second.Changed.Should().BeFalse();
        second.Messages.Should().Equal(first.Messages);
    }

    [Fact]
    public void SavesTokensMeasuredByTheEstimator()
    {
        var history = History(8);
        var before = ChatRequestTokenEstimator.EstimateMessages(history);
        var outcome = ToolResultReducer.Reduce(history, new ToolResultReduction { RecentToolCallGroups = 1 });
        var after = ChatRequestTokenEstimator.EstimateMessages(outcome.Messages);

        outcome.TokensSaved.Should().BeGreaterThan(0);
        (before - after).Should().Be(outcome.TokensSaved);
    }

    [Fact]
    public void InFlightCallsAndOrphansAreNeverReduced()
    {
        var history = History(3);
        history.Insert(1, Call("inflight", "pending"));           // no result: in flight
        history.Add(Result("orphan", "ghost", Big));              // no call
        var outcome = ToolResultReducer.Reduce(history, new ToolResultReduction { RecentToolCallGroups = 0 });

        outcome.Messages.First(static m => m.MessageId == "orphan").Should().BeSameAs(history[^1]);
        outcome.Messages.First(static m => m.MessageId == "inflight").Should().BeSameAs(history[1]);
    }

    [Fact]
    public void CandidatesLimitReduction_SoTheProtectedTailIsUntouched()
    {
        var history = History(6);
        var candidates = history.Take(5).ToHashSet(ReferenceEqualityComparer.Instance as IEqualityComparer<ChatMessage>);
        var outcome = ToolResultReducer.Reduce(history, new ToolResultReduction { RecentToolCallGroups = 0 }, candidates);

        outcome.Originals.Select(static m => m.MessageId).Should().Equal("res-0");
    }

    [Theory]
    [InlineData(-1, 500)]
    [InlineData(4, 0)]
    public void InvalidOptionsAreRejected(int recent, int max)
    {
        var act = () => ToolResultReducer.Validate(new ToolResultReduction { RecentToolCallGroups = recent, MaxResultTokens = max });
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void DefaultsMatchProposal()
    {
        new ToolResultReduction().Should().Be(new ToolResultReduction { RecentToolCallGroups = 4, MaxResultTokens = 500 });
    }

    private static Thread ThreadOf(List<ChatMessage> messages)
    {
        var thread = new Thread("session", "thread");
        thread.Messages.AddRange(messages);
        return thread;
    }

    private static CompactionSpecification Spec() => new()
    {
        Point = new CompactAtCurrentHead(),
        ToolResults = new ToolResultReduction { RecentToolCallGroups = 2 },
        Strategy = new SummarizingCompaction()
    };

    [Fact]
    public async Task Engine_ReductionAloneReachingTarget_SkipsTheSummarizer_AndReplaysThroughTheJournal()
    {
        var history = History(8);
        var thread = ThreadOf(history);
        var original = thread.Messages.ToArray();
        var target = ChatRequestTokenEstimator.EstimateMessages(history) / 2;
        var client = new ThrowingClient();

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client) { TargetMessageTokens = target }, Spec());

        prepared.Should().NotBeNull();
        client.Calls.Should().Be(0);
        prepared!.ToolResultsReduced.Should().Be(3);
        prepared.ToolResultTokensSaved.Should().BeGreaterThan(0);
        prepared.ResultingMessages.Select(static m => m.MessageId).Should().Equal(history.Select(static m => m.MessageId));
        prepared.Checkpoint.Summarizer.Should().BeNull();

        var events = ThreadJournalEncoder.Encode(thread, original).ToList();
        events.Add(prepared.Checkpoint);
        var replay = ThreadProjector.Project("session", "thread", events, ThreadProjectionPurpose.ModelContext);
        replay.Messages.Select(static m => m.MessageId).Should().Equal(history.Select(static m => m.MessageId));
        ResultText(replay.Messages.First(static m => m.MessageId == "res-0")).Should().StartWith(ToolResultReducer.StubPrefix);
        ResultText(replay.Messages.First(static m => m.MessageId == "res-6")).Should().Be(Big);

        await new ThreadCompactionEngine().CommitAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client), prepared);
        thread.Messages.Select(static m => m.MessageId).Should().Equal(history.Select(static m => m.MessageId));
        ResultText(thread.Messages.First(static m => m.MessageId == "res-0")).Should().StartWith(ToolResultReducer.StubPrefix);
    }

    [Fact]
    public async Task Engine_AutomaticPlanTarget_ReductionAloneReachingItSkipsTheSummarizer()
    {
        var history = History(8);
        var thread = ThreadOf(history);
        var client = new ThrowingClient();
        var overhead = 500L; // instructions and tool schemas the message estimate does not include
        var full = ChatRequestTokenEstimator.EstimateMessages(history) + overhead;
        var plan = new CompactionAutomaticPlan
        {
            TargetTokens = full / 2,
            Measure = messages => new CompactionMeasurement(
                ChatRequestTokenEstimator.EstimateMessages(messages) + overhead, ContextUsageConfidence.Estimated)
        };

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client) { Automatic = plan }, Spec());

        prepared.Should().NotBeNull();
        client.Calls.Should().Be(0);
        prepared!.ToolResultsReduced.Should().BeGreaterThan(0);
        prepared.Checkpoint.Summarizer.Should().BeNull();
    }

    [Fact]
    public async Task Engine_AutomaticPlanTarget_ReductionBelowItStillSummarizes()
    {
        var history = History(8);
        var thread = ThreadOf(history);
        var client = new ThrowingClient { Reply = new ChatMessage(ChatRole.Assistant, "handoff") };
        var plan = new CompactionAutomaticPlan
        {
            TargetTokens = 1,
            Measure = messages => new CompactionMeasurement(
                ChatRequestTokenEstimator.EstimateMessages(messages), ContextUsageConfidence.Estimated)
        };

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client) { Automatic = plan }, Spec());

        client.Calls.Should().Be(1);
        prepared!.Checkpoint.Summarizer.Should().NotBeNull();
    }

    [Fact]
    public async Task Engine_ReductionBelowTarget_StillSummarizes_WithReducedEvidence()
    {
        var history = History(8);
        var thread = ThreadOf(history);
        var client = new ThrowingClient { Reply = new ChatMessage(ChatRole.Assistant, "handoff") };

        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client) { TargetMessageTokens = 1 }, Spec());

        client.Calls.Should().Be(1);
        prepared!.Checkpoint.Summarizer.Should().NotBeNull();
        var evidence = client.Messages[1].Text;
        evidence.Should().Contain("sha256=");
        evidence.Length.Should().BeLessThan(Big.Length * 3); // 3 old large results would be ~3x Big if unreduced
        history.Select(ResultsOrEmpty).Should().Contain(Big); // the originals are not mutated
    }

    private static string ResultsOrEmpty(ChatMessage m) =>
        m.Contents.OfType<FunctionResultContent>().Select(static r => r.Result as string).FirstOrDefault() ?? "";

    [Fact]
    public async Task Engine_WithoutSpecificationStage_BehavesAsBefore()
    {
        var thread = ThreadOf(History(4));
        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, null) { TargetMessageTokens = 1_000_000 },
            new CompactionSpecification { Point = new CompactAtCurrentHead(), Strategy = new RemovalCompaction() });

        prepared!.ToolResultsReduced.Should().Be(0);
        prepared.ResultingMessages.Should().BeEmpty();
    }

    private sealed class ThrowingClient : IChatClient
    {
        public ChatMessage? Reply { get; init; }
        public int Calls { get; private set; }
        public IReadOnlyList<ChatMessage> Messages { get; private set; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            Messages = messages.ToArray();
            if (Reply is null)
                throw new InvalidOperationException("The summarizer must not be called.");
            return Task.FromResult(new ChatResponse(Reply) { FinishReason = ChatFinishReason.Stop });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    // ---- Content references (proposal 012 offload) ----

    private static ContentReference Ref(string id, params string[] parts) => new()
    {
        ContentId = id,
        Version = "v1",
        Digest = "sha256:" + id,
        MediaType = "application/json",
        SizeBytes = 123456,
        Disposition = ContentDisposition.ModelRetrievable,
        Lifetime = ContentLifetime.Ephemeral,
        Sensitivity = ContentSensitivity.Internal,
        Source = new ContentSourceInfo { SessionId = "s", ThreadId = "t", CallId = "c0", FunctionName = "Run" },
        Parts = parts.Select(n => new ContentPartReference
        {
            Name = n, Digest = "d-" + n, MediaType = "text/plain", SizeBytes = 99, Sensitivity = ContentSensitivity.Internal
        }).ToList()
    };

    private static System.Text.Json.Nodes.JsonNode RefNode(ContentReference r) =>
        System.Text.Json.JsonSerializer.SerializeToNode(r, HPDJsonContext.Default.ContentReference)!;

    private static System.Text.Json.JsonElement Json(System.Text.Json.Nodes.JsonNode node) =>
        System.Text.Json.JsonSerializer.SerializeToElement(node, HPDJsonContext.Default.JsonNode);

    private static List<ChatMessage> HistoryWith(object? result)
    {
        var list = new List<ChatMessage> { User("u"), Call("call-0", "c0", "Run"),
            new(ChatRole.Tool, [new FunctionResultContent("c0", result)]) { MessageId = "res-0" } };
        for (var i = 1; i < 3; i++)
        {
            list.Add(Call($"call-{i}", $"c{i}"));
            list.Add(Result($"res-{i}", $"c{i}", "ok"));
        }
        return list;
    }

    private static ToolResultReductionOutcome ReduceOld(List<ChatMessage> h) =>
        ToolResultReducer.Reduce(h, new ToolResultReduction { RecentToolCallGroups = 2 });

    private static object? ResultOf(ToolResultReductionOutcome o) =>
        o.Messages.First(static m => m.MessageId == "res-0").Contents.OfType<FunctionResultContent>().Single().Result;

    private static System.Text.Json.Nodes.JsonObject WithBulk(System.Text.Json.Nodes.JsonNode reference) =>
        new() { ["log"] = Big, ["output"] = reference };

    [Fact]
    public void LiveReferenceInsideBulkResult_IsCarriedIntoTheStub()
    {
        var reference = Ref("cnt-1", "stdout", "stderr");
        var outcome = ReduceOld(HistoryWith(WithBulk(RefNode(reference))));

        outcome.ReducedResults.Should().Be(1);
        var text = (string)ResultOf(outcome)!;
        text.Should().StartWith(ToolResultReducer.StubPrefix)
            .And.Contain("contentId=cnt-1").And.Contain("version=v1").And.Contain("mediaType=application/json")
            .And.Contain("sizeBytes=123456").And.Contain("digest=sha256:cnt-1")
            .And.Contain("stdout (text/plain, 99 bytes, digest=d-stdout)").And.Contain("stderr (")
            .And.Contain("sensitivity=Internal").And.Contain("disposition=ModelRetrievable").And.Contain("Content tool");
        text.Should().Contain("line0");
    }

    [Fact]
    public void ArbitraryLiveObjectHoldingAReference_IsNotInspectedByReflection()
    {
        // Results reach the thread as text, JSON or AI content. A live object is not walked by reflection (AOT),
        // so it is reduced like any other large result and no reference list is built.
        var outcome = ReduceOld(HistoryWith(new Dictionary<string, object?> { ["log"] = Big, ["output"] = Ref("cnt-live", "stdout") }));
        outcome.ReducedResults.Should().Be(1);
        ((string)ResultOf(outcome)!).Should().NotContain("Content references");
    }

    [Fact]
    public void JsonReplayedResultWithReference_IsCarried()
    {
        var node = WithBulk(RefNode(Ref("cnt-2", "stdout")));
        foreach (var shape in new object[] { Json(node), node.DeepClone(), node.ToJsonString() })
        {
            var outcome = ReduceOld(HistoryWith(shape));
            outcome.ReducedResults.Should().Be(1, shape.GetType().Name);
            ((string)ResultOf(outcome)!).Should().Contain("contentId=cnt-2").And.Contain("digest=sha256:cnt-2").And.Contain("stdout (");
        }
    }

    [Fact]
    public void NestedReference_IsFoundAtAnyDepth()
    {
        var nested = new System.Text.Json.Nodes.JsonObject
        {
            ["log"] = Big,
            ["a"] = new System.Text.Json.Nodes.JsonObject { ["b"] = new System.Text.Json.Nodes.JsonArray(RefNode(Ref("deep-1", "p"))) }
        };
        var outcome = ReduceOld(HistoryWith(Json(nested)));
        ((string)ResultOf(outcome)!).Should().Contain("contentId=deep-1");
    }

    [Fact]
    public void MultipleReferences_AreAllCarried_AndTheExcerptDoesNotInlineThem()
    {
        var node = new System.Text.Json.Nodes.JsonObject
        {
            ["head"] = "first", ["one"] = RefNode(Ref("m-1", "x")), ["two"] = RefNode(Ref("m-2", "y")), ["log"] = Big
        };
        var text = (string)ResultOf(ReduceOld(HistoryWith(Json(node))))!;
        text.Should().Contain("contentId=m-1").And.Contain("contentId=m-2");
        text.Should().Contain("[content reference: contentId=m-1]");
        text.Split("digest=sha256:m-1").Length.Should().Be(2);   // detailed once, not repeated in the excerpt
    }

    [Fact]
    public void ReferenceOnlyResult_IsUntouched()
    {
        var big = Ref("only", Enumerable.Range(0, 200).Select(i => $"part{i}").ToArray());
        foreach (var shape in new object[] { big, Json(RefNode(big)), RefNode(big) })
        {
            var history = HistoryWith(shape);
            var outcome = ReduceOld(history);
            outcome.ReducedResults.Should().Be(0, shape.GetType().Name);
            outcome.Messages[2].Should().BeSameAs(history[2]);
        }
    }

    [Fact]
    public void StubLargerThanOriginal_KeepsTheOriginal_EvenWithAReference()
    {
        var small = new System.Text.Json.Nodes.JsonObject { ["output"] = RefNode(Ref("tiny")) };
        var history = HistoryWith(Json(small));
        var outcome = ToolResultReducer.Reduce(history, new ToolResultReduction { RecentToolCallGroups = 2, MaxResultTokens = 1 });
        outcome.ReducedResults.Should().Be(0);
        outcome.Messages[2].Should().BeSameAs(history[2]);
    }

    [Fact]
    public void ReductionWithReferences_IsIdempotent()
    {
        var first = ReduceOld(HistoryWith(Json(WithBulk(RefNode(Ref("idem", "stdout"))))));
        var second = ToolResultReducer.Reduce(first.Messages, new ToolResultReduction { RecentToolCallGroups = 2 });
        second.ReducedResults.Should().Be(0);
        second.Messages[2].Should().BeSameAs(first.Messages[2]);
        ((string)ResultOf(second)!).Should().Contain("contentId=idem");
    }

    [Fact]
    public async Task ReferenceSurvivesTheJournalRoundTrip()
    {
        var history = new List<ChatMessage> { User("u") };
        for (var i = 0; i < 6; i++)
        {
            history.Add(Call($"call-{i}", $"c{i}", "Run"));
            history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{i}", i == 0 ? Json(WithBulk(RefNode(Ref("journal", "stdout")))) : "ok")]) { MessageId = $"res-{i}" });
        }
        var thread = ThreadOf(history);
        var original = thread.Messages.ToArray();
        var prepared = await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, new ThrowingClient())
            { TargetMessageTokens = ChatRequestTokenEstimator.EstimateMessages(history) - 1 }, Spec());

        prepared.Should().NotBeNull();
        prepared!.ToolResultsReduced.Should().Be(1);
        var events = ThreadJournalEncoder.Encode(thread, original).ToList();
        events.Add(prepared.Checkpoint);
        var replay = ThreadProjector.Project("session", "thread", events, ThreadProjectionPurpose.ModelContext);
        var text = ResultText(replay.Messages.First(static m => m.MessageId == "res-0"));
        text.Should().StartWith(ToolResultReducer.StubPrefix).And.Contain("contentId=journal").And.Contain("stdout (");
    }

    [Fact]
    public void ReferenceStraddlingTheExcerptCut_IsNeverSplit()
    {
        var node = new System.Text.Json.Nodes.JsonObject
        {
            ["pad"] = new string('p', 700), ["output"] = RefNode(Ref("straddle", "stdout")), ["tail"] = Big
        };
        var text = (string)ResultOf(ReduceOld(HistoryWith(Json(node))))!;
        text.Should().Contain("contentId=straddle");
        var excerpt = text[text.IndexOf("Head excerpt:", StringComparison.Ordinal)..];
        excerpt.Should().NotContain("\"contentId\"").And.NotContain("\"digest\"");
    }

    [Fact]
    public void InternalOnlyReference_IsPreserved_WithoutClaimingRetrievability()
    {
        var node = new System.Text.Json.Nodes.JsonObject
        {
            ["log"] = Big,
            ["output"] = RefNode(Ref("secret") with { Disposition = ContentDisposition.InternalOnly, Sensitivity = ContentSensitivity.Restricted })
        };
        var text = (string)ResultOf(ReduceOld(HistoryWith(Json(node))))!;
        text.Should().Contain("contentId=secret").And.Contain("internalOnly").And.Contain("cannot retrieve").And.NotContain("Content tool");
    }
}
