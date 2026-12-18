using FluentAssertions;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Session;

/// <summary>038 defect 15: summarizer evidence is bounded by the summarizer model's own input budget.</summary>
public sealed class CompactionSummarizerBudgetTests
{
    private static readonly CompactionSpecification Summarize = new()
    {
        Point = new CompactAtCurrentHead(),
        Strategy = new SummarizingCompaction()
    };

    private static AgentChatClientLease Lease(string provider, string backend, string model) =>
        new(AgentChatClientHandle.Borrowed(
            new CompactionModelBudgetTests.StubChatClient(),
            AgentChatClientSource.BuilderDefault,
            null,
            ProviderClientExecutionIdentity.CreateSafe(provider, backend, ProviderClientFamily.Chat, model, "adapter", "usage")));

    private static async Task<int?> BudgetAsync(string provider, string backend, string model, bool throwingCatalog = false, ChatOptions? options = null)
    {
        var (_, context, _, _, _) = CreateContext(throwingCatalog);
        await using var lease = Lease(provider, backend, model);
        return await CompactionMiddleware.ResolveEvidenceBudgetAsync(
            context, Summarize, lease, options ?? new ChatOptions(), default);
    }

    private static (CompactionMiddleware, HPD.Agent.Middleware.BeforeIterationContext, object?, object?, object?) CreateContext(bool throwingCatalog)
    {
        var thread = new HPD.Agent.Thread("s", "t");
        var identity = ProviderClientExecutionIdentity.CreateSafe(
            "test", "default", ProviderClientFamily.Chat, "big", "adapter", "usage");
        var clients = AgentClientSet.ForChat(new CompactionModelBudgetTests.StubChatClient(), null, identity);
        clients.SetSource(new CompactionModelBudgetTests.CatalogSource(new CompactionModelBudgetTests.FakeCatalog(
            new Dictionary<string, ModelDescriptor?>
            {
                ["big"] = new ModelDescriptor { Key = new ModelKey("test", "default", "big"), Limits = new ModelLimits(100_000, null, 4_096) },
                ["small"] = new ModelDescriptor { Key = new ModelKey("test", "default", "small"), Limits = new ModelLimits(8_000, null, 1_000) }
            }, throwingCatalog)));
        var agentContext = new AgentContext("agent",
            AgentLoopState.InitialSafe([], "run", "agent"),
            new HPD.Events.Core.EventCoordinator(), null, thread, default, clientSet: clients);
        return (new CompactionMiddleware { Config = new CompactionSettings() },
            agentContext.AsBeforeIteration(0, [], new ChatOptions(), new AgentRunConfig()), null, null, null);
    }

    [Fact]
    public async Task ASmallSummarizer_GetsAnEvidenceBudgetBelowTheDefault()
    {
        var budget = await BudgetAsync("test", "default", "small");

        var instructions = ChatRequestTokenEstimator.EstimateInstructions(ThreadCompactionEngine.DefaultInstructions);
        budget.Should().Be((int?)((6_650 - instructions) * ChatRequestTokenEstimator.BytesPerToken));
        budget!.Value.Should().BeLessThan(new CompactionEvidenceOptions().MaxEvidenceCharacters);
    }

    [Fact]
    public async Task ALargeSummarizer_LeavesTheConfiguredLimitAsTheBound()
    {
        var budget = await BudgetAsync("test", "default", "big");

        budget!.Value.Should().BeGreaterThan(new CompactionEvidenceOptions().MaxEvidenceCharacters);
    }

    [Fact]
    public async Task TheSummarizersOwnOutputReservation_ShrinksTheBudget()
    {
        var plain = await BudgetAsync("test", "default", "small");
        var reserved = await BudgetAsync("test", "default", "small", options: new ChatOptions { MaxOutputTokens = 3_000 });

        reserved!.Value.Should().BeLessThan(plain!.Value);
    }

    [Fact]
    public async Task AnUnknownSummarizerModel_UsesTheConfiguredLimitAlone() =>
        (await BudgetAsync("test", "default", "mystery")).Should().BeNull();

    [Fact]
    public async Task ASummarizerOnAnotherProvider_IsNotDescribedByTheRunsCatalog() =>
        (await BudgetAsync("other", "default", "small")).Should().BeNull();

    [Fact]
    public async Task AFailingCatalog_ReadsAsUnknown() =>
        (await BudgetAsync("test", "default", "small", throwingCatalog: true)).Should().BeNull();

    [Fact]
    public void Serialize_HonorsABudgetBelowTheConfiguredLimit()
    {
        var messages = LongHistory();

        var capped = CompactionEvidence.Serialize(messages, new CompactionEvidenceOptions(), 4_000);
        var uncapped = CompactionEvidence.Serialize(messages, new CompactionEvidenceOptions());

        capped.Length.Should().BeLessThan(4_000 + 200);
        uncapped.Length.Should().BeGreaterThan(40_000);
    }

    [Fact]
    public void Serialize_IgnoresABudgetAboveTheConfiguredLimit_AndClampsOneBelowTheMinimum()
    {
        var messages = LongHistory();
        var options = new CompactionEvidenceOptions { MaxEvidenceCharacters = 5_000 };

        CompactionEvidence.Serialize(messages, options, 1_000_000)
            .Should().Be(CompactionEvidence.Serialize(messages, options));
        CompactionEvidence.Serialize(messages, options, 10)
            .Should().Be(CompactionEvidence.Serialize(messages, options with { MaxEvidenceCharacters = 1_024 }));
    }

    [Fact]
    public async Task TheEngine_SendsEvidenceWithinTheContextBudget()
    {
        var thread = new HPD.Agent.Thread("s", "t");
        thread.Messages.AddRange(LongHistory());
        var client = new Capture();

        await new ThreadCompactionEngine().PrepareAsync(
            new ThreadCompactionContext(thread, thread.Messages, null, client) { SummarizerEvidenceCharacterBudget = 3_000 },
            Summarize);

        client.Evidence.Length.Should().BeLessThan(3_000 + 200);
    }

    private static List<ChatMessage> LongHistory() =>
        Enumerable.Range(0, 20).Select(i => new ChatMessage(i % 2 == 0 ? ChatRole.User : ChatRole.Assistant, new string('a', 3_000))
        {
            MessageId = $"m{i}",
            CreatedAt = DateTimeOffset.UtcNow
        }).ToList();

    private sealed class Capture : IChatClient
    {
        public string Evidence { get; private set; } = "";

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Evidence = messages.Last().Text;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "handoff")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
