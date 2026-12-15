using FluentAssertions;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Context;

/// <summary>Test counter: counts one token per character of message text, only for <see cref="Model"/>.</summary>
internal sealed class FakeTokenCounter(string model = "fake-model", Func<ChatRequestSnapshot, long?>? count = null, Exception? throws = null)
    : IChatRequestTokenCounter
{
    public List<ChatRequestSnapshot> Requests { get; } = [];
    public string CounterId => "fake-counter/v1";

    public ValueTask<RequestTokenCount?> CountAsync(ChatRequestSnapshot request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        if (throws is not null) throw throws;
        if (!string.Equals(request.ModelId, model, StringComparison.OrdinalIgnoreCase))
            return ValueTask.FromResult<RequestTokenCount?>(null);
        var value = count is not null
            ? count(request)
            : request.Messages.Sum(m => (long)m.Text.Length) + (request.Instructions?.Length ?? 0) + (request.Tools?.Count ?? 0);
        return ValueTask.FromResult<RequestTokenCount?>(value is { } v ? new RequestTokenCount(v) : null);
    }
}

public class ChatRequestTokenCounterTests
{
    private const string Provider = "test";
    private const string Model = "fake-model";

    private static ChatMessage Msg(string id, ChatRole role, string text) => new(role, text) { MessageId = id };

