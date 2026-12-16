using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// The <see cref="ProviderClientFamily.ModelCatalog"/> family and <see cref="AgentClientSet.GetModelAsync"/>: declared,
/// native, observed, and fallback-catalog model details, merged field by field.
/// </summary>
public sealed class AgentModelCatalogFamilyTests
{
    private const string Agent = "modeller";
    private static readonly ModelKey Model = new("native-test", "local", "m1");

    [Fact]
    public async Task NativeAndFallbackSources_MergeFieldByField_WithTheirSources()
    {
        var provider = new NativeTestProvider
        {
            Native = Describe(contextWindow: 40_960).Attribute("native-test", ModelFieldConfidence.Reported)
        };
        var fallback = new FakeCatalog(Describe(contextWindow: 128_000, inputPerMillion: 1m)
            .Attribute("fallback-test", ModelFieldConfidence.Cataloged));
        await using var runtime = await BuildAsync(provider, Modeller(fallback));
        await using var clients = await runtime.AcquireClientsAsync(Agent);

        var model = await clients.GetModelAsync(ProviderClientFamily.Chat);

        model.Should().NotBeNull();
        model!.Key.Should().Be(Model);
        model.Limits!.ContextWindow.Should().Be(40_960);
        model.Sources[ModelFieldPaths.ContextWindow].Should().Be(
            new ModelFieldSource("native-test", ModelFieldConfidence.Reported, null));
        model.Pricing!.InputPerMillion.Should().Be(1m);
        model.Sources[ModelFieldPaths.Pricing].SourceId.Should().Be("fallback-test");
        model.Diagnostics.Should().BeEmpty();
        provider.Constructions.GetValueOrDefault(ProviderClientFamily.ModelCatalog).Should().Be(1);
    }

    [Fact]
    public async Task ADeclaredModel_OverridesNativeAndCatalogValues_FieldByField()
    {
        var provider = new NativeTestProvider
        {
            Native = Describe(contextWindow: 40_960, outputTokens: 4_096)
                .Attribute("native-test", ModelFieldConfidence.Reported)
        };
        await using var runtime = await BuildAsync(provider, Modeller(null), models => models.Add(new ModelDescriptor
        {
            Key = Model,
            Limits = new ModelLimits(null, null, 8_192),
            Pricing = new ModelPricing { Currency = "USD", InputPerMillion = 0, OutputPerMillion = 0 }
        }));
        await using var clients = await runtime.AcquireClientsAsync(Agent);

        var model = (await clients.GetModelAsync(ProviderClientFamily.Chat))!;

        model.Limits.Should().Be(new ModelLimits(40_960, null, 8_192));
        model.Sources[ModelFieldPaths.OutputTokens].Confidence.Should().Be(ModelFieldConfidence.Declared);
        model.Sources[ModelFieldPaths.Pricing].Confidence.Should().Be(ModelFieldConfidence.Declared);
        model.Sources[ModelFieldPaths.ContextWindow].Confidence.Should().Be(ModelFieldConfidence.Reported);
    }

    [Fact]
    public async Task AProviderWithoutACatalog_AndNoFallback_YieldsNullLimitsAndADiagnostic()
    {
        var provider = new NativeTestProvider { ImplementsCatalog = false };
        await using var runtime = await BuildAsync(provider, Modeller(null));
        await using var clients = await runtime.AcquireClientsAsync(Agent);

        var model = (await clients.GetModelAsync(ProviderClientFamily.Chat))!;

        model.Limits.Should().BeNull();
        model.Diagnostics.Should().ContainSingle().Which.Code.Should().Be("model_catalog.model_unknown");
        provider.Constructions.GetValueOrDefault(ProviderClientFamily.ModelCatalog).Should().Be(0);
    }

