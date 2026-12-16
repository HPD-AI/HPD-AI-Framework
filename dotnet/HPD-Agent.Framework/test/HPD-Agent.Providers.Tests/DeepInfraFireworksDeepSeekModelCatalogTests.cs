using System.Collections.Immutable;
using System.Net;
using System.Text;
using HPD.Agent.Providers.DeepInfra;
using HPD.Agent.Providers.DeepSeek;
using HPD.Agent.Providers.Fireworks;

namespace HPD.Agent.Providers.Tests;

/// <summary>The model catalogs of DeepInfra, Fireworks AI and DeepSeek.</summary>
public sealed class DeepInfraFireworksDeepSeekModelCatalogTests
{
    private static readonly TimeProvider Time = TimeProvider.System;

    // DeepInfra --------------------------------------------------------------------------------------------------

    // Trimmed entries of the real /models/list response.
    private const string DeepInfraModels = """
        [
         {"model_name":"moonshotai/Kimi-K2.6","type":"text-generation","reported_type":"text-generation","description":"Kimi K2.6","tags":["openai","json","reasoning","tools","structured-output","can-disable-reasoning","multimodal","priority","flex","cc-native","featured"],"pricing":{"type":"tokens","cents_per_input_token":7.5e-05,"cents_per_output_token":0.00035,"rate_per_input_token_cached":0.2,"rate_per_service_tier_priority":1.5,"rate_per_service_tier_flex":0.8},"max_tokens":262144,"quantization":"fp4","create_ts":"2026-04-21T03:13:29+00:00","private":0,"is_partner":false,"zdr":true},
         {"model_name":"openai/gpt-oss-120b-Turbo","type":"text-generation","reported_type":"text-generation","description":"","tags":["openai","tools","reasoning","json","structured-output","flex"],"pricing":{"type":"tokens","cents_per_input_token":1.5e-05,"cents_per_output_token":6e-05,"rate_per_service_tier_flex":0.8},"max_tokens":131072,"replaced_by":"openai/gpt-oss-120b","deprecated":1792471276,"quantization":"bfloat16","create_ts":"2025-09-29T23:15:23+00:00","private":0,"is_partner":false,"zdr":true},
         {"model_name":"anthropic/claude-sonnet-5","type":"text-generation","reported_type":"text-generation","description":"Claude Sonnet 5","tags":["ocr","reasoning","openai","no-free-anon","tools","multimodal","structured-output","json","cc-native"],"pricing":{"type":"tokens","cents_per_input_token":0.0003,"cents_per_output_token":0.0015},"max_tokens":1000000,"create_ts":"2026-07-06T15:40:34+00:00","private":0,"is_partner":true,"zdr":false},
         {"model_name":"sentence-transformers/all-MiniLM-L6-v2","type":"embeddings","reported_type":"embeddings","description":"Sentence model","tags":["openai","priority"],"pricing":{"type":"input_tokens","cents_per_input_token":5e-07},"max_tokens":512,"create_ts":"2023-03-22T09:49:10+00:00","private":0,"is_partner":false,"zdr":true}
        ]
        """;

    [Fact]
    public async Task DeepInfra_DescribesAChatModel_WithContextPricesAndTags()
    {
        var server = new FakeServer().On("GET", "/models/list", _ => DeepInfraModels);
        var catalog = DeepInfra(server);

        var model = await catalog.GetModelAsync(new ModelKey("deepinfra", "platform", "moonshotai/Kimi-K2.6"));

        Assert.NotNull(model);
        Assert.Equal("moonshotai/Kimi-K2.6", model!.DisplayName);
        Assert.Equal(262144, model.Limits!.ContextWindow);
        Assert.Null(model.Limits.OutputTokens);
        Assert.True(model.Capabilities!.Tools);
        Assert.True(model.Capabilities.Reasoning);
        Assert.True(model.Capabilities.StructuredOutput);
        Assert.True(model.Capabilities.Attachments);
        Assert.Equal(["text"], model.Capabilities.OutputModalities);
        Assert.Equal("USD", model.Pricing!.Currency);
        Assert.Equal(0.75m, model.Pricing.InputPerMillion);
        Assert.Equal(3.5m, model.Pricing.OutputPerMillion);
        Assert.Equal("2026-04-21", model.Lifecycle!.ReleaseDate);
        Assert.Null(model.Lifecycle.Status);
        Assert.Equal("deepinfra", model.Sources[ModelFieldPaths.ContextWindow].SourceId);
        Assert.Equal(ModelFieldConfidence.Reported, model.Sources[ModelFieldPaths.ContextWindow].Confidence);
    }

