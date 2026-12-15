using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using HPD.Agent.Providers.GoogleAI;
using HPD.Agent.Providers.LMStudio;
using HPD.Agent.Providers.Ollama;
using HPD.Agent.Providers.OpenAI;
using HPD.Agent.Providers.OpenRouter;

namespace HPD.Agent.Providers.Tests;

/// <summary>The model catalogs that local servers and the Codex backend keep for themselves.</summary>
public sealed class NativeModelCatalogClientTests
{
    private static readonly TimeProvider Time = TimeProvider.System;

    // Ollama -----------------------------------------------------------------------------------------------------

    private const string OllamaShow = """
        {
          "parameters": "temperature 0.7\nnum_ctx 8192\nstop \"<|end|>\"",
          "details": { "family": "llama" },
          "model_info": { "general.architecture": "llama", "llama.context_length": 131072 },
          "capabilities": ["completion", "tools", "vision"]
        }
        """;

    [Fact]
    public async Task Ollama_UsesTheLoadedContext_OverTheModelfile_AndTheTrainedLength()
    {
        var server = new FakeServer()
            .On("POST", "/api/show", OllamaShow)
            .On("GET", "/api/ps", """{"models":[{"name":"llama3.2:3b","context_length":4096}]}""");
        var catalog = Ollama(server);

        var model = await catalog.GetModelAsync(new ModelKey("ollama", "local", "llama3.2:3b"));

        Assert.NotNull(model);
        Assert.Equal(4096, model!.Limits!.ContextWindow);
        Assert.True(model.Capabilities!.Tools);
        Assert.False(model.Capabilities.Reasoning);
        Assert.Equal(["text", "image"], model.Capabilities.InputModalities);
        Assert.Equal("llama", model.Lifecycle!.Family);
        Assert.Equal(new ModelFieldSource("ollama", ModelFieldConfidence.Reported, model.Sources[ModelFieldPaths.ContextWindow].ObservedAt),
            model.Sources[ModelFieldPaths.ContextWindow]);
        Assert.Contains("\"model\":\"llama3.2:3b\"", server.Bodies["/api/show"]);
    }

    [Fact]
    public async Task Ollama_WithoutALoadedModel_UsesTheModelfileContext_ThenTheTrainedLength()
    {
        var server = new FakeServer()
            .On("POST", "/api/show", OllamaShow)
            .On("GET", "/api/ps", """{"models":[]}""");
        Assert.Equal(8192, (await Ollama(server).GetModelAsync(new ModelKey("ollama", "local", "m")))!.Limits!.ContextWindow);

        var trained = new FakeServer()
            .On("POST", "/api/show", OllamaShow.Replace("num_ctx 8192\\n", ""))
            .On("GET", "/api/ps", HttpStatusCode.NotFound);
        Assert.Equal(131072, (await Ollama(trained).GetModelAsync(new ModelKey("ollama", "local", "m")))!.Limits!.ContextWindow);
    }

