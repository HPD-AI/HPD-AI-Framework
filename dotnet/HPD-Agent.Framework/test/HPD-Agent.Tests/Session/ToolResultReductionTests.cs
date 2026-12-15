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
}