    [Fact]
    public async Task DeepInfra_MarksADeprecatedModel_AndReadsTheListOnce()
    {
        var server = new FakeServer().On("GET", "/models/list", _ => DeepInfraModels);
        var catalog = DeepInfra(server);

        var turbo = await catalog.GetModelAsync(new ModelKey("deepinfra", "platform", "openai/gpt-oss-120b-Turbo"));
        var sonnet = await catalog.GetModelAsync(new ModelKey("deepinfra", "platform", "anthropic/claude-sonnet-5"));

        Assert.Equal("deprecated", turbo!.Lifecycle!.Status);
        Assert.Equal(0.15m, turbo.Pricing!.InputPerMillion);
        Assert.Equal(0.6m, turbo.Pricing.OutputPerMillion);
        Assert.Equal(3m, sonnet!.Pricing!.InputPerMillion);
        Assert.Equal(15m, sonnet.Pricing.OutputPerMillion);
        Assert.Equal(1_000_000, sonnet.Limits!.ContextWindow);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task DeepInfra_ReturnsNull_ForAnUnknownModel_OrAnotherProvider()
    {
        var catalog = DeepInfra(new FakeServer().On("GET", "/models/list", _ => DeepInfraModels));

        Assert.Null(await catalog.GetModelAsync(new ModelKey("deepinfra", "platform", "nobody/nothing")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("openrouter", "platform", "moonshotai/Kimi-K2.6")));
    }

    [Fact]
    public async Task DeepInfra_Lists_OnlyTextGenerationModels_AndHonoursTheQuery()
    {
        var catalog = DeepInfra(new FakeServer().On("GET", "/models/list", _ => DeepInfraModels));

        var all = await ToListAsync(catalog.ListModelsAsync(new ModelQuery()));
        var attachments = await ToListAsync(catalog.ListModelsAsync(
            new ModelQuery { Require = new ModelCapabilityFilter { Attachments = true } }));
        var search = await ToListAsync(catalog.ListModelsAsync(new ModelQuery { Search = "gpt-oss" }));
        var other = await ToListAsync(catalog.ListModelsAsync(new ModelQuery { ProviderKey = "openrouter" }));

        Assert.Equal(new[] { "anthropic/claude-sonnet-5", "moonshotai/Kimi-K2.6", "openai/gpt-oss-120b-Turbo" }, all.Select(static model => model.Key.ModelName));
        Assert.Equal(new[] { "anthropic/claude-sonnet-5", "moonshotai/Kimi-K2.6" }, attachments.Select(static model => model.Key.ModelName));
        Assert.Equal(new[] { "openai/gpt-oss-120b-Turbo" }, search.Select(static model => model.Key.ModelName));
        Assert.Empty(other);
    }

    [Fact]
    public async Task DeepInfra_ReadsTheNativeRoute_AtTheHostRoot()
    {
        var server = new FakeServer().On("GET", "/models/list", _ => DeepInfraModels);
        var catalog = new DeepInfraModelCatalogClient(
            new HttpClient(server), DeepInfraModelCatalogClient.NativeRoot(new Uri("https://api.deepinfra.com/v1/openai/")), "platform", Time);

        await catalog.GetModelAsync(new ModelKey("deepinfra", "platform", "x"));

        Assert.Equal("https://api.deepinfra.com/models/list", server.LastUri);
    }

    [Fact]
    public void DeepInfra_DescribesItsCatalog_WhichNeedsNoModel()
    {
        var provider = new DeepInfraProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.GetMetadata().Families.ContainsKey(ProviderClientFamily.Chat));
        Assert.True(provider.ValidateConfiguration(CatalogConfig("deepinfra", "platform")).IsValid);
    }

