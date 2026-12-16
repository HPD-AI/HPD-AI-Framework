#pragma warning disable MEAI001 // Decision and image clients are experimental Microsoft.Extensions.AI contracts.
using FluentAssertions;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// Non-chat clients an agent resolves from its provider report a <see cref="ProviderOperationUsageEvent"/> for each
/// call made inside a message turn, under the agent's middleware.
/// </summary>
public sealed class AgentClientUsageAccountingTests
{
    [Fact]
    public async Task ADecisionCall_ThroughTheClientSet_IsAccounted()
    {
        await using var runtime = await BuildAsync(new AccountingTestProvider(), Agent());
        await using var clients = await runtime.AcquireClientsAsync("accounted");
        var decisions = (await clients.GetDecisionClientAsync())!;

        var measurement = await MeasureAsync(() => decisions.GetDecisionAsync(
            new DecisionRequest([new BinaryDecisionQuestion("refund", "Refund?")])
            {
                Contents = [new TextContent("Please refund me.")]
            }));

        measurement.OperationKind.Should().Be(ProviderOperationKind.Decision);
        measurement.Family.Should().Be(ProviderClientFamily.Decision);
        measurement.ProviderKey.Should().Be("accounting-test");
        measurement.ModelId.Should().Be("decision-model");
        measurement.Usage!.TotalTokenCount.Should().Be(7);
    }

    [Fact]
    public async Task AnImageCall_ThroughTheClientSet_IsAccounted()
    {
        await using var runtime = await BuildAsync(new AccountingTestProvider(), Agent());
        await using var clients = await runtime.AcquireClientsAsync("accounted");
        var images = (await clients.GetImageGeneratorAsync())!;

        var measurement = await MeasureAsync(() => images.GenerateAsync(new ImageGenerationRequest("a cat")));

        measurement.OperationKind.Should().Be(ProviderOperationKind.ImageGeneration);
        measurement.Family.Should().Be(ProviderClientFamily.ImageGeneration);
        measurement.ModelId.Should().Be("image-model");
    }

    [Fact]
    public async Task AnEmbeddingCall_ThroughTheClientSet_IsAccounted()
    {
        await using var runtime = await BuildAsync(new AccountingTestProvider(), Agent());
        await using var clients = await runtime.AcquireClientsAsync("accounted");
        var embeddings = (IEmbeddingGenerator<string, Embedding<float>>)(await clients.GetEmbeddingGeneratorAsync())!;

        var measurement = await MeasureAsync(() => embeddings.GenerateAsync(["hello"]));

        measurement.OperationKind.Should().Be(ProviderOperationKind.Embeddings);
        measurement.Family.Should().Be(ProviderClientFamily.Embeddings);
        measurement.ModelId.Should().Be("embedding-model");
    }

    [Fact]
    public async Task TheAgentsMiddleware_WrapsTheAccountedClient()
    {
        var seen = new List<string>();
        var config = Agent().UseDecisionClientMiddleware((client, _) =>
        {
            // The client the middleware receives is already accounted.
            seen.Add(client.GetType().Name);
            return client;
        });
        await using var runtime = await BuildAsync(new AccountingTestProvider(), config);
        await using var clients = await runtime.AcquireClientsAsync("accounted");

        await clients.GetDecisionClientAsync();

        seen.Should().ContainSingle().Which.Should().Be("UsageAccountingDecisionClient");
    }

    [Fact]
    public async Task OutsideATurn_ACallIsNotAccounted_AndStillRuns()
    {
        var provider = new AccountingTestProvider();
        await using var runtime = await BuildAsync(provider, Agent());
        await using var clients = await runtime.AcquireClientsAsync("accounted");
        var decisions = (await clients.GetDecisionClientAsync())!;

        var response = await decisions.GetDecisionAsync(
            new DecisionRequest([new BinaryDecisionQuestion("refund", "Refund?")])
            {
                Contents = [new TextContent("Please refund me.")]
            });

        response.Answers.Should().ContainSingle();
        provider.Decisions.Requests.Should().Be(1);
    }

    [Fact]
    public async Task AClientObject_IsNotAccountedByTheAgent()
    {
        var own = new FakeDecisionClient();
        var config = Agent();
        config = config.WithClientConfig<DecisionClientConfig>(HPD.Agent.Providers.ProviderClientFamily.Decision, c => c with { Override = ClientOverride<IDecisionClient>.Borrow(own, "custom", "local", "custom/decision") });
        await using var runtime = await BuildAsync(new AccountingTestProvider(), config);
        await using var clients = await runtime.AcquireClientsAsync("accounted");

        (await clients.GetDecisionClientAsync()).Should().BeSameAs(own);
    }

    private static async Task<ProviderUsageMeasurement> MeasureAsync<T>(Func<Task<T>> call)
    {
        var collector = new MessageTurnUsageCollector("turn-accounting");
        collector.ConfigureCommitter((terminal, _) =>
        {
            var usageEvent = (ProviderOperationUsageEvent)terminal with { ThreadSequenceNumber = 1 };
            collector.TryAcceptCommitted(new(
                usageEvent.EventId, usageEvent.MessageTurnId, usageEvent.ThreadSequenceNumber,
                usageEvent.ProviderAttemptId, usageEvent.ProviderRequestId, usageEvent.Attempt,
                usageEvent.OperationKind, usageEvent.Family, usageEvent.Outcome, usageEvent.Usage,
                usageEvent.ProviderKey, usageEvent.ModelId, usageEvent.ResponseId));
            return ValueTask.FromResult<AgentEvent>(usageEvent);
        });
        using (ProviderOperationAccountingScope.Push(collector))
            await call();
        return (await collector.CloseAsync()).Operations.Should().ContainSingle().Subject;
    }

