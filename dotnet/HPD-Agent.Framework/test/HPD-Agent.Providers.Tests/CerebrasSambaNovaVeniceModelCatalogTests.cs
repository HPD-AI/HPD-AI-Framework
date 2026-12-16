using System.Collections.Immutable;
using System.Net;
using System.Text;
using HPD.Agent.Providers.Cerebras;
using HPD.Agent.Providers.SambaNova;
using HPD.Agent.Providers.Venice;

namespace HPD.Agent.Providers.Tests;

/// <summary>The native model catalogs of Cerebras, SambaNova and Venice, read from trimmed real responses.</summary>
public sealed class CerebrasSambaNovaVeniceModelCatalogTests
{
    private static readonly TimeProvider Time = TimeProvider.System;

    // Cerebras ---------------------------------------------------------------------------------------------------

    private const string CerebrasList = """
        {"object":"list","data":[
         {"id":"gpt-oss-120b","object":"model","created":1754438400,"owned_by":"OpenAI","name":"OpenAI GPT OSS",
          "pricing":{"prompt":"0.00000035","completion":"0.00000075"},
          "capabilities":{"streaming":true,"function_calling":true,"structured_outputs":true,"vision":false,"tools":true,"reasoning":true},
          "architecture":{"modality":"text"},
          "limits":{"max_context_length":131072,"max_completion_tokens":40960},"deprecated":false,"preview":false},
         {"id":"inkling-2-small","object":"model","created":0,"name":"Inkling 2 Small",
          "pricing":{"prompt":"0","completion":"0"},
          "capabilities":{"function_calling":true,"vision":true,"reasoning":false},
          "architecture":{"modality":"text+vision"},
          "limits":{"max_context_length":65536,"max_completion_tokens":8192},"deprecated":false,"preview":true},
         {"id":"qwen-3.8-27b","object":"model","created":0,"name":"Qwen 3.8 27B",
          "pricing":{"prompt":"0.00000099","completion":"-1"},
          "capabilities":{"tools":true,"vision":false},
          "architecture":{"modality":"text"},
          "limits":{"max_context_length":32768},"deprecated":true,"preview":false}
        ]}
        """;

    [Fact]
    public async Task Cerebras_DescribesAModel_WithPricesPerMillion()
    {
        var server = new FakeServer().On("/public/v1/models", CerebrasList);
        var catalog = Cerebras(server);

        var model = await catalog.GetModelAsync(new ModelKey("cerebras", "platform", "gpt-oss-120b"));

        Assert.Equal("OpenAI GPT OSS", model!.DisplayName);
        Assert.Equal(new ModelLimits(131_072, null, 40_960), model.Limits);
        Assert.Equal(0.35m, model.Pricing!.InputPerMillion);
        Assert.Equal(0.75m, model.Pricing.OutputPerMillion);
        Assert.Equal("USD", model.Pricing.Currency);
        Assert.True(model.Capabilities!.Tools);
        Assert.True(model.Capabilities.Reasoning);
        Assert.True(model.Capabilities.StructuredOutput);
        Assert.Equal(["text"], model.Capabilities.InputModalities);
        Assert.Equal("2025-08-06", model.Lifecycle!.ReleaseDate);
        Assert.Null(model.Lifecycle.Status);
    }

    [Fact]
    public async Task Cerebras_ReportsPreviewDeprecatedAndUnknownValues()
    {
        var catalog = Cerebras(new FakeServer().On("/public/v1/models", CerebrasList));

        var preview = await catalog.GetModelAsync(new ModelKey("cerebras", "platform", "inkling-2-small"));
        var deprecated = await catalog.GetModelAsync(new ModelKey("cerebras", "platform", "qwen-3.8-27b"));

        Assert.Equal("preview", preview!.Lifecycle!.Status);
        Assert.Null(preview.Lifecycle.ReleaseDate);
        Assert.Equal(["text", "image"], preview.Capabilities!.InputModalities);
        Assert.Null(preview.Pricing);
        Assert.Equal("deprecated", deprecated!.Lifecycle!.Status);
        Assert.Equal(0.99m, deprecated.Pricing!.InputPerMillion);
        Assert.Null(deprecated.Pricing.OutputPerMillion);
    }