    private static DeepInfraModelCatalogClient DeepInfra(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://api.deepinfra.com/"), "platform", Time);

    // Fireworks --------------------------------------------------------------------------------------------------

    private const string FireworksPageOne = """
        {"models":[
          {"name":"accounts/fireworks/models/llama-v3p3-70b-instruct","displayName":"Llama 3.3 70B Instruct","state":"READY",
           "createTime":"2024-12-06T18:00:00Z","contextLength":131072,"supportsImageInput":false,"supportsTools":true,"supportsServerless":true},
          {"name":"accounts/fireworks/models/qwen2p5-vl-32b-instruct","displayName":"Qwen2.5 VL 32B Instruct",
           "contextLength":128000,"supportsImageInput":true,"supportsTools":false,
           "deprecationDate":{"year":2027,"month":3,"day":1}}
        ],"nextPageToken":"page two/==","totalSize":3}
        """;

    private const string FireworksPageTwo = """
        {"models":[{"name":"accounts/fireworks/models/deepseek-v3","displayName":"DeepSeek V3","contextLength":163840,"supportsTools":true}],
         "nextPageToken":"","totalSize":3}
        """;

    private static FakeServer FireworksServer() => new FakeServer().On("GET", "/v1/accounts/fireworks/models", uri =>
        uri.Query.Contains("pageToken=page%20two%2F%3D%3D", StringComparison.Ordinal) ? FireworksPageTwo : FireworksPageOne);

    [Fact]
    public async Task Fireworks_DescribesAModel_WithContextToolsAndImageInput()
    {
        var catalog = Fireworks(FireworksServer());

        var model = await catalog.GetModelAsync(
            new ModelKey("fireworks", "platform", "accounts/fireworks/models/llama-v3p3-70b-instruct"));

        Assert.NotNull(model);
        Assert.Equal("Llama 3.3 70B Instruct", model!.DisplayName);
        Assert.Equal(131072, model.Limits!.ContextWindow);
        Assert.True(model.Capabilities!.Tools);
        Assert.False(model.Capabilities.Attachments);
        Assert.Null(model.Pricing);
        Assert.Equal("2024-12-06", model.Lifecycle!.ReleaseDate);
        Assert.Null(model.Lifecycle.Status);
        Assert.Equal("fireworks", model.Sources[ModelFieldPaths.ContextWindow].SourceId);
    }

    [Fact]
    public async Task Fireworks_FollowsEveryPage_AndMarksADeprecatedModel()
    {
        var server = FireworksServer();
        var catalog = Fireworks(server);

        var all = await ToListAsync(catalog.ListModelsAsync(new ModelQuery()));
        var vision = await catalog.GetModelAsync(new ModelKey("fireworks", "platform", "qwen2p5-vl-32b-instruct"));

        Assert.Equal(3, all.Count);
        Assert.Contains(all, static model => model.Key.ModelName == "accounts/fireworks/models/deepseek-v3");
        Assert.Equal(2, server.Requests);
        Assert.Contains("pageSize=200", server.FirstQuery);
        Assert.Equal("deprecated", vision!.Lifecycle!.Status);
        Assert.Equal("2027-03-01", vision.Lifecycle.ShutdownDate);
        Assert.True(vision.Capabilities!.Attachments);
        Assert.False(vision.Capabilities.Tools);
    }

    [Theory]
    [InlineData(2027, 3, 1, "2027-03-01")]
    [InlineData(2027, 2, 30, null)]
    [InlineData(2027, 13, 1, null)]
    public void Fireworks_KeepsAValidatedShutdownDate_AndStillMarksTheModelDeprecated(int year, int month, int day, string? expected)
    {
        var entry = System.Text.Json.Nodes.JsonNode.Parse(
            """{"name":"accounts/fireworks/models/m","deprecationDate":{"year":@Y@,"month":@M@,"day":@D@}}""".Replace("@Y@", year.ToString()).Replace("@M@", month.ToString()).Replace("@D@", day.ToString()))!;

        var model = Fireworks(new FakeServer()).Describe(new ModelKey("fireworks", "platform", "m"), entry);

        Assert.Equal("deprecated", model.Lifecycle!.Status);
        Assert.Equal(expected, model.Lifecycle.ShutdownDate);
    }

    [Fact]
    public async Task Fireworks_ReturnsNull_ForAnUnknownModel_OrAnotherProvider_AndFilters()
    {
        var catalog = Fireworks(FireworksServer());

        Assert.Null(await catalog.GetModelAsync(new ModelKey("fireworks", "platform", "accounts/fireworks/models/nope")));
        Assert.Null(await catalog.GetModelAsync(
            new ModelKey("deepinfra", "platform", "accounts/fireworks/models/deepseek-v3")));
        var tools = await ToListAsync(catalog.ListModelsAsync(
            new ModelQuery { Require = new ModelCapabilityFilter { Tools = true } }));
        Assert.Equal(2, tools.Count);
        Assert.Empty(await ToListAsync(catalog.ListModelsAsync(new ModelQuery { BackendKey = "other" })));
    }

    [Fact]
    public void Fireworks_ReadsTheNativeRoute_AtTheHostRoot_AndDescribesItsCatalog()
    {
        Assert.Equal(
            "https://api.fireworks.ai/",
            FireworksModelCatalogClient.NativeRoot(new Uri("https://api.fireworks.ai/inference/v1/")).AbsoluteUri);
        Assert.Equal(
            "https://gw.example/team/",
            FireworksModelCatalogClient.NativeRoot(new Uri("https://gw.example/team/inference/v1/")).AbsoluteUri);
        Assert.Equal(
            "https://api.deepinfra.com/",
            DeepInfraModelCatalogClient.NativeRoot(new Uri("https://api.deepinfra.com/v1/openai/")).AbsoluteUri);
        Assert.Equal(
            "https://gw.example/di/",
            DeepInfraModelCatalogClient.NativeRoot(new Uri("https://gw.example/di/v1/openai")).AbsoluteUri);
        var provider = new FireworksProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("fireworks", "platform")).IsValid);
    }

    private static FireworksModelCatalogClient Fireworks(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://api.fireworks.ai/"), "platform", Time);

    // DeepSeek ---------------------------------------------------------------------------------------------------

    private const string DeepSeekModels = """
        {"object":"list","data":[
          {"id":"deepseek-v4-pro","object":"model","owned_by":"deepseek","name":"DeepSeek-V4-Pro","context_window":1048576,
           "max_output_tokens":393216,"input_modalities":["text"],"output_modalities":["text"],
           "effort":{"supported_levels":["low","high","max"],"default_level":"high"}},
          {"id":"deepseek-v4-flash","object":"model","owned_by":"deepseek","name":"DeepSeek-V4-Flash","context_window":1048576,
           "max_output_tokens":393216,"input_modalities":["text"],"output_modalities":["text"]}
        ]}
        """;

    [Fact]
    public async Task DeepSeek_DescribesAModel_WithLimitsModalitiesAndEfforts()
    {
        var server = new FakeServer().On("GET", "/v1/models", _ => DeepSeekModels);
        var catalog = DeepSeek(server);

        var model = await catalog.GetModelAsync(new ModelKey("deepseek", "platform", "deepseek-v4-pro"));

        Assert.NotNull(model);
        Assert.Equal("DeepSeek-V4-Pro", model!.DisplayName);
        Assert.Equal(1048576, model.Limits!.ContextWindow);
        Assert.Equal(393216, model.Limits.OutputTokens);
        Assert.Equal(["text"], model.Capabilities!.InputModalities);
        Assert.Equal(["text"], model.Capabilities.OutputModalities);
        Assert.Equal(["low", "high", "max"], model.Capabilities.ReasoningEfforts);
        Assert.Equal("high", model.Capabilities.DefaultReasoningEffort);
        Assert.Null(model.Pricing);
        Assert.Equal("deepseek", model.Sources[ModelFieldPaths.OutputTokens].SourceId);
    }

    [Fact]
    public async Task DeepSeek_ReturnsNull_ForAnUnknownModel_OrAnotherProvider_AndFilters()
    {
        var server = new FakeServer().On("GET", "/v1/models", _ => DeepSeekModels);
        var catalog = DeepSeek(server);

        Assert.Null(await catalog.GetModelAsync(new ModelKey("deepseek", "platform", "deepseek-v9")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("openrouter", "platform", "deepseek-v4-pro")));
        var all = await ToListAsync(catalog.ListModelsAsync(new ModelQuery()));
        var flash = await ToListAsync(catalog.ListModelsAsync(new ModelQuery { Search = "flash" }));
        Assert.Equal(new[] { "deepseek-v4-flash", "deepseek-v4-pro" }, all.Select(static model => model.Key.ModelName));
        Assert.Equal(new[] { "deepseek-v4-flash" }, flash.Select(static model => model.Key.ModelName));
        Assert.Null(flash[0].Capabilities!.ReasoningEfforts);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public void DeepSeek_DescribesItsCatalog_WhichNeedsNoModel()
    {
        var provider = new DeepSeekProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.GetMetadata().Families.ContainsKey(ProviderClientFamily.Chat));
        Assert.True(provider.ValidateConfiguration(CatalogConfig("deepseek", "platform")).IsValid);
    }

    private static DeepSeekModelCatalogClient DeepSeek(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://api.deepseek.com/v1/"), "platform", Time);

    // Helpers ----------------------------------------------------------------------------------------------------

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
        private readonly Dictionary<(string Method, string Path), Func<Uri, string>> _routes = new();
        private int _requests;

        public int Requests => _requests;
        public string LastUri { get; private set; } = "";
        public string FirstQuery { get; private set; } = "";

        public FakeServer On(string method, string path, Func<Uri, string> body)
        {
            _routes[(method, path)] = body;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (Interlocked.Increment(ref _requests) == 1)
                FirstQuery = uri.Query;
            LastUri = uri.GetLeftPart(UriPartial.Path);
            if (!_routes.TryGetValue((request.Method.Method, uri.AbsolutePath), out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body(uri), Encoding.UTF8, "application/json")
            });
        }
    }
}