    [Fact]
    public async Task AFailingSource_IsRecordedAndSkipped_AndAskedAgainNextTime()
    {
        var provider = new NativeTestProvider
        {
            Native = Describe(contextWindow: 40_960).Attribute("native-test", ModelFieldConfidence.Reported)
        };
        var fallback = new FakeCatalog(null) { Fails = true };
        await using var runtime = await BuildAsync(provider, Modeller(fallback));
        await using var clients = await runtime.AcquireClientsAsync(Agent);

        var first = (await clients.GetModelAsync(ProviderClientFamily.Chat))!;
        fallback.Fails = false;
        await clients.GetModelAsync(ProviderClientFamily.Chat);

        first.Limits!.ContextWindow.Should().Be(40_960);
        first.Diagnostics.Should().ContainSingle().Which.Code.Should().Be("model_catalog.source_failed");
        fallback.Lookups.Should().Be(2);
    }

    [Fact]
    public async Task AStatedLimit_CorrectsAnOverstatedCatalogEntry_ForRunsAlreadyInProgress()
    {
        var provider = new NativeTestProvider { ImplementsCatalog = false };
        var fallback = new FakeCatalog(Describe(contextWindow: 200_000)
            .Attribute("fallback-test", ModelFieldConfidence.Cataloged));
        await using var runtime = await BuildAsync(provider, Modeller(fallback));
        await using var clients = await runtime.AcquireClientsAsync(Agent);
        (await clients.GetModelAsync(ProviderClientFamily.Chat))!.Limits!.EffectiveInputTokens.Should().Be(200_000);

        runtime.Models.Observed.RecordStatedLimit(Model, 100_000, "native-test");
        var model = (await clients.GetModelAsync(ProviderClientFamily.Chat))!;

        model.Limits!.InputTokens.Should().Be(100_000);
        model.Sources[ModelFieldPaths.InputTokens].Confidence.Should().Be(ModelFieldConfidence.Observed);
        model.Sources[ModelFieldPaths.InputTokens].SourceId.Should().Be("native-test");
        fallback.Lookups.Should().Be(1, "only the observed limit is read again");
    }

    [Fact]
    public async Task ASuccessfulCall_RaisesACatalogLimit_ButNotADeclaredOne()
    {
        var fallback = new FakeCatalog(Describe(contextWindow: 200_000)
            .Attribute("fallback-test", ModelFieldConfidence.Cataloged));
        await using var catalogued = await BuildAsync(new NativeTestProvider { ImplementsCatalog = false }, Modeller(fallback));
        await using var declared = await BuildAsync(
            new NativeTestProvider { ImplementsCatalog = false }, Modeller(null),
            models => models.Add(new ModelDescriptor { Key = Model, Limits = new ModelLimits(null, 50_000, null) }));
        catalogued.Models.Observed.RecordSuccessfulCall(Model, 300_000, "native-test");
        declared.Models.Observed.RecordSuccessfulCall(Model, 300_000, "native-test");
        await using var catalogClients = await catalogued.AcquireClientsAsync(Agent);
        await using var declaredClients = await declared.AcquireClientsAsync(Agent);

        var raised = (await catalogClients.GetModelAsync(ProviderClientFamily.Chat))!;
        var kept = (await declaredClients.GetModelAsync(ProviderClientFamily.Chat))!;

        raised.Limits!.InputTokens.Should().Be(300_000);
        raised.Sources[ModelFieldPaths.InputTokens].Confidence.Should().Be(ModelFieldConfidence.Observed);
        kept.Limits!.InputTokens.Should().Be(50_000);
        kept.Diagnostics.Should().ContainSingle().Which.Code.Should().Be("model_catalog.observed_limit_contradicts");
    }

    [Fact]
    public void ObservedLimits_AreKeptPerBackend_AndOnlyRaisedBySuccessfulCalls()
    {
        var store = new RuntimeModels().Observed;
        var other = Model with { BackendKey = "remote" };

        store.RecordStatedLimit(Model, 100_000, "native-test");
        store.RecordSuccessfulCall(Model, 90_000, "native-test");
        store.RecordSuccessfulCall(other, 10_000, "native-test");
        store.RecordSuccessfulCall(other, 5_000, "native-test");

        store.Get(Model).Should().BeEquivalentTo(new { InputTokens = 100_000L, Kind = ObservedLimitKind.UpperBound });
        store.Get(other).Should().BeEquivalentTo(new { InputTokens = 10_000L, Kind = ObservedLimitKind.LowerBound });
        store.Get(Model with { ProviderKey = "NATIVE-TEST" })!.InputTokens.Should().Be(100_000);
        store.RecordSuccessfulCall(Model, 120_000, "native-test");
        store.Get(Model)!.Kind.Should().Be(ObservedLimitKind.LowerBound, "a served call proved the stated limit too low");
    }