    private static AgentTurnFinishedEvent Anchor(IReadOnlyList<ChatMessage> sent) =>
        new("turn", 0, "attempt", "op", 1, ProviderClientFamily.Chat, ProviderOperationOutcome.Succeeded,
            new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 10 },
            Provider, Model, "resp", ProviderAttemptKind.Initial,
            ContextAnchor.Create(sent, null, null, Provider, Model))
        { ThreadSequenceNumber = 1 };

    private static ContextMeasurementRequest Req(IEnumerable<ChatMessage> m, string model = Model, string? instr = null,
        IReadOnlyList<AITool>? tools = null) => new(m.ToList(), Provider, model, instr, tools);

    private sealed class Passthrough(IChatClient inner) : DelegatingChatClient(inner);

    private sealed class CounterClient(IChatRequestTokenCounter counter) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(IChatRequestTokenCounter) ? counter : null;
        public void Dispose() { }
    }

    [Fact]
    public async Task Unanchored_CounterReturnsCount_IsCounted()
    {
        var counter = new FakeTokenCounter();
        var m = await ContextMeasurer.MeasureAsync(null, Req([Msg("a", ChatRole.User, "hello")], instr: "sys"), counter);
        m.Confidence.Should().Be(ContextUsageConfidence.Counted);
        m.EstimatedNextInputTokens.Should().Be(5 + 3);
        m.CounterId.Should().Be("fake-counter/v1");
        m.CounterDiagnostic.Should().BeNull();
    }

    [Fact]
    public async Task Unanchored_CounterReturnsNull_FallsBackToEstimated()
    {
        var counter = new FakeTokenCounter(count: _ => null);
        var m = await ContextMeasurer.MeasureAsync(null, Req([Msg("a", ChatRole.User, "hello")]), counter);
        m.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        m.CounterId.Should().BeNull();
        m.CounterDiagnostic.Should().Be("counter_declined");
        m.EstimatorVersion.Should().Be(ChatRequestTokenEstimator.FallbackVersion);
    }

    [Fact]
    public async Task WrongModel_CounterDeclines_FallsBack()
    {
        var counter = new FakeTokenCounter(model: "other");
        var m = await ContextMeasurer.MeasureAsync(null, Req([Msg("a", ChatRole.User, "hello")]), counter);
        m.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        counter.Requests.Single().ModelId.Should().Be(Model);
    }

    [Fact]
    public async Task CounterThrows_NeverFails_FallsBackWithDiagnostic()
    {
        var counter = new FakeTokenCounter(throws: new InvalidOperationException("boom"));
        var m = await ContextMeasurer.MeasureAsync(null, Req([Msg("a", ChatRole.User, "hello")]), counter);
        m.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        m.CounterDiagnostic.Should().Be("counter_failed:InvalidOperationException");
    }

    [Fact]
    public async Task NegativeCount_IsInvalid_FallsBack()
    {
        var counter = new FakeTokenCounter(count: _ => -5);
        var m = await ContextMeasurer.MeasureAsync(null, Req([Msg("a", ChatRole.User, "hello")]), counter);
        m.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        m.CounterDiagnostic.Should().Be("counter_invalid_count");
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        var counter = new FakeTokenCounter(throws: new OperationCanceledException());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var act = async () => await ContextMeasurer.MeasureAsync(null, Req([Msg("a", ChatRole.User, "hello")]), counter, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task NoCounter_MatchesSyncMeasure()
    {
        var req = Req([Msg("a", ChatRole.User, "hello")]);
        var m = await ContextMeasurer.MeasureAsync(null, req, null);
        m.Should().BeEquivalentTo(ContextMeasurer.Measure(null, req));
        m.CounterDiagnostic.Should().BeNull();
    }

    [Fact]
    public async Task Anchored_TailIsCounted_AnchorLogicUnchanged()
    {
        var sent = new List<ChatMessage> { Msg("m1", ChatRole.User, "question") };
        var next = new List<ChatMessage>(sent)
        {
            Msg("m2", ChatRole.Assistant, new string('r', 100)),
            Msg("m3", ChatRole.User, new string('t', 200)),
        };
        var counter = new FakeTokenCounter();
        var m = await ContextMeasurer.MeasureAsync(Anchor(sent), Req(next), counter);
        m.Confidence.Should().Be(ContextUsageConfidence.Anchored);
        m.AnchorInputTokens.Should().Be(1000);
        m.TailTokens.Should().Be(300);
        m.EstimatedNextInputTokens.Should().Be(1300);
        m.CounterId.Should().Be("fake-counter/v1");
        counter.Requests.SelectMany(r => r.Messages).Select(x => x.MessageId).Should().BeEquivalentTo(["m2", "m3"]);
    }

    [Fact]
    public async Task Anchored_CounterThrows_FallsBackToEstimatedTail()
    {
        var sent = new List<ChatMessage> { Msg("m1", ChatRole.User, "question") };
        var next = new List<ChatMessage>(sent) { Msg("m2", ChatRole.User, new string('t', 400)) };
        var m = await ContextMeasurer.MeasureAsync(Anchor(sent), Req(next), new FakeTokenCounter(throws: new Exception("x")));
        m.Confidence.Should().Be(ContextUsageConfidence.Anchored);
        m.TailTokens.Should().Be(ChatRequestTokenEstimator.EstimateMessages(next.Skip(1)));
        m.CounterId.Should().BeNull();
        m.CounterDiagnostic.Should().Be("counter_failed:Exception");
    }

    [Fact]
    public async Task Snapshot_CarriesMessagesInstructionsToolsAndModel()
    {
        var tool = AIFunctionFactory.Create(() => "ok", "t1", "d");
        var counter = new FakeTokenCounter();
        await ContextMeasurer.MeasureAsync(null, Req([Msg("a", ChatRole.User, "hi")], instr: "be brief", tools: [tool]), counter);
        var snap = counter.Requests.Single();
        snap.ModelId.Should().Be(Model);
        snap.ProviderKey.Should().Be(Provider);
        snap.Messages.Single().Text.Should().Be("hi");
        snap.Instructions.Should().Be("be brief");
        snap.Tools.Should().ContainSingle().Which.Name.Should().Be("t1");
    }

    [Fact]
    public void GetService_ForwardsThroughDelegatingClients()
    {
        var counter = new FakeTokenCounter();
        IChatClient client = new Passthrough(new Passthrough(new CounterClient(counter)));
        client.GetRequestTokenCounter().Should().BeSameAs(counter);
        new ChatClientBuilder(new CounterClient(counter)).Use(c => new Passthrough(c)).Build()
            .GetRequestTokenCounter().Should().BeSameAs(counter);
    }

    [Fact]
    public void GetService_WithoutCounter_IsNull()
    {
        ((IChatClient?)null).GetRequestTokenCounter().Should().BeNull();
        var plain = new Passthrough(new CounterClient(new FakeTokenCounter()));
        new ThrowingClient().GetRequestTokenCounter().Should().BeNull();
        plain.GetService(typeof(string)).Should().BeNull();
    }

    private sealed class ThrowingClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => throw new InvalidOperationException();
        public void Dispose() { }
    }
}
