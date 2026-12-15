using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using HPD.Agent.Providers.OpenAI;

namespace HPD.Agent.Providers.Tests;

/// <summary>The model catalog of the plain OpenAI API (<c>GET /v1/models</c>).</summary>
public sealed class OpenAIModelCatalogTests
{
    private static readonly TimeProvider Time = TimeProvider.System;

    // 1741478400 = 2025-03-09T00:00:00Z, 1693721698 = 2023-09-03T06:14:58Z.
    private const string List = """
        {
          "object": "list",
          "data": [
            { "id": "gpt-5", "object": "model", "created": 1741478400, "owned_by": "system" },
            { "id": "gpt-4-old", "object": "model", "created": 1693721698, "owned_by": "openai", "shutdown_date": "2026-03-26" },
            { "id": "text-embedding-3-small", "object": "model", "created": 1705948997, "owned_by": "system" }
          ]
        }
        """;

    [Fact]
    public async Task ParsesTheList_ListingEveryModelOrdered()
    {
        var server = new FakeServer().On("/v1/models", List);
        var catalog = Catalog(server);

        var all = await ToListAsync(catalog.ListModelsAsync(new ModelQuery()));
        var other = await ToListAsync(catalog.ListModelsAsync(new ModelQuery { ProviderKey = "groq" }));

        Assert.Equal(["gpt-4-old", "gpt-5", "text-embedding-3-small"], all.Select(static m => m.Key.ModelName));
        Assert.All(all, static m => Assert.Equal("openai", m.Key.ProviderKey));
        Assert.All(all, static m => Assert.Equal(m.Key.ModelName, m.DisplayName));
        Assert.Empty(other);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task GetModel_ById_DescribesTheModel_WithReportedAttribution()
    {
        var catalog = Catalog(new FakeServer().On("/v1/models", List));

        var model = await catalog.GetModelAsync(new ModelKey("openai", "platform", "gpt-5"));

        Assert.NotNull(model);
        Assert.Equal("gpt-5", model!.Key.ModelName);
        Assert.Equal("gpt-5", model.DisplayName);
        Assert.Equal("openai", model.Sources[ModelFieldPaths.DisplayName].SourceId);
        Assert.Equal(ModelFieldConfidence.Reported, model.Sources[ModelFieldPaths.DisplayName].Confidence);
        Assert.Null(await catalog.GetModelAsync(new ModelKey("openai", "platform", "missing")));
    }

    [Fact]
    public async Task MapsTheShutdownDate_WithTheCreatedDateAsTheRelease()
    {
        var catalog = Catalog(new FakeServer().On("/v1/models", List));

        var retiring = await catalog.GetModelAsync(new ModelKey("openai", "platform", "gpt-4-old"));
        var current = await catalog.GetModelAsync(new ModelKey("openai", "platform", "gpt-5"));

        Assert.Equal("2026-03-26", retiring!.Lifecycle!.ShutdownDate);
        Assert.Equal("2023-09-03", retiring.Lifecycle.ReleaseDate);
        Assert.Null(retiring.Lifecycle.Status);
        Assert.Equal("openai", retiring.Sources[ModelFieldPaths.ShutdownDate].SourceId);
        Assert.Equal(ModelFieldConfidence.Reported, retiring.Sources[ModelFieldPaths.ShutdownDate].Confidence);
        Assert.Equal("openai", retiring.Sources[ModelFieldPaths.ReleaseDate].SourceId);
        Assert.False(retiring.Sources.ContainsKey(ModelFieldPaths.Status));
        // Without a shutdown date the lifecycle stays unknown, so a fallback catalog's family and release date survive.
        Assert.Null(current!.Lifecycle);
    }

    [Fact]
    public async Task InventsNoLimitsCapabilitiesOrPrices()
    {
        var catalog = Catalog(new FakeServer().On("/v1/models", List));

        foreach (var model in await ToListAsync(catalog.ListModelsAsync(new ModelQuery())))
        {
            Assert.Null(model.Limits);
            Assert.Null(model.Capabilities);
            Assert.Null(model.Pricing);
            Assert.DoesNotContain(ModelFieldPaths.ContextWindow, model.Sources.Keys);
            Assert.DoesNotContain(ModelFieldPaths.OutputTokens, model.Sources.Keys);
        }
    }

    [Fact]
    public async Task ABadShutdownDate_IsNotTrusted()
    {
        const string body = """{"data":[{"id":"m","created":1741478400,"shutdown_date":"soon"}]}""";
        var catalog = Catalog(new FakeServer().On("/v1/models", body));

        Assert.Null((await catalog.GetModelAsync(new ModelKey("openai", "platform", "m")))!.Lifecycle);
    }

    [Fact]
    public async Task Ownership_OnlyTheOpenAIProviderKey_AndItsBackend()
    {
        var server = new FakeServer().On("/v1/models", List);
        var catalog = Catalog(server);

        Assert.Null(await catalog.GetModelAsync(new ModelKey("groq", "platform", "gpt-5")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("openrouter", "platform", "gpt-5")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("openai", "codex", "gpt-5")));
        Assert.Equal(0, server.Requests);
        Assert.NotNull(await catalog.GetModelAsync(new ModelKey("OpenAI", "platform", "gpt-5")));
    }

    [Fact]
    public async Task SendsTheApiKeyAsABearerCredential_AtTheConfiguredBaseUrl()
    {
        var server = new FakeServer().On("/gateway/v1/models", List);
        var http = new HttpClient(server);
        // The key is a throwaway test value; the provider sets this header from the resolved credential.
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-key-not-real");
        var catalog = new OpenAIModelCatalogClient(http, new Uri("https://proxy.example/gateway/v1/"), "platform", Time);

        Assert.NotNull(await catalog.GetModelAsync(new ModelKey("openai", "platform", "gpt-5")));

        Assert.Equal("Bearer test-key-not-real", server.LastAuthorization);
        Assert.Equal("proxy.example", server.LastHost);
    }

    [Fact]
    public async Task Cancellation_IsHonoured()
    {
        var catalog = Catalog(new FakeServer().On("/v1/models", List));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await catalog.GetModelAsync(new ModelKey("openai", "platform", "gpt-5"), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await ToListAsync(catalog.ListModelsAsync(new ModelQuery(), cancelled.Token)));
    }

    [Fact]
    public async Task Merge_KeepsModelsDevLimits_AndGainsTheShutdownDate()
    {
        var catalog = Catalog(new FakeServer().On("/v1/models", List));
        var key = new ModelKey("openai", "platform", "gpt-4-old");
        var native = await catalog.GetModelAsync(key);
        var modelsDev = new ModelDescriptor
        {
            Key = key,
            DisplayName = "GPT-4 (old)",
            Limits = new ModelLimits(128_000, null, 16_384),
            Pricing = new ModelPricing { Currency = "USD", InputPerMillion = 2.5m, OutputPerMillion = 10m },
            Lifecycle = new ModelLifecycle("gpt", "2023-06-13", null, false)
        }.Attribute("modelsdev", ModelFieldConfidence.Cataloged);

        var merged = ModelDescriptorMerge.Merge(key, declared: null, native, observed: null, fallback: modelsDev);

        Assert.Equal(128_000, merged.Limits!.ContextWindow);
        Assert.Equal(16_384, merged.Limits.OutputTokens);
        Assert.Equal("modelsdev", merged.Sources[ModelFieldPaths.ContextWindow].SourceId);
        Assert.Equal(2.5m, merged.Pricing!.InputPerMillion);
        // The lifecycle merges field by field: the native shutdown date and release date sit next to models.dev's
        // family and open-weights flag, each with its own source.
        Assert.Equal("2026-03-26", merged.Lifecycle!.ShutdownDate);
        Assert.Equal("2023-09-03", merged.Lifecycle.ReleaseDate);
        Assert.Equal("gpt", merged.Lifecycle.Family);
        Assert.False(merged.Lifecycle.OpenWeights);
        Assert.Null(merged.Lifecycle.Status);
        Assert.Equal("openai", merged.Sources[ModelFieldPaths.ShutdownDate].SourceId);
        Assert.Equal(ModelFieldConfidence.Reported, merged.Sources[ModelFieldPaths.ShutdownDate].Confidence);
        Assert.Equal("modelsdev", merged.Sources[ModelFieldPaths.Family].SourceId);
        Assert.Equal("modelsdev", merged.Sources[ModelFieldPaths.OpenWeights].SourceId);
        Assert.Equal(ModelFieldConfidence.Cataloged, merged.Sources[ModelFieldPaths.Family].Confidence);

        // A model with no shutdown date leaves models.dev's lifecycle untouched.
        var currentKey = new ModelKey("openai", "platform", "gpt-5");
        var current = ModelDescriptorMerge.Merge(
            currentKey, null, await catalog.GetModelAsync(currentKey), null, modelsDev with { Key = currentKey });
        Assert.Equal("gpt", current.Lifecycle!.Family);
        Assert.Equal(128_000, current.Limits!.ContextWindow);
    }

    [Fact]
    public void Merge_Lifecycle_ResolvesFieldByField_ByPrecedence()
    {
        var key = new ModelKey("openai", "platform", "m");
        var fallback = new ModelDescriptor
        {
            Key = key,
            Lifecycle = new ModelLifecycle("fam-fallback", "2020-01-01", "stable", true, "2030-01-01")
        }.Attribute("modelsdev", ModelFieldConfidence.Cataloged);
        var native = new ModelDescriptor
        {
            Key = key,
            Lifecycle = new ModelLifecycle(null, "2021-02-02", null, null, "2028-08-08")
        }.Attribute("openai", ModelFieldConfidence.Reported);
        var declared = new ModelDescriptor
        {
            Key = key,
            Lifecycle = new ModelLifecycle(null, null, "deprecated", null, "2027-07-07")
        }.Attribute(DeclaredModels.DeclaredSourceId, ModelFieldConfidence.Declared);

        var nativeOverFallback = ModelDescriptorMerge.Merge(key, null, native, null, fallback);
        Assert.Equal(new ModelLifecycle("fam-fallback", "2021-02-02", "stable", true, "2028-08-08"), nativeOverFallback.Lifecycle);
        Assert.Equal("modelsdev", nativeOverFallback.Sources[ModelFieldPaths.Family].SourceId);
        Assert.Equal("openai", nativeOverFallback.Sources[ModelFieldPaths.ReleaseDate].SourceId);
        Assert.Equal("modelsdev", nativeOverFallback.Sources[ModelFieldPaths.Status].SourceId);
        Assert.Equal("modelsdev", nativeOverFallback.Sources[ModelFieldPaths.OpenWeights].SourceId);
        Assert.Equal("openai", nativeOverFallback.Sources[ModelFieldPaths.ShutdownDate].SourceId);
        Assert.Equal(ModelFieldConfidence.Reported, nativeOverFallback.Sources[ModelFieldPaths.ShutdownDate].Confidence);

        var all = ModelDescriptorMerge.Merge(key, declared, native, null, fallback);
        Assert.Equal(new ModelLifecycle("fam-fallback", "2021-02-02", "deprecated", true, "2027-07-07"), all.Lifecycle);
        Assert.Equal(ModelFieldConfidence.Declared, all.Sources[ModelFieldPaths.ShutdownDate].Confidence);
        Assert.Equal(ModelFieldConfidence.Declared, all.Sources[ModelFieldPaths.Status].Confidence);
        Assert.Equal(ModelFieldConfidence.Reported, all.Sources[ModelFieldPaths.ReleaseDate].Confidence);
        Assert.Equal(ModelFieldConfidence.Cataloged, all.Sources[ModelFieldPaths.Family].Confidence);

        var none = ModelDescriptorMerge.Merge(key, null, null, null, null);
        Assert.Null(none.Lifecycle);
        Assert.DoesNotContain(none.Sources.Keys, static path => path.StartsWith("lifecycle.", StringComparison.Ordinal));
    }

    [Fact]
    public void Provider_DescribesItsCatalog_WhichNeedsNoModel()
    {
        var provider = new OpenAIProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("openai", "platform")).IsValid);
    }

    // Helpers ----------------------------------------------------------------------------------------------------

    private static OpenAIModelCatalogClient Catalog(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://api.openai.com/v1/"), "platform", Time);

    private static async Task<List<ModelDescriptor>> ToListAsync(IAsyncEnumerable<ModelDescriptor> models)
    {
        var list = new List<ModelDescriptor>();
        await foreach (var model in models)
            list.Add(model);
        return list;
    }

    private static EffectiveProviderClientConfig CatalogConfig(string provider, string backend)
    {
        var empty = new ProviderPayloadSnapshot { ContractId = "test", CanonicalPayload = [], Fingerprint = "test" };
        return new EffectiveProviderClientConfig
        {
            Provider = new ResolvedProviderSelection
            {
                Backend = new ProviderBackendIdentity(provider, backend),
                Authentication = new EffectiveProviderAuthentication
                {
                    Configuration = new ApiKeyProviderAuthentication { SecretKey = provider + ":ApiKey" },
                    Kind = ProviderAuthenticationKind.ApiKey,
                    StableReferenceIdentity = provider + ":ApiKey",
                    Scopes = []
                }
            },
            Family = ProviderClientFamily.ModelCatalog,
            CustomHeaders = ImmutableDictionary<string, string>.Empty,
            ProviderConfiguration = empty,
            FamilyOperation = empty,
            FamilyDefaults = new ProviderFamilyDefaultsSnapshot { OutputModalities = [], StopSequences = [] },
            Provenance = new ProviderConfigurationProvenance
            {
                Fields = ImmutableDictionary<string, ProviderConfigurationLayer>.Empty
            },
            ProviderManifestRevision = "test",
            ConstructionFingerprint = "test"
        };
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _routes = new();
        private int _requests;

        public int Requests => _requests;
        public string? LastAuthorization { get; private set; }
        public string? LastHost { get; private set; }

        public FakeServer On(string path, string body)
        {
            _routes[path] = body;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _requests);
            LastAuthorization = request.Headers.Authorization?.ToString();
            LastHost = request.RequestUri!.Host;
            if (request.Method != HttpMethod.Get || !_routes.TryGetValue(request.RequestUri.AbsolutePath, out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