    [Fact]
    public async Task AContextWindowFailureThatStatesALimit_LowersTheResolvedLimit()
    {
        var fallback = new FakeCatalog(Describe(contextWindow: 200_000)
            .Attribute("fallback-test", ModelFieldConfidence.Cataloged));
        var provider = new NativeTestProvider
        {
            ImplementsCatalog = false,
            ErrorHandler = new MessageErrorHandler()
        };
        await using var runtime = await BuildAsync(provider, Modeller(fallback));
        await using var clients = await runtime.AcquireClientsAsync(Agent);
        var agent = await runtime.GetAgentAsync(Agent);

        agent.RecordStatedInputLimit(
            new HttpRequestException("Status: 400 This model's maximum context length is 128000 tokens. However, your messages resulted in 150000 tokens"),
            Model.ProviderKey, Model.BackendKey, Model.ModelName);
        var model = (await clients.GetModelAsync(ProviderClientFamily.Chat))!;

        model.Limits!.InputTokens.Should().Be(128_000);
        model.Sources[ModelFieldPaths.InputTokens].Confidence.Should().Be(ModelFieldConfidence.Observed);
    }

    [Fact]
    public async Task AContextWindowFailureWithoutALimit_AndOtherFailures_ChangeNothing()
    {
        var fallback = new FakeCatalog(Describe(contextWindow: 200_000)
            .Attribute("fallback-test", ModelFieldConfidence.Cataloged));
        var provider = new NativeTestProvider
        {
            ImplementsCatalog = false,
            ErrorHandler = new MessageErrorHandler()
        };
        await using var runtime = await BuildAsync(provider, Modeller(fallback));
        await using var clients = await runtime.AcquireClientsAsync(Agent);
        var agent = await runtime.GetAgentAsync(Agent);

        agent.RecordStatedInputLimit(
            new HttpRequestException("Status: 400 context length exceeded"),
            Model.ProviderKey, Model.BackendKey, Model.ModelName);
        agent.RecordStatedInputLimit(
            new HttpRequestException("Status: 500 maximum context length is 1000 tokens"),
            Model.ProviderKey, Model.BackendKey, Model.ModelName);
        agent.RecordStatedInputLimit(
            new InvalidOperationException("boom"), Model.ProviderKey, Model.BackendKey, Model.ModelName);
        agent.RecordStatedInputLimit(
            new HttpRequestException("Status: 400 maximum context length is 1000 tokens"),
            Model.ProviderKey, Model.BackendKey, "");
        var model = (await clients.GetModelAsync(ProviderClientFamily.Chat))!;

        model.Limits!.EffectiveInputTokens.Should().Be(200_000);
        runtime.Models.Observed.Get(Model).Should().BeNull();
    }

    [Fact]
    public async Task ARequestsOwnModel_IsDescribedInsteadOfTheFamilysModel()
    {
        var fallback = new FakeCatalog(null);
        await using var runtime = await BuildAsync(new NativeTestProvider { ImplementsCatalog = false }, Modeller(fallback));
        await using var clients = await runtime.AcquireClientsAsync(Agent);

        var model = await clients.GetModelAsync(ProviderClientFamily.Chat, "m2");

        model!.Key.Should().Be(Model with { ModelName = "m2" });
        fallback.Keys.Should().ContainSingle().Which.ModelName.Should().Be("m2");
    }

    [Fact]
    public async Task AFamilyWithoutAClient_IsNotDescribed()
    {
        await using var runtime = await BuildAsync(new NativeTestProvider(), Modeller(null));
        await using var clients = await runtime.AcquireClientsAsync(Agent);

        (await clients.GetModelAsync(ProviderClientFamily.Embeddings)).Should().BeNull();
    }

