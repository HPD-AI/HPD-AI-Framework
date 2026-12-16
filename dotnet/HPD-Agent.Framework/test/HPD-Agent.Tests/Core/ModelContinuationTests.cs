using System.Runtime.CompilerServices;
using System.Text;
using FluentAssertions;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// A model response the provider leaves incomplete (its stream's last update carries a ContinuationToken) is resumed
/// by the agent loop as another, separately accounted provider attempt.
/// </summary>
public sealed class ModelContinuationTests : AgentTestBase
{
    [Fact]
    public async Task Incomplete_response_is_resumed_as_a_continuation_attempt_with_its_own_usage()
    {
        var client = new ContinuingChatClient(
            new Hop("Hello ", 10, 5, Token: "hop-1"),
            new Hop("world", 10, 7, Token: null));
        var agent = CreatePersistentAgent(client, DefaultConfig());
        var events = Capture(agent);

        var result = await RunPersistedAsync(agent, "say hello");

        result.Text.Should().Be("Hello world");
        client.Calls.Should().HaveCount(2);
        client.Calls[0].Token.Should().BeNull();
        client.Calls[1].Token.Should().Be("hop-1");
        client.Calls[1].Messages.Should().Equal(client.Calls[0].Messages,
            "a continuation repeats the exact prompt and history");

        await WaitForAsync(() => events.Snapshot().OfType<MessageTurnFinishedEvent>().Any());
        var attempts = events.Snapshot().OfType<AgentTurnFinishedEvent>().OrderBy(static e => e.Attempt).ToArray();
        attempts.Should().HaveCount(2);
        attempts.Select(static e => e.ProviderRequestId).Distinct().Should().ContainSingle(
            "both hops belong to one logical model operation");
        attempts.Select(static e => e.AttemptKind).Should().Equal(
            ProviderAttemptKind.Initial, ProviderAttemptKind.Continuation);
        attempts.Select(static e => e.Outcome).Should().OnlyContain(static o => o == ProviderOperationOutcome.Succeeded);
        attempts[0].Usage!.OutputTokenCount.Should().Be(5);
        attempts[1].Usage!.OutputTokenCount.Should().Be(7);
        attempts[0].Anchor.Should().NotBeNull("an initial attempt can anchor later measurement");
        attempts[1].Anchor.Should().BeNull("a continuation hop does not anchor until 059 decides how hops report input");

        var turn = events.Snapshot().OfType<MessageTurnFinishedEvent>().Single();
        turn.Usage.Operations.Should().HaveCount(2);
        turn.Usage.AggregateCompatibleUsage()!.OutputTokenCount.Should().Be(12);
    }

    [Fact]
    public async Task Continuation_stops_at_the_hop_limit_and_reports_the_pending_token()
    {
        var client = new ContinuingChatClient(
            new Hop("a", 1, 1, Token: "t1"),
            new Hop("b", 1, 1, Token: "t2"),
            new Hop("c", 1, 1, Token: "t3"));
        var config = DefaultConfig();
        config = config with { Resilience = new ResilienceConfig { ModelContinuation = new ModelContinuationPolicy { MaxHops = 1 } } };
        var agent = CreatePersistentAgent(client, config);
        var events = Capture(agent);

        var result = await RunPersistedAsync(agent, "go");

        client.Calls.Should().HaveCount(2, "one initial request and one continuation");
        result.Text.Should().Be("ab");
        await WaitForAsync(() => events.Snapshot().OfType<MessageTurnFinishedEvent>().Any());
        events.Snapshot().OfType<AgentTurnFinishedEvent>().Should().HaveCount(2);
    }

    [Fact]
    public async Task Disabled_continuation_returns_the_incomplete_response()
    {
        var client = new ContinuingChatClient(
            new Hop("partial", 1, 1, Token: "t1"),
            new Hop("never", 1, 1, Token: null));
        var config = DefaultConfig();
        config = config with { Resilience = new ResilienceConfig { ModelContinuation = new ModelContinuationPolicy { Enabled = false } } };
        var agent = CreatePersistentAgent(client, config);

        var result = await RunPersistedAsync(agent, "go");

        client.Calls.Should().ContainSingle();
        result.Text.Should().Be("partial");
    }

