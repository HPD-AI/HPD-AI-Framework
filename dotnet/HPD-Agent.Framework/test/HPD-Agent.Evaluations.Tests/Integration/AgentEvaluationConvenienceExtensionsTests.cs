// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Runtime.CompilerServices;
using FluentAssertions;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators.Deterministic;
using HPD.Agent.Evaluations.Integration;
using HPD.Agent.Evaluations.Storage;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Evaluations.Tests.Integration;

public sealed class AgentEvaluationConvenienceExtensionsTests
{
    [Fact]
    public async Task EvaluateAsync_Prompts_BuildsStringDatasetAndRunsEvaluators()
    {
        await using var agent = await CreateAgentAsync();

        var report = await agent.EvaluateAsync(
            ["alpha", "beta"],
            [Eval.Contains("response to")],
            new RunEvalsOptions<string> { Experiment = "quick" });

        report.Experiment.Should().Be("quick");
        report.Runs.Should().HaveCount(2);
        report.Runs.Select(c => c.CaseId).Should().BeEquivalentTo(["case-1", "case-2"]);
        report.PassRate("output-contains").Should().Be(1.0);
    }

    [Fact]
    public async Task EvaluateAsync_GroundTruthCases_StoresGroundTruthOnRunConfig()
    {
        await using var agent = await CreateAgentAsync();
        var store = new InMemoryEvaluationStore();

        var report = await agent.EvaluateAsync(
            [("alpha", "expected alpha")],
            [Eval.Contains("response")],
            new RunEvalsOptions<string>
            {
                Store = store,
                Experiment = "grounded",
            });

        report.Runs.Should().ContainSingle()
            .Which.Checks.Should().Contain(check => check.CheckId == "output-contains");

        var records = new List<EvaluationRunRecord>();
        await foreach (var record in store.GetRunsAsync(new() { Experiment = "grounded" }))
            records.Add(record);

        records.Should().ContainSingle().Which.Run.Turn!.GroundTruth.Should().Be("expected alpha");
    }

    [Fact]
    public async Task CheckAsync_RunsSinglePrompt()
    {
        await using var agent = await CreateAgentAsync();

        var report = await agent.CheckAsync(
            "alpha",
            Eval.Contains("response to alpha"));

        report.Runs.Should().ContainSingle()
            .Which.CaseId.Should().Be("case-1");
        report.PassRate("output-contains").Should().Be(1.0);
    }

    [Fact]
    public void EvalFactories_ReturnExistingDeterministicEvaluators()
    {
        Eval.Contains("x").Should().BeOfType<OutputContainsEvaluator>();
        Eval.ContainsAny("x", "y").Should().BeOfType<ContainsAnyEvaluator>();
        Eval.ContainsAll("x", "y").Should().BeOfType<ContainsAllEvaluator>();
        Eval.ContainsIgnoringCase("x").Should().BeOfType<CaseInsensitiveContainsEvaluator>();
        Eval.OutputEquals("x").Should().BeOfType<OutputEqualsEvaluator>();
        Eval.MatchesRegex("x").Should().BeOfType<OutputMatchesRegexEvaluator>();
        Eval.StartsWith("x").Should().BeOfType<StartsWithEvaluator>();
        Eval.WordCount(min: 1).Should().BeOfType<WordCountEvaluator>();
        Eval.ToolCalled("search").Should().BeOfType<ToolWasCalledEvaluator>();
        Eval.ToolCallCount("search", 1).Should().BeOfType<ToolCallCountEvaluator>();
        Eval.ToolArgumentMatches("search", "query", "x").Should().BeOfType<ToolArgumentMatchesEvaluator>();
        Eval.ToolResultContains("search", "x").Should().BeOfType<ToolResultContainsEvaluator>();
        Eval.NoToolsCalled().Should().BeOfType<NoToolsCalledEvaluator>();
        Eval.ToolCallOrder("a", "b").Should().BeOfType<ToolCallOrderEvaluator>();
        Eval.ToolCallF1("a", "b").Should().BeOfType<ToolCallF1Evaluator>();
    }