    [Fact]
    public async Task TheNativeCatalog_IsBuiltForTheSameServer_AsTheFamilyItDescribes()
    {
        var provider = new NativeTestProvider { Native = Describe(contextWindow: 8_192) };
        var config = Modeller(null);
        config = config.WithChatClientConfig(c => c with { Endpoint = "http://gpu-box:11434/" });
        config = config.WithChatClientConfig(c => c with { CustomHeaders = System.Collections.Immutable.ImmutableDictionary.CreateRange(new Dictionary<string, string> { ["X-Team"] = "models" }) });
        await using var runtime = await BuildAsync(provider, config);
        await using var clients = await runtime.AcquireClientsAsync(Agent);

        var model = await clients.GetModelAsync(ProviderClientFamily.Chat);

        model!.Limits!.ContextWindow.Should().Be(8_192);
        var catalog = provider.Configs[ProviderClientFamily.ModelCatalog];
        catalog.Endpoint.Should().Be(new Uri("http://gpu-box:11434/"));
        catalog.CustomHeaders.Should().Contain("X-Team", "models");
        catalog.ModelName.Should().BeNull();
    }

    [Fact]
    public async Task ListModels_BeforeAnyAgentRuns_ListsTheNativeCatalog_MergedWithDeclaredModels()
    {
        var provider = new NativeTestProvider
        {
            Native = Describe(contextWindow: 40_960, outputTokens: 4_096).Attribute("native-test", ModelFieldConfidence.Reported)
        };
        await using var runtime = await BuildAsync(provider, Modeller(null), models => models.Add(new ModelDescriptor
        {
            Key = Model,
            Limits = new ModelLimits(null, null, 8_192)
        }));

        var listing = await runtime.ListModelsAsync("native-test");

        listing.UsedNativeCatalog.Should().BeTrue();
        listing.Diagnostics.Should().BeEmpty();
        var model = listing.Models.Should().ContainSingle().Subject;
        model.Key.Should().Be(Model);
        model.Limits.Should().Be(new ModelLimits(40_960, null, 8_192));
        model.Sources[ModelFieldPaths.OutputTokens].Confidence.Should().Be(ModelFieldConfidence.Declared);
        model.Sources[ModelFieldPaths.ContextWindow].Confidence.Should().Be(ModelFieldConfidence.Reported);
    }

    [Fact]
    public async Task ListModels_AProviderWithoutACatalog_ListsNothingNative_WithADiagnostic()
    {
        var provider = new NativeTestProvider { ImplementsCatalog = false };
        await using var runtime = await BuildAsync(provider, Modeller(null));

        var listing = await runtime.ListModelsAsync("native-test");

        listing.UsedNativeCatalog.Should().BeFalse();
        listing.Models.Should().BeEmpty();
        listing.Diagnostics.Should().ContainSingle().Which.Code.Should().Be("model_catalog.native_unavailable");
        provider.Constructions.GetValueOrDefault(ProviderClientFamily.ModelCatalog).Should().Be(0);
    }

    [Fact]
    public async Task ListModels_AnUnknownProvider_DoesNotThrow()
    {
        await using var runtime = await BuildAsync(new NativeTestProvider(), Modeller(null));

        var listing = await runtime.ListModelsAsync("nobody");

        listing.UsedNativeCatalog.Should().BeFalse();
        listing.Models.Should().BeEmpty();
    }

    [Fact]
    public void AgentClientsConfig_StoresTheModelCatalogFamily()
    {
        var clients = new AgentClientsConfig();
        var catalog = new ModelCatalogClientConfig { Provider = new ProviderReference { Key = "modelsdev" } };

        clients = clients.WithFamilyConfig(ProviderClientFamily.ModelCatalog, catalog);

        Assert.Same(catalog, clients.ModelCatalog);
        Assert.Same(catalog, clients.GetFamilyConfig(ProviderClientFamily.ModelCatalog));
        Assert.Throws<ArgumentException>(() =>
            clients.WithFamilyConfig(ProviderClientFamily.ModelCatalog, new ChatClientConfig()));
        Assert.Equal(ClientFamilyInheritanceMode.FallbackToParent, new AgentClientInheritance().For(ProviderClientFamily.ModelCatalog));
    }