    [Fact]
    public async Task Cerebras_UnknownModelOrOtherProvider_IsNull_AndTheListIsCachedAndFiltered()
    {
        var server = new FakeServer().On("/public/v1/models", CerebrasList);
        var catalog = Cerebras(server);

        Assert.Null(await catalog.GetModelAsync(new ModelKey("cerebras", "platform", "nope")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("openrouter", "platform", "gpt-oss-120b")));
        var tools = await catalog.ListModelsAsync(new ModelQuery { Require = new() { Tools = true } }).ToListAsync();
        var all = await catalog.ListModelsAsync(new ModelQuery()).ToListAsync();

        Assert.Equal(["gpt-oss-120b", "inkling-2-small", "qwen-3.8-27b"], all.Select(static m => m.Key.ModelName));
        Assert.Equal(["gpt-oss-120b", "inkling-2-small", "qwen-3.8-27b"], tools.Select(static m => m.Key.ModelName));
        Assert.Empty(await catalog.ListModelsAsync(new ModelQuery { ProviderKey = "venice" }).ToListAsync());
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public void Cerebras_PublicRoute_UsesTheEndpointsHost()
    {
        Assert.Equal("https://api.cerebras.ai/public/v1/models",
            CerebrasModelCatalogClient.PublicRoute(new Uri("https://api.cerebras.ai/v1/")).AbsoluteUri);
        Assert.Equal("https://proxy.example:8443/gateway/public/v1/models",
            CerebrasModelCatalogClient.PublicRoute(new Uri("https://proxy.example:8443/gateway/v1/")).AbsoluteUri);
    }

    [Fact]
    public void Cerebras_DeclaresItsCatalog_WhichNeedsNoModel()
    {
        var provider = new CerebrasProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("cerebras", "platform")).IsValid);
    }

    private static CerebrasModelCatalogClient Cerebras(FakeServer server) =>
        new(new HttpClient(server), CerebrasModelCatalogClient.PublicRoute(new Uri("https://api.cerebras.ai/v1/")), "platform", Time);

    // SambaNova --------------------------------------------------------------------------------------------------

    private const string SambaNovaList = """
        {"object":"list","data":[
         {"context_length":1048576,"id":"GLM-5.3","max_completion_tokens":1048576,"object":"model","owned_by":"no-reply@sambanova.ai",
          "pricing":{"completion":"0.00000880","input_cache_read":"0.00000014","input_cache_write":"0.00000000","prompt":"0.00000280"},"sn_metadata":{}},
         {"context_length":1048576,"id":"MiniMax-M3.1-Flash","max_completion_tokens":65536,"object":"model","owned_by":"no-reply@sambanova.ai",
          "pricing":{"completion":"0.00000120","input_cache_read":"0.00000003","input_cache_write":"0.00000000","prompt":"0.00000030"},"sn_metadata":{}},
         {"context_length":8192,"id":"Free-Model","object":"model","pricing":{"completion":"bad","prompt":"-0.1"}}
        ]}
        """;

    [Fact]
    public async Task SambaNova_DescribesAModel_WithPricesPerMillion_AndTheCapKeptAsReported()
    {
        var catalog = SambaNova(new FakeServer().On("/v1/models", SambaNovaList));

        var model = await catalog.GetModelAsync(new ModelKey("sambanova", "platform", "GLM-5.3"));

        Assert.Equal(new ModelLimits(1_048_576, null, 1_048_576), model!.Limits);
        Assert.Equal(2.8m, model.Pricing!.InputPerMillion);
        Assert.Equal(8.8m, model.Pricing.OutputPerMillion);
        Assert.Equal(0.14m, model.Pricing.CacheReadPerMillion);
        Assert.Null(model.Pricing.CacheWritePerMillion);
        Assert.Equal("GLM-5.3", model.DisplayName);
        Assert.Equal(new ModelFieldSource("sambanova", ModelFieldConfidence.Reported, model.Sources[ModelFieldPaths.ContextWindow].ObservedAt),
            model.Sources[ModelFieldPaths.ContextWindow]);
    }

    [Fact]
    public async Task SambaNova_BadPricesAreNull_UnknownAndOtherProviderAreNull_ListFilters()
    {
        var server = new FakeServer().On("/v1/models", SambaNovaList);
        var catalog = SambaNova(server);

        var free = await catalog.GetModelAsync(new ModelKey("sambanova", "platform", "Free-Model"));
        Assert.Equal(8192, free!.Limits!.ContextWindow);
        Assert.Null(free.Pricing);
        Assert.Null(await catalog.GetModelAsync(new ModelKey("sambanova", "platform", "nope")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("venice", "platform", "GLM-5.3")));

        var all = await catalog.ListModelsAsync(new ModelQuery()).ToListAsync();
        Assert.Equal(["Free-Model", "GLM-5.3", "MiniMax-M3.1-Flash"], all.Select(static m => m.Key.ModelName));
        Assert.Empty(await catalog.ListModelsAsync(new ModelQuery { ProviderKey = "cerebras" }).ToListAsync());
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public void SambaNova_DeclaresItsCatalog_WhichNeedsNoModel()
    {
        var provider = new SambaNovaProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("sambanova", "platform")).IsValid);
    }

    private static SambaNovaModelCatalogClient SambaNova(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://api.sambanova.ai/v1/"), "platform", Time);

    // Venice -----------------------------------------------------------------------------------------------------

    private const string VeniceList = """
        {"object":"list","type":"text","data":[
         {"context_length":1000000,"created":1794268800,"id":"gemini-4-carbon","object":"model","owned_by":"venice.ai","type":"text",
          "model_spec":{
           "pricing":{"input":{"usd":5,"diem":5},"cache_input":{"usd":0.25,"diem":0.25},"output":{"usd":25,"diem":25}},
           "availableContextTokens":1000000,"maxCompletionTokens":65536,
           "capabilities":{"supportsAudioInput":true,"supportsFunctionCalling":true,"supportsReasoning":true,"supportsReasoningEffort":true,
             "reasoningEffortOptions":["low","medium","high"],"defaultReasoningEffort":"medium","supportsResponseSchema":true,
             "supportsVideoInput":true,"supportsVision":true},
           "name":"Gemini 4 Carbon","offline":false}},
         {"context_length":198000,"created":1764979200,"id":"claude-opus-4-5","object":"model","type":"text",
          "model_spec":{
           "pricing":{"input":{"usd":5,"diem":5},"cache_input":{"usd":0.5,"diem":0.5},"cache_write":{"usd":6.25,"diem":6.25},"output":{"usd":25,"diem":25}},
           "availableContextTokens":198000,"maxCompletionTokens":32768,
           "capabilities":{"supportsAudioInput":false,"supportsFunctionCalling":true,"supportsReasoning":true,"supportsReasoningEffort":false,
             "supportsResponseSchema":true,"supportsVideoInput":false,"supportsVision":true},
           "deprecation":{"autoRemap":true,"date":"2027-01-22T00:00:00.000Z","replacementModelId":"claude-opus-5-5"},
           "name":"Claude Opus 4.5","offline":false}},
         {"id":"old-model","object":"model","type":"text",
          "model_spec":{"availableContextTokens":8192,"capabilities":{"supportsFunctionCalling":false},"name":"Old","offline":true}}
        ]}
        """;

    [Fact]
    public async Task Venice_DescribesAModel_WithLimitsPricesCapabilitiesAndEfforts()
    {
        var server = new FakeServer().On("/api/v1/models", VeniceList);
        var catalog = Venice(server);

        var model = await catalog.GetModelAsync(new ModelKey("venice", "platform", "gemini-4-carbon"));

        Assert.Equal("Gemini 4 Carbon", model!.DisplayName);
        Assert.Equal(new ModelLimits(1_000_000, null, 65_536), model.Limits);
        Assert.Equal(5m, model.Pricing!.InputPerMillion);
        Assert.Equal(25m, model.Pricing.OutputPerMillion);
        Assert.Equal(0.25m, model.Pricing.CacheReadPerMillion);
        Assert.Null(model.Pricing.CacheWritePerMillion);
        Assert.True(model.Capabilities!.Tools);
        Assert.True(model.Capabilities.Reasoning);
        Assert.True(model.Capabilities.StructuredOutput);
        Assert.Equal(["low", "medium", "high"], model.Capabilities.ReasoningEfforts);
        Assert.Equal("medium", model.Capabilities.DefaultReasoningEffort);
        Assert.Equal(["text", "image", "audio", "video"], model.Capabilities.InputModalities);
        Assert.Null(model.Lifecycle!.Status);
        Assert.Contains("type=text", server.LastQuery);
    }

    [Fact]
    public async Task Venice_ReportsDeprecatedAndOfflineStatus_AndCacheWritePrice()
    {
        var catalog = Venice(new FakeServer().On("/api/v1/models", VeniceList));

        var deprecated = await catalog.GetModelAsync(new ModelKey("venice", "platform", "claude-opus-4-5"));
        var offline = await catalog.GetModelAsync(new ModelKey("venice", "platform", "old-model"));

        Assert.Equal("deprecated", deprecated!.Lifecycle!.Status);
        Assert.Equal("2027-01-22", deprecated.Lifecycle.ShutdownDate);
        Assert.Null(offline!.Lifecycle!.ShutdownDate);
        Assert.Equal(6.25m, deprecated.Pricing!.CacheWritePerMillion);
        Assert.Null(deprecated.Capabilities!.ReasoningEfforts);
        Assert.Equal("offline", offline.Lifecycle.Status);
        Assert.Null(offline.Pricing);
    }

    [Theory]
    [InlineData("2027-01-22T00:00:00.000Z", "2027-01-22")]
    [InlineData("2027-02-30T00:00:00.000Z", null)]
    [InlineData("soon", null)]
    public void Venice_KeepsAValidatedShutdownDate_AndStillMarksTheModelDeprecated(string date, string? expected)
    {
        var entry = System.Text.Json.Nodes.JsonNode.Parse(
            """{"id":"m","type":"text","model_spec":{"name":"M","deprecation":{"date":"@DATE@"}}}""".Replace("@DATE@", date))!;

        var model = Venice(new FakeServer()).Describe(new ModelKey("venice", "platform", "m"), entry);

        Assert.Equal("deprecated", model.Lifecycle!.Status);
        Assert.Equal(expected, model.Lifecycle.ShutdownDate);
    }

    [Fact]
    public async Task Venice_UnknownModelOrOtherProvider_IsNull_AndTheListIsCachedAndFiltered()
    {
        var server = new FakeServer().On("/api/v1/models", VeniceList);
        var catalog = Venice(server);

        Assert.Null(await catalog.GetModelAsync(new ModelKey("venice", "platform", "nope")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("sambanova", "platform", "gemini-4-carbon")));
        var tools = await catalog.ListModelsAsync(new ModelQuery { Require = new() { Tools = true } }).ToListAsync();

        Assert.Equal(["claude-opus-4-5", "gemini-4-carbon"], tools.Select(static m => m.Key.ModelName));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public void Venice_DeclaresItsCatalog_WhichNeedsNoModel()
    {
        var provider = new VeniceProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("venice", "platform")).IsValid);
    }

    [Fact]
    public async Task Venice_ReportsTheHigherRate_ChargedAboveALongContextThreshold()
    {
        // Trimmed from a real entry: past 256,000 tokens the rates triple.
        var server = new FakeServer().On("/api/v1/models", """
            {"data":[{"id":"qwen-3-7-plus","type":"text","created":1790000000,"model_spec":{
              "pricing":{"input":{"usd":0.5},"cache_input":{"usd":0.05},"cache_write":{"usd":0.625},"output":{"usd":2},
                "extended":{"context_token_threshold":256000,"input":{"usd":1.5},"output":{"usd":6},
                  "cache_input":{"usd":0.15},"cache_write":{"usd":1.875}}},
              "availableContextTokens":1000000,"maxCompletionTokens":65536,"capabilities":{},"name":"Qwen 3.7 Plus"}}]}
            """);

        var model = await Venice(server).GetModelAsync(new ModelKey("venice", "platform", "qwen-3-7-plus"));

        var tier = Assert.Single(model!.Pricing!.Tiers!);
        Assert.Equal(0.5m, model.Pricing.InputPerMillion);
        Assert.Equal("context", tier.Kind);
        Assert.Equal(256_000, tier.Threshold);
        Assert.Equal(1.5m, tier.InputPerMillion);
        Assert.Equal(6m, tier.OutputPerMillion);
        Assert.Equal(0.15m, tier.CacheReadPerMillion);
        Assert.Equal(1.875m, tier.CacheWritePerMillion);
    }

    [Fact]
    public async Task AModelOfAnotherBackend_IsNotDescribed_ByEitherLookupOrList()
    {
        var venice = Venice(new FakeServer().On("/api/v1/models", VeniceList));
        var cerebras = Cerebras(new FakeServer().On("/public/v1/models", CerebrasList));

        Assert.Null(await venice.GetModelAsync(new ModelKey("venice", "enterprise", "gemini-4-carbon")));
        Assert.Null(await cerebras.GetModelAsync(new ModelKey("cerebras", "enterprise", "gpt-oss-120b")));
        Assert.Empty(await venice.ListModelsAsync(new ModelQuery { BackendKey = "enterprise" }).ToListAsync());
    }

    private static VeniceModelCatalogClient Venice(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://api.venice.ai/api/v1/"), "platform", Time);

    // Fakes ------------------------------------------------------------------------------------------------------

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
        public string LastQuery { get; private set; } = "";

        public FakeServer On(string path, string body)
        {
            _routes[path] = body;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            var uri = request.RequestUri!;
            LastQuery = uri.Query;
            if (request.Method != HttpMethod.Get || !_routes.TryGetValue(uri.AbsolutePath, out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