    [Fact]
    public async Task A_retried_model_call_records_its_second_attempt_as_a_retry()
    {
        var client = new ContinuingChatClient(
            new Hop("", 0, 0, Token: null, Fails: true),
            new Hop("ok", 1, 1, Token: null));
        var config = DefaultConfig();
        config = config with { Resilience = new ResilienceConfig
        {
            Retry = new RetryPolicySection { ModelRetries = new() { MaxRetries = 1 } },
            ModelRetryStrategy = static (_, _, _) => Task.FromResult<TimeSpan?>(TimeSpan.Zero)
        } };
        var agent = CreatePersistentAgent(client, config);
        var events = Capture(agent);

        var result = await RunPersistedAsync(agent, "go");

        result.Text.Should().Be("ok");
        await WaitForAsync(() => events.Snapshot().OfType<MessageTurnFinishedEvent>().Any());
        events.Snapshot().OfType<AgentTurnFinishedEvent>().OrderBy(static e => e.Attempt)
            .Select(static e => (e.AttemptKind, e.Outcome))
            .Should().Equal(
                (ProviderAttemptKind.Initial, ProviderOperationOutcome.Failed),
                (ProviderAttemptKind.Retry, ProviderOperationOutcome.Succeeded));
    }

    [Fact]
    public async Task Complete_response_is_not_resumed()
    {
        var client = new ContinuingChatClient(new Hop("done", 1, 1, Token: null));
        var agent = CreatePersistentAgent(client, DefaultConfig());

        var result = await RunPersistedAsync(agent, "go");

        client.Calls.Should().ContainSingle();
        result.Text.Should().Be("done");
    }

    private AgentRuntime CreatePersistentAgent(IChatClient client, AgentConfig config) =>
        CreateAgentWithSessionStore(
            config,
            new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec),
            client);

    private async Task<AgentTurnResult> RunPersistedAsync(AgentRuntime agent, string text)
    {
        var first = (await agent.CreateSessionAsync(Guid.NewGuid().ToString("N"), cancellationToken: TestCancellationToken)).Key;
        return await agent.RunAsync(text, first.SessionId, first.ThreadId, cancellationToken: TestCancellationToken);
    }

    private static EventLog Capture(AgentRuntime agent)
    {
        var log = new EventLog();
        log.Subscription = agent.Subscribe<AgentEvent>(evt =>
        {
            log.Add(evt);
            return ValueTask.CompletedTask;
        });
        return log;
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (DateTimeOffset.UtcNow < deadline && !predicate())
            await Task.Delay(10);
        predicate().Should().BeTrue();
    }

    private sealed class EventLog
    {
        private readonly List<AgentEvent> _events = [];
        public IDisposable? Subscription { get; set; }
        public void Add(AgentEvent evt) { lock (_events) _events.Add(evt); }
        public AgentEvent[] Snapshot() { lock (_events) return [.. _events]; }
    }

    private sealed record Hop(string Text, long InputTokens, long OutputTokens, string? Token, bool Fails = false);

    private sealed record Call(string[] Messages, string? Token);

    /// <summary>
    /// Streams one scripted hop per call. A hop with a token ends its stream with that token on the last update,
    /// as a provider does for a response it stopped before finishing.
    /// </summary>
    private sealed class ContinuingChatClient(params Hop[] hops) : IChatClient
    {
        private static readonly ProviderStreamingUsageSemanticsDeclaration StreamingUsage = new(
            ProviderClientFamily.Chat, UsageUpdateSemantics.FinalOnly, "test/ContinuingChatClient", "continuation-fixture");

        private readonly Queue<Hop> _hops = new(hops);
        private readonly List<Call> _calls = [];

        public IReadOnlyList<Call> Calls { get { lock (_calls) return [.. _calls]; } }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The agent loop streams.");

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var token = options?.ContinuationToken is { } received
                ? Encoding.UTF8.GetString(received.ToBytes().Span)
                : null;
            lock (_calls)
                _calls.Add(new Call([.. messages.Select(static m => $"{m.Role}:{m.Text}")], token));
            if (!_hops.TryDequeue(out var hop))
                throw new InvalidOperationException("No more hops scripted.");

            await Task.Yield();
            if (hop.Fails)
                throw new HttpRequestException("Scripted transient failure.", null, System.Net.HttpStatusCode.ServiceUnavailable);
            yield return new ChatResponseUpdate(ChatRole.Assistant, hop.Text) { ModelId = "fake-model", ResponseId = "r" };
            yield return new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                Contents = [new UsageContent(new UsageDetails
                {
                    InputTokenCount = hop.InputTokens, OutputTokenCount = hop.OutputTokens
                })],
                FinishReason = hop.Token is null ? ChatFinishReason.Stop : null,
                ContinuationToken = hop.Token is null
                    ? null
                    : ResponseContinuationToken.FromBytes(Encoding.UTF8.GetBytes(hop.Token))
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(ProviderStreamingUsageSemanticsDeclaration) ? StreamingUsage
            : serviceKey is null && serviceType.IsInstanceOfType(this) ? this
            : null;

        public void Dispose() { }
    }
}