    [Fact]
    public async Task Ollama_AModelTheServerDoesNotHave_OrAnotherProvidersModel_IsUnknown()
    {
        var server = new FakeServer().On("POST", "/api/show", HttpStatusCode.NotFound);
        var catalog = Ollama(server);

        Assert.Null(await catalog.GetModelAsync(new ModelKey("ollama", "local", "missing")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("openai", "public", "gpt-5")));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task Ollama_ListsThePulledModels_ThatMatchTheQuery()
    {
        var server = new FakeServer()
            .On("GET", "/api/tags", """{"models":[{"name":"qwen3:8b"},{"name":"llama3.2:3b"}]}""")
            .On("POST", "/api/show", OllamaShow)
            .On("GET", "/api/ps", """{"models":[]}""");

        var all = await Ollama(server).ListModelsAsync(new ModelQuery()).ToListAsync();
        var none = await Ollama(server).ListModelsAsync(new ModelQuery { ProviderKey = "openai" }).ToListAsync();

        Assert.Equal(["llama3.2:3b", "qwen3:8b"], all.Select(static model => model.Key.ModelName));
        Assert.All(all, static model => Assert.Equal("local", model.Key.BackendKey));
        Assert.Empty(none);
    }

    [Theory]
    [InlineData("num_ctx 4096", 4096L)]
    [InlineData("stop \"x\"\n  num_ctx    32768  ", 32768L)]
    [InlineData("num_ctx_extra 9", null)]
    [InlineData("num_ctx 0", null)]
    [InlineData(null, null)]
    public void Ollama_ReadsANumericModelfileParameter(string? parameters, long? expected) =>
        Assert.Equal(expected, OllamaModelCatalogClient.Parameter(parameters, "num_ctx"));

    [Fact]
    public void Ollama_DescribesItsCatalog_WhichNeedsNoModel()
    {
        var provider = new OllamaProvider();
        Assert.True(provider.GetMetadata().Families.ContainsKey(ProviderClientFamily.ModelCatalog));
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
    }

    private static OllamaModelCatalogClient Ollama(FakeServer server) =>
        new(new HttpClient(server), new Uri("http://localhost:11434/"), "local", Time);

    // LM Studio --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task LMStudio_UsesTheLoadedContext_ElseTheMaximum()
    {
        var server = new FakeServer().On("GET", "/api/v0/models", """
            {"object":"list","data":[
              {"id":"qwen2-vl-7b","type":"vlm","arch":"qwen2_vl","state":"loaded","max_context_length":32768,"loaded_context_length":4096,"capabilities":["tool_use"]},
              {"id":"nomic-embed","type":"embeddings","state":"not-loaded","max_context_length":2048}
            ]}
            """);
        var catalog = LMStudio(server);

        var vision = await catalog.GetModelAsync(new ModelKey("lmstudio", "local", "qwen2-vl-7b"));
        var embedding = await catalog.GetModelAsync(new ModelKey("lmstudio", "local", "nomic-embed"));

        Assert.Equal(4096, vision!.Limits!.ContextWindow);
        Assert.True(vision.Capabilities!.Tools);
        Assert.Equal(["text", "image"], vision.Capabilities.InputModalities);
        Assert.Equal("qwen2_vl", vision.Lifecycle!.Family);
        Assert.Equal(2048, embedding!.Limits!.ContextWindow);
        Assert.Equal(["embedding"], embedding.Capabilities!.OutputModalities);
        Assert.Null(await catalog.GetModelAsync(new ModelKey("lmstudio", "local", "missing")));
    }

    [Fact]
    public async Task LMStudio_WithoutTheV0Route_ReadsTheV1Models()
    {
        var server = new FakeServer()
            .On("GET", "/api/v0/models", HttpStatusCode.NotFound)
            .On("GET", "/api/v1/models", """
                {"models":[{"type":"llm","key":"openai/gpt-oss-20b","display_name":"GPT OSS 20B","architecture":"gpt-oss",
                  "max_context_length":131072,"loaded_instances":[{"id":"x","config":{"context_length":16384}}],
                  "capabilities":{"vision":false,"trained_for_tool_use":true}}]}
                """);

        var models = await LMStudio(server).ListModelsAsync(new ModelQuery { Require = new() { Tools = true } }).ToListAsync();

        var model = Assert.Single(models);
        Assert.Equal("openai/gpt-oss-20b", model.Key.ModelName);
        Assert.Equal("GPT OSS 20B", model.DisplayName);
        Assert.Equal(16384, model.Limits!.ContextWindow);
        Assert.Equal(["text"], model.Capabilities!.InputModalities);
    }

    [Theory]
    [InlineData("http://localhost:1234/v1/", "http://localhost:1234/")]
    [InlineData("http://localhost:1234/v1", "http://localhost:1234/")]
    [InlineData("http://box:9000/lmstudio/v1/", "http://box:9000/lmstudio/")]
    [InlineData("http://box:9000/", "http://box:9000/")]
    public void LMStudio_ReadsItsRestApi_AtTheServerRoot(string endpoint, string root) =>
        Assert.Equal(new Uri(root), LMStudioModelCatalogClient.ServerRoot(new Uri(endpoint)));

    [Fact]
    public void LMStudio_DescribesItsCatalog_BesideChat()
    {
        var provider = new LMStudioProvider();
        Assert.True(provider.GetMetadata().Families.ContainsKey(ProviderClientFamily.Chat));
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
    }

    private static LMStudioModelCatalogClient LMStudio(FakeServer server) =>
        new(new HttpClient(server), new Uri("http://localhost:1234/"), "local", Time);

    // Codex ------------------------------------------------------------------------------------------------------

    private const string CodexModels = """
        {"models":[
          {"slug":"gpt-5.1-codex","display_name":"GPT-5.1 Codex","context_window":272000,
           "supported_reasoning_levels":[{"effort":"low","description":"Fast"},{"effort":"medium"},{"effort":"high"}],
           "default_reasoning_level":"medium","input_modalities":["text","image"]},
          {"slug":"gpt-5.1-codex-mini","context_window":272000,"supported_reasoning_levels":[]}
        ]}
        """;

    [Fact]
    public async Task Codex_ListsTheAccountsModels_ThroughASignedRequest_ThatReleasesItsCredential()
    {
        var endpoint = new Uri("https://chatgpt.com/backend-api/codex/models");
        var server = new FakeServer().On("GET", "/backend-api/codex/models", CodexModels);
        var credentials = new SigningCredentialSource();
        using var http = new HttpClient(new OpenAICodexModelCatalogClient.SigningHandler(
            new ProviderCredentialBindingContext.RequestTime(credentials, null!), endpoint) { InnerHandler = server });
        var catalog = new OpenAICodexModelCatalogClient(http, endpoint, "codex", Time);

        var model = await catalog.GetModelAsync(new ModelKey("openai", "codex", "gpt-5.1-codex"));
        var models = await catalog.ListModelsAsync(new ModelQuery { Require = new() { Reasoning = true } }).ToListAsync();

        Assert.Equal(272000, model!.Limits!.ContextWindow);
        Assert.Equal("GPT-5.1 Codex", model.DisplayName);
        Assert.Equal(["low", "medium", "high"], model.Capabilities!.ReasoningEfforts);
        Assert.Equal("medium", model.Capabilities.DefaultReasoningEffort);
        Assert.Equal(["text", "image"], model.Capabilities.InputModalities);
        Assert.Equal("openai-codex", model.Sources[ModelFieldPaths.ContextWindow].SourceId);
        Assert.Equal(["gpt-5.1-codex"], models.Select(static item => item.Key.ModelName));
        Assert.Equal("client_version=1.0.0", server.LastQuery.TrimStart('?'));
        Assert.Equal("signed", server.LastSignature);
        Assert.Equal(2, credentials.Acquisitions);
        Assert.Equal(2, credentials.Releases);
    }

    [Fact]
    public async Task Codex_DescribesNoModelOfAnotherBackend_AndSendsNothingElsewhere()
    {
        var endpoint = new Uri("https://chatgpt.com/backend-api/codex/models");
        var server = new FakeServer();
        var credentials = new SigningCredentialSource();
        using var http = new HttpClient(new OpenAICodexModelCatalogClient.SigningHandler(
            new ProviderCredentialBindingContext.RequestTime(credentials, null!), endpoint) { InnerHandler = server });
        var catalog = new OpenAICodexModelCatalogClient(http, endpoint, "codex", Time);

        Assert.Null(await catalog.GetModelAsync(new ModelKey("openai", "public", "gpt-5.1-codex")));
        Assert.Empty(await catalog.ListModelsAsync(new ModelQuery { BackendKey = "public" }).ToListAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            http.GetAsync("https://chatgpt.com/backend-api/codex/responses"));
        Assert.Equal(0, server.Requests);
        Assert.Equal(0, credentials.Acquisitions);
    }

    [Fact]
    public void Codex_DescribesItsCatalog_WhichNeedsNoModel()
    {
        var provider = new OpenAICodexProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
    }

    // OpenRouter -------------------------------------------------------------------------------------------------

    private const string OpenRouterModels = """
        {"data":[
          {"id":"anthropic/claude-sonnet-4.5","name":"Anthropic: Claude Sonnet 4.5","created":1759161676,"context_length":1000000,
           "architecture":{"input_modalities":["text","image","file"],"output_modalities":["text"]},
           "pricing":{"prompt":"0.000003","completion":"0.000015","internal_reasoning":"0","input_cache_read":"0.0000003","input_cache_write":"0.00000375"},
           "top_provider":{"context_length":1000000,"max_completion_tokens":64000},
           "supported_parameters":["tools","tool_choice","reasoning","temperature","structured_outputs"]},
          {"id":"old/retiring","name":"Retiring","created":1700000000,"expiration_date":"2027-02-03","context_length":8000,
           "pricing":{"prompt":"0.000001","completion":"0.000002"},"supported_parameters":[]},
          {"id":"openrouter/auto","name":"Auto Router","context_length":2000000,
           "architecture":{"input_modalities":["text"],"output_modalities":["text"]},
           "pricing":{"prompt":"-1","completion":"-1"},"supported_parameters":[]}
        ]}
        """;

    [Fact]
    public async Task OpenRouter_DescribesARoutedModel_WithLimitsPricesAndParameters()
    {
        var server = new FakeServer().On("GET", "/api/v1/models", OpenRouterModels);
        var catalog = OpenRouter(server);

        var model = await catalog.GetModelAsync(new ModelKey("openrouter", "platform", "anthropic/claude-sonnet-4.5"));

        Assert.Equal(new ModelLimits(1_000_000, null, 64_000), model!.Limits);
        Assert.Equal(3m, model.Pricing!.InputPerMillion);
        Assert.Equal(15m, model.Pricing.OutputPerMillion);
        Assert.Equal(0.3m, model.Pricing.CacheReadPerMillion);
        Assert.Equal(3.75m, model.Pricing.CacheWritePerMillion);
        Assert.Null(model.Pricing.ReasoningPerMillion);
        Assert.True(model.Capabilities!.Tools);
        Assert.True(model.Capabilities.Reasoning);
        Assert.True(model.Capabilities.StructuredOutput);
        Assert.True(model.Capabilities.Attachments);
        Assert.Equal("2025-09-29", model.Lifecycle!.ReleaseDate);
        Assert.Equal("Anthropic: Claude Sonnet 4.5", model.DisplayName);
        Assert.Equal("openrouter", model.Sources[ModelFieldPaths.Pricing].SourceId);
    }

    [Fact]
    public async Task OpenRouter_MapsTheExpirationDate_ToTheShutdownDate()
    {
        var catalog = OpenRouter(new FakeServer().On("GET", "/api/v1/models", OpenRouterModels));

        var retiring = await catalog.GetModelAsync(new ModelKey("openrouter", "platform", "old/retiring"));
        var current = await catalog.GetModelAsync(new ModelKey("openrouter", "platform", "anthropic/claude-sonnet-4.5"));

        Assert.Equal("2027-02-03", retiring!.Lifecycle!.ShutdownDate);
        Assert.Equal("deprecated", retiring.Lifecycle.Status);
        Assert.Equal("openrouter", retiring.Sources[ModelFieldPaths.ShutdownDate].SourceId);
        Assert.Null(current!.Lifecycle!.ShutdownDate);
    }

    [Fact]
    public async Task OpenRouter_ReadsTheListOnce_DescribesAVariantByItsBaseModel_AndLeavesOutRouterPrices()
    {
        var server = new FakeServer().On("GET", "/api/v1/models", OpenRouterModels);
        var catalog = OpenRouter(server);

        var nitro = await catalog.GetModelAsync(new ModelKey("openrouter", "platform", "anthropic/claude-sonnet-4.5:nitro"));
        var router = await catalog.GetModelAsync(new ModelKey("openrouter", "platform", "openrouter/auto"));
        var missing = await catalog.GetModelAsync(new ModelKey("openrouter", "platform", "nobody/nothing"));
        var tools = await catalog.ListModelsAsync(new ModelQuery { Require = new() { Tools = true } }).ToListAsync();

        Assert.Equal(1_000_000, nitro!.Limits!.ContextWindow);
        Assert.Equal("anthropic/claude-sonnet-4.5:nitro", nitro.Key.ModelName);
        Assert.Null(router!.Pricing);
        Assert.Null(missing);
        Assert.Equal(["anthropic/claude-sonnet-4.5"], tools.Select(static model => model.Key.ModelName));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public void OpenRouter_DescribesItsCatalog_WhichNeedsNoModel()
    {
        var provider = new OpenRouterProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("openrouter", "platform")).IsValid);
    }