    [Fact]
    public void TheModelCatalogFamily_SerializesUnderClients()
    {
        var config = new AgentConfig { Name = Agent };
        config = config with { Clients = config.Clients with { ModelCatalog = new ModelCatalogClientConfig { Provider = new ProviderReference { Key = "modelsdev" } } } };

        var json = JsonSerializer.Serialize(config, HPDJsonContext.Default.AgentConfig);
        var read = JsonSerializer.Deserialize(json, HPDJsonContext.Default.AgentConfig)!;

        Assert.Contains("\"modelCatalog\"", json);
        Assert.Equal("modelsdev", read.Clients.ModelCatalog!.Provider!.Key);
    }

    private static ModelDescriptor Describe(long? contextWindow = null, long? outputTokens = null, decimal? inputPerMillion = null) =>
        new()
        {
            Key = Model,
            Limits = new ModelLimits(contextWindow, null, outputTokens),
            Pricing = inputPerMillion is null ? null : new ModelPricing { Currency = "USD", InputPerMillion = inputPerMillion }
        };

    private static AgentConfig Modeller(FakeCatalog? fallback)
    {
        var config = new AgentConfig { Name = Agent };
        config = config with { Clients = config.Clients with { Chat = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "native-test" },
            ModelName = "m1"
        } } };
        if (fallback is not null)
            config = config with { Clients = config.Clients with { ModelCatalog = new ModelCatalogClientConfig
            {
                Override = ClientOverride<IModelCatalogClient>.Borrow(fallback, "fallback-test", "local", "fallback-test/catalog")
            } } };
        return config;
    }

    private static Task<AgentRuntime> BuildAsync(
        NativeTestProvider provider,
        AgentConfig config,
        Action<ICollection<ModelDescriptor>>? declare = null)
    {
        var builder = new AgentRuntimeBuilder(provider.Composition())
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(config.Name!, config);
        if (declare is not null)
            builder.WithDeclaredModels(declare);
        return builder.BuildAsync();
    }

    /// <summary>Classifies "context" messages as ContextWindow, "500" as ServerError, and states the limit like a real handler.</summary>
    private sealed class MessageErrorHandler : HPD.Agent.ErrorHandling.IProviderErrorHandler
    {
        public HPD.Agent.ErrorHandling.ProviderErrorDetails? ParseError(Exception exception)
        {
            var context = exception.Message.Contains("context", StringComparison.OrdinalIgnoreCase) &&
                          !exception.Message.StartsWith("Status: 500", StringComparison.Ordinal);
            return new HPD.Agent.ErrorHandling.ProviderErrorDetails
            {
                Category = context
                    ? HPD.Agent.ErrorHandling.ErrorCategory.ContextWindow
                    : HPD.Agent.ErrorHandling.ErrorCategory.ServerError,
                Message = exception.Message,
                StatedInputLimit = context
                    ? HPD.Agent.ErrorHandling.StatedLimitParser.TryParseInputLimit(exception.Message)
                    : null
            };
        }

        public TimeSpan? GetRetryDelay(HPD.Agent.ErrorHandling.ProviderErrorDetails details, int attempt,
            TimeSpan initialDelay, double multiplier, TimeSpan maxDelay) => null;

        public bool RequiresSpecialHandling(HPD.Agent.ErrorHandling.ProviderErrorDetails details) => false;
    }

    private sealed class FakeCatalog(ModelDescriptor? answer) : IModelCatalogClient
    {
        private int _lookups;
        public int Lookups => _lookups;
        public bool Fails { get; set; }
        public ConcurrentQueue<ModelKey> Keys { get; } = new();

        public ValueTask<ModelDescriptor?> GetModelAsync(ModelKey model, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _lookups);
            Keys.Enqueue(model);
            if (Fails)
                throw new HttpRequestException("catalog unreachable");
            return ValueTask.FromResult(answer is null ? null : answer with { Key = model });
        }

        public async IAsyncEnumerable<ModelDescriptor> ListModelsAsync(
            ModelQuery query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            if (answer is not null && query.Matches(answer))
                yield return answer;
        }
    }

    private sealed class NativeTestProvider :
        IProvider,
        IProviderClientFactory<IChatClient>,
        IProviderClientFactory<IModelCatalogClient>
    {
        public FakeChatClient Chat { get; } = new();
        public ModelDescriptor? Native { get; init; }
        public bool ImplementsCatalog { get; init; } = true;
        public ConcurrentDictionary<ProviderClientFamily, int> Constructions { get; } = new();
        public ConcurrentDictionary<ProviderClientFamily, EffectiveProviderClientConfig> Configs { get; } = new();

        private ProviderClientFamily[] Families => ImplementsCatalog
            ? [ProviderClientFamily.Chat, ProviderClientFamily.ModelCatalog]
            : [ProviderClientFamily.Chat];

        public ProviderComposition Composition() =>
            ProviderComposition.Create([
                new ProviderManifestFragment(
                    [new Descriptor(Families)],
                    [new ProviderRuntimeFactoryRegistration("native-test", ["local"], Families, () => this)],
                    [],
                    [])
            ]);

        public string ProviderKey => "native-test";
        public string DisplayName => "Native test";

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
            ProviderClientCredentialBinding.ConstructionTime;

        ValueTask<ProviderClientConstruction<IChatClient>> IProviderClientFactory<IChatClient>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) =>
            Create<IChatClient>(context, Chat);

        ValueTask<ProviderClientConstruction<IModelCatalogClient>> IProviderClientFactory<IModelCatalogClient>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) =>
            Create<IModelCatalogClient>(context, new FakeCatalog(Native));

        private ValueTask<ProviderClientConstruction<TClient>> Create<TClient>(
            ProviderClientConstructionContext context,
            TClient client)
            where TClient : class
        {
            Constructions.AddOrUpdate(context.EffectiveConfig.Family, 1, static (_, count) => count + 1);
            Configs[context.EffectiveConfig.Family] = context.EffectiveConfig;
            return ValueTask.FromResult(new ProviderClientConstruction<TClient>
            {
                Client = client,
                Owner = ProviderClientConstructionUtilities.Own()
            });
        }

        public ProviderMetadata GetMetadata() => new()
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            Families = Descriptor.Describe(Families)
        };

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
            ProviderValidationResult.Success();

        public HPD.Agent.ErrorHandling.IProviderErrorHandler ErrorHandler { get; init; } =
            new HPD.Agent.ErrorHandling.GenericErrorHandler();

        public HPD.Agent.ErrorHandling.IProviderErrorHandler CreateErrorHandler() => ErrorHandler;

        private sealed class Descriptor(ProviderClientFamily[] families) : IProviderDescriptor
        {
            internal static IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Describe(
                ProviderClientFamily[] families) =>
                families.ToDictionary(family => family, family => new ProviderFamilyDescriptor
                {
                    Family = family,
                    Lifetime = ProviderFamilyLifetime.ReusableClient,
                    BindsModelToClient = family != ProviderClientFamily.ModelCatalog
                });

            public string ProviderKey => "native-test";
            public string DisplayName => "Native test";
            public Uri? DocumentationUri => null;
            public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families => Describe(families);
            public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends =>
                new Dictionary<string, ProviderBackendDescriptor>
                {
                    ["local"] = new()
                    {
                        BackendKey = "local",
                        IsDefault = true,
                        Families = Describe(families),
                        Authentication =
                        [
                            new ProviderAuthenticationDescriptor
                            {
                                Kind = ProviderAuthenticationKind.Anonymous,
                                IsDefault = true,
                                SupportedFamilies = families.ToHashSet()
                            }
                        ]
                    }
                };
            public IReadOnlyList<string> Aliases => [];
        }
    }
}