    [Fact]
    public void EvalFactories_CoverFactoryBackedDeterministicAndNlpEvaluators()
    {
        EvaluatorCatalog.All.Should().HaveCount(76);
        EvaluatorCatalog.All.Select(item => item.Id).Should().OnlyHaveUniqueItems();
        typeof(OutputContainsEvaluator).IsPublic.Should().BeFalse();
        typeof(HPD.Agent.Evaluations.Evaluators.Nlp.BleuEvaluator).IsPublic.Should().BeFalse();

        Eval.EqualsGroundTruth().Should().NotBeNull();
        Eval.KeywordCoverage("one", "two").Should().NotBeNull();
        Eval.JsonValidity().Should().NotBeNull();
        Eval.SchemaConformance("""{"type":"object"}""").Should().NotBeNull();
        Eval.MaxDuration(10).Should().NotBeNull();
        Eval.ToolCalled("search").Should().NotBeNull();
        Eval.TurnAutonomy().Should().NotBeNull();
        Eval.Bleu("reference").Should().NotBeNull();
        Eval.Rouge("reference").Should().NotBeNull();
        Eval.Meteor("reference").Should().NotBeNull();
    }

    private static Task<AgentRuntime> CreateAgentAsync()
    {
        var chatClient = new EchoChatClient();

        return new AgentRuntimeBuilder()
            .WithProviderRegistry(new EchoProviderRegistry(chatClient))
            .WithEventComposition(HPD.Agent.Serialization.CoreAgentEventComposition.Instance)
            .AddAgent("EvalConvenienceAgent", new AgentConfig
            {
                Name = "EvalConvenienceAgent",
                Clients = new ClientsSettings
                {
                    Chat = new ChatClientSettings
                    {
                        Provider = TestProviderSelections.Anonymous(),
                        ModelName = "gpt-test",
                        Override = HPD.Agent.Providers.ClientOverride<IChatClient>.Borrow(chatClient),
                    },
                },
            })
            .BuildAsync();
    }

    private sealed class EchoChatClient : IChatClient
    {
        public ChatClientMetadata Metadata => new("EchoChatClient");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(CreateResponse(messages));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate
            {
                Contents = [new TextContent(ResponseText(messages))],
                ModelId = "provider-reported-gpt-test",
                FinishReason = ChatFinishReason.Stop,
            };
        }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(HPD.Agent.Providers.ProviderClientExecutionIdentity)
            ? HPD.Agent.Providers.ProviderClientExecutionIdentity.CreateSafe("test", "platform", HPD.Agent.Providers.ProviderClientFamily.Chat, "echo", "test/chat", "test/final")
            : null;

        public void Dispose() { }

        private static ChatResponse CreateResponse(IEnumerable<ChatMessage> messages)
            => new([new ChatMessage(ChatRole.Assistant, ResponseText(messages))]);

        private static string ResponseText(IEnumerable<ChatMessage> messages)
            => $"response to {messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text}";
    }

    private sealed class EchoProviderRegistry(IChatClient client) : IProviderRegistry
    {
        public IProvider? GetProvider(string providerKey) => new EchoProvider(providerKey, client);

        public TProvider? GetProvider<TProvider>(string providerKey)
            where TProvider : class
            => GetProvider(providerKey) as TProvider;

        public IReadOnlyCollection<string> GetRegisteredProviders() => ["test"];

        public void Register(IProvider provider) { }

        public bool IsRegistered(string providerKey) => true;

        public void Clear() { }
    }

    private sealed class EchoProvider(string providerKey, IChatClient client) : IProvider, IProviderClientFactory<IChatClient>
    {
        public string ProviderKey => providerKey;

        public string DisplayName => providerKey;

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) => ProviderClientCredentialBinding.RequestTime;
        public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(ProviderClientConstructionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ProviderClientConstruction<IChatClient> { Client = client, Owner = ProviderClientConstructionUtilities.Own() });

        public HPD.Agent.ErrorHandling.IProviderErrorHandler CreateErrorHandler() => new StubErrorHandler();

        public ProviderMetadata GetMetadata() => new()
        {
            ProviderKey = providerKey,
            DisplayName = providerKey,
            Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
            {
                [ProviderClientFamily.Chat] = new()
                {
                    Family = ProviderClientFamily.Chat,
                    Capabilities = new Dictionary<string, object?>
                    {
                        ["SupportsStreaming"] = true,
                        ["SupportsFunctionCalling"] = true,
                    },
                },
            },
        };

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
            => ProviderValidationResult.Success();
    }
}