    private static OpenRouterModelCatalogClient OpenRouter(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://openrouter.ai/api/v1/"), "platform", Time);

    // Google AI --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Gemini_ReportsItsInputAndOutputLimits_AndThinking()
    {
        var server = new FakeServer().On("GET", "/v1beta/models/gemini-2.5-pro", """
            {"name":"models/gemini-2.5-pro","displayName":"Gemini 2.5 Pro","inputTokenLimit":1048576,"outputTokenLimit":65536,
             "supportedGenerationMethods":["generateContent","countTokens"],"temperature":1,"thinking":true}
            """);
        var catalog = Gemini(server);

        var model = await catalog.GetModelAsync(new ModelKey("google-ai", "platform", "gemini-2.5-pro"));

        Assert.Equal(new ModelLimits(null, 1_048_576, 65_536), model!.Limits);
        Assert.Equal(1_048_576, model.Limits!.EffectiveInputTokens);
        Assert.True(model.Capabilities!.Reasoning);
        Assert.Equal("Gemini 2.5 Pro", model.DisplayName);
        Assert.Null(await catalog.GetModelAsync(new ModelKey("google-ai", "platform", "gemini-0")));
    }

    [Fact]
    public async Task Gemini_ListsEveryPage_AndMarksEmbeddingModels()
    {
        var server = new FakeServer()
            .On("GET", "/v1beta/models", request => request.Query.Contains("pageToken=next")
                ? """{"models":[{"name":"models/text-embedding-004","inputTokenLimit":2048,"supportedGenerationMethods":["embedContent"]}]}"""
                : """{"models":[{"name":"models/gemini-2.5-flash","inputTokenLimit":1048576,"thinking":true}],"nextPageToken":"next"}""");

        var models = await Gemini(server).ListModelsAsync(new ModelQuery()).ToListAsync();

        Assert.Equal(["gemini-2.5-flash", "text-embedding-004"], models.Select(static model => model.Key.ModelName));
        Assert.Equal(["embedding"], models[1].Capabilities!.OutputModalities);
        Assert.Equal(2, server.Requests);
    }

    [Theory]
    [InlineData(null, "v1beta", "https://generativelanguage.googleapis.com/v1beta/")]
    [InlineData("https://proxy.example/gemini", "v1", "https://proxy.example/gemini/v1/")]
    [InlineData("https://proxy.example/gemini/v1beta/", "v1beta", "https://proxy.example/gemini/v1beta/")]
    public void Gemini_ReadsTheCatalog_UnderTheConfiguredApiVersion(string? endpoint, string version, string root) =>
        Assert.Equal(new Uri(root), GoogleAIModelCatalogClient.ApiRoot(endpoint is null ? null : new Uri(endpoint), version));

    [Fact]
    public void Gemini_DescribesItsCatalog_WhichNeedsNoModel()
    {
        var provider = new GoogleAIProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("google-ai", "platform")).IsValid);
    }

    private static GoogleAIModelCatalogClient Gemini(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://generativelanguage.googleapis.com/v1beta/"), "platform", Time);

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

    // Fakes ------------------------------------------------------------------------------------------------------

    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly Dictionary<(string Method, string Path), (HttpStatusCode Status, Func<Uri, string>? Body)> _routes = new();
        private int _requests;

        public int Requests => _requests;
        public ConcurrentDictionary<string, string> Bodies { get; } = new();
        public string LastQuery { get; private set; } = "";
        public string? LastSignature { get; private set; }

        public FakeServer On(string method, string path, string body)
        {
            _routes[(method, path)] = (HttpStatusCode.OK, _ => body);
            return this;
        }

        public FakeServer On(string method, string path, Func<Uri, string> body)
        {
            _routes[(method, path)] = (HttpStatusCode.OK, body);
            return this;
        }

        public FakeServer On(string method, string path, HttpStatusCode status)
        {
            _routes[(method, path)] = (status, null);
            return this;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            var uri = request.RequestUri!;
            LastQuery = uri.Query;
            LastSignature = request.Headers.TryGetValues("X-Fixture", out var values) ? values.Single() : null;
            if (request.Content is not null)
                Bodies[uri.AbsolutePath] = await request.Content.ReadAsStringAsync(cancellationToken);
            if (!_routes.TryGetValue((request.Method.Method, uri.AbsolutePath), out var route))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return new HttpResponseMessage(route.Status)
            {
                Content = route.Body is null ? null : new StringContent(route.Body(uri), Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class SigningCredentialSource : IProviderCredentialSource
    {
        private int _acquisitions, _releases;
        public int Acquisitions => _acquisitions;
        public int Releases => _releases;

        public ValueTask<ProviderCredentialPlan> PrepareAsync(ProviderCredentialRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask<IProviderCredentialLease> AcquireAsync(ProviderCredentialPlan plan, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _acquisitions);
            return ValueTask.FromResult<IProviderCredentialLease>(new Lease(this));
        }

        private sealed class Lease(SigningCredentialSource owner) : IProviderCredentialLease, IProviderRequestSignerLease, IProviderRequestSigner
        {
            public ProviderCredential Credential => new ProviderCredential.SignedRequest(this);
            public ProviderCredentialIdentity Identity => throw new NotSupportedException();
            public ProviderCredentialGeneration Generation => default;
            public DateTimeOffset? ExpiresAt => null;
            public CancellationToken RotationToken => default;
            public IProviderRequestSigner Signer => this;

            public ValueTask SignAsync(HttpRequestMessage request, CancellationToken cancellationToken = default)
            {
                request.Headers.Add("X-Fixture", "signed");
                return ValueTask.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref owner._releases);
                return ValueTask.CompletedTask;
            }
        }
    }
}