    private static AgentConfig Agent()
    {
        var provider = new ProviderReference { Key = "accounting-test" };
        var config = new AgentConfig { Name = "accounted" };
        config = config with { Clients = config.Clients with { Chat = new ChatClientConfig { Provider = provider } } };
        config = config with { Clients = config.Clients with { Decision = new DecisionClientConfig { Provider = provider, ModelName = "decision-model" } } };
        config = config with { Clients = config.Clients with { ImageGeneration = new ImageGenerationClientConfig { Provider = provider, ModelName = "image-model" } } };
        config = config with { Clients = config.Clients with { Embeddings = new EmbeddingsClientConfig { Provider = provider, ModelName = "embedding-model" } } };
        return config;
    }

    private static Task<AgentRuntime> BuildAsync(AccountingTestProvider provider, AgentConfig config) =>
        new AgentRuntimeBuilder(AccountingTestProvider.Composition(provider))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(config.Name!, config)
            .BuildAsync();

    private sealed class FakeDecisionClient : IDecisionClient
    {
        private int _requests;
        public int Requests => _requests;

        public Task<DecisionResponse> GetDecisionAsync(
            DecisionRequest request, DecisionOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(new DecisionResponse(
                [.. request.Questions.Select(static question => (DecisionAnswer)new BinaryDecisionAnswer(question.Id, 0.8))])
            {
                Usage = new UsageDetails { TotalTokenCount = 7 }
            });
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    private sealed class FakeImageGenerator : IImageGenerator
    {
        public Task<ImageGenerationResponse> GenerateAsync(
            ImageGenerationRequest request, ImageGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ImageGenerationResponse([new DataContent(new byte[] { 1 }, "image/png")])
            {
                Usage = new UsageDetails { TotalTokenCount = 3 }
            });

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    private sealed class FakeEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(static _ => new Embedding<float>(new float[] { 1f, 0f })))
            {
                Usage = new UsageDetails { TotalTokenCount = 2 }
            });

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    /// <summary>An "accounting-test" provider of chat, decision, image and embedding clients.</summary>
    private sealed class AccountingTestProvider :
        IProvider,
        IProviderClientFactory<IChatClient>,
        IProviderClientFactory<IDecisionClient>,
        IProviderClientFactory<IImageGenerator>,
        IProviderClientFactory<IEmbeddingGenerator>
    {
        private static readonly ProviderClientFamily[] AllFamilies =
        [
            ProviderClientFamily.Chat,
            ProviderClientFamily.Decision,
            ProviderClientFamily.ImageGeneration,
            ProviderClientFamily.Embeddings
        ];

        public FakeChatClient Chat { get; } = new();
        public FakeDecisionClient Decisions { get; } = new();
        public FakeImageGenerator Images { get; } = new();
        public FakeEmbeddingGenerator Embeddings { get; } = new();

        public static ProviderComposition Composition(AccountingTestProvider provider) =>
            ProviderComposition.Create([
                new ProviderManifestFragment(
                    [new Descriptor()],
                    [new ProviderRuntimeFactoryRegistration("accounting-test", ["local"], AllFamilies, () => provider)],
                    [],
                    [])
            ]);

        public string ProviderKey => "accounting-test";
        public string DisplayName => "Accounting test";

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
            ProviderClientCredentialBinding.ConstructionTime;

        ValueTask<ProviderClientConstruction<IChatClient>> IProviderClientFactory<IChatClient>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) => Create<IChatClient>(Chat);

        ValueTask<ProviderClientConstruction<IDecisionClient>> IProviderClientFactory<IDecisionClient>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) => Create<IDecisionClient>(Decisions);

        ValueTask<ProviderClientConstruction<IImageGenerator>> IProviderClientFactory<IImageGenerator>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) => Create<IImageGenerator>(Images);

        ValueTask<ProviderClientConstruction<IEmbeddingGenerator>> IProviderClientFactory<IEmbeddingGenerator>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) => Create<IEmbeddingGenerator>(Embeddings);

        private static ValueTask<ProviderClientConstruction<TClient>> Create<TClient>(TClient client)
            where TClient : class =>
            ValueTask.FromResult(new ProviderClientConstruction<TClient>
            {
                Client = client,
                Owner = ProviderClientConstructionUtilities.Own()
            });

        public ProviderMetadata GetMetadata() => new()
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            Families = Descriptor.FamilyDescriptors
        };

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
            ProviderValidationResult.Success();

        public HPD.Agent.ErrorHandling.IProviderErrorHandler CreateErrorHandler() =>
            new HPD.Agent.ErrorHandling.GenericErrorHandler();

        private sealed class Descriptor : IProviderDescriptor
        {
            internal static readonly IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> FamilyDescriptors =
                AllFamilies.ToDictionary(family => family, family => new ProviderFamilyDescriptor
                {
                    Family = family,
                    Lifetime = ProviderFamilyLifetime.ReusableClient
                });

            public string ProviderKey => "accounting-test";
            public string DisplayName => "Accounting test";
            public Uri? DocumentationUri => null;
            public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families => FamilyDescriptors;
            public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
                new Dictionary<string, ProviderBackendDescriptor>
                {
                    ["local"] = new()
                    {
                        BackendKey = "local",
                        IsDefault = true,
                        Families = FamilyDescriptors,
                        Authentication =
                        [
                            new ProviderAuthenticationDescriptor
                            {
                                Kind = ProviderAuthenticationKind.Anonymous,
                                IsDefault = true,
                                SupportedFamilies = AllFamilies.ToHashSet()
                            }
                        ]
                    }
                };
            public IReadOnlyList<string> Aliases => [];
        }
    }
}
