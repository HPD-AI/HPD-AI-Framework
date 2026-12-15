using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Text;
using HPD.Agent.Providers.Groq;
using HPD.Agent.Providers.HuggingFace;
using HPD.Agent.Providers.Xai;

namespace HPD.Agent.Providers.Tests;

/// <summary>The model catalogs of the Hugging Face router, xAI and Groq.</summary>
public sealed class HuggingFaceXaiGroqModelCatalogTests
{
    private static readonly TimeProvider Time = TimeProvider.System;

    // Hugging Face -----------------------------------------------------------------------------------------------

    private const string HuggingFaceList = """
        {
          "object": "list",
          "data": [
            {
              "id": "deepseek-ai/DeepSeek-V4.1-Flash-1214",
              "object": "model",
              "created": 1797090056,
              "owned_by": "deepseek-ai",
              "architecture": { "input_modalities": ["text", "image"], "output_modalities": ["text"] },
              "reasoning": { "mandatory": false, "default_enabled": true, "supported_efforts": ["max", "high", "low", "none"], "default_effort": "high" },
              "providers": [
                {
                  "provider": "baseten", "status": "live", "context_length": 1048576, "max_completion_tokens": 262144,
                  "supports_tools": true, "supports_structured_output": false,
                  "pricing": { "input": 0.3, "output": 1.2, "input_cache_read": 0.007 }
                },
                {
                  "provider": "cohere", "status": "live", "context_length": 524288, "max_completion_tokens": 393216,
                  "supports_tools": true, "supports_structured_output": true,
                  "pricing": { "input": 0.1, "output": 0.5, "input_cache_read": 0.0025 }
                },
                {
                  "provider": "broken", "status": "error", "context_length": 1000, "max_completion_tokens": 10,
                  "supports_tools": false, "supports_structured_output": false,
                  "pricing": { "input": 99, "output": 99 }
                }
              ]
            },
            {
              "id": "acme/Dead-Model",
              "object": "model",
              "created": 1700000000,
              "architecture": { "input_modalities": ["text"], "output_modalities": ["text"] },
              "providers": [ { "provider": "broken", "status": "error", "context_length": 1000 } ]
            },
            {
              "id": "acme/Free-Chat",
              "object": "model",
              "created": 1700000000,
              "architecture": { "input_modalities": ["text"], "output_modalities": ["text"] },
              "providers": [ { "provider": "p", "status": "live", "context_length": 8192, "supports_tools": true } ]
            }
          ]
        }
        """;

    [Fact]
    public async Task HuggingFace_DescribesAModel_ByItsLiveProviders()
    {
        var catalog = HuggingFace(new FakeServer().On("GET", "/v1/models", HuggingFaceList));

        var model = await catalog.GetModelAsync(new ModelKey("huggingface", "platform", "deepseek-ai/DeepSeek-V4.1-Flash-1214"));

        Assert.NotNull(model);
        // The error provider (1000 tokens, $99) is ignored; the smallest live limits win.
        Assert.Equal(524288, model!.Limits!.ContextWindow);
        Assert.Equal(262144, model.Limits.OutputTokens);
        // Tools: both live providers; structured output: only one of them.
        Assert.True(model.Capabilities!.Tools);
        Assert.False(model.Capabilities.StructuredOutput);
        Assert.True(model.Capabilities.Reasoning);
        Assert.Equal(["max", "high", "low"], model.Capabilities.ReasoningEfforts);
        Assert.Equal("high", model.Capabilities.DefaultReasoningEffort);
        Assert.Equal(["text", "image"], model.Capabilities.InputModalities);
        Assert.Equal(["text"], model.Capabilities.OutputModalities);
        // The most expensive live provider (baseten) sets the price.
        Assert.Equal("USD", model.Pricing!.Currency);
        Assert.Equal(0.3m, model.Pricing.InputPerMillion);
        Assert.Equal(1.2m, model.Pricing.OutputPerMillion);
        Assert.Equal(0.007m, model.Pricing.CacheReadPerMillion);
        Assert.Equal("2026-12-12", model.Lifecycle!.ReleaseDate);
        Assert.Equal("huggingface", model.Sources[ModelFieldPaths.ContextWindow].SourceId);
    }

    [Fact]
    public async Task HuggingFace_ARoutingSuffix_IsDescribedByTheBaseModel()
    {
        var catalog = HuggingFace(new FakeServer().On("GET", "/v1/models", HuggingFaceList));

        var model = await catalog.GetModelAsync(new ModelKey("huggingface", "platform", "acme/Free-Chat:fastest"));

        Assert.Equal(8192, model!.Limits!.ContextWindow);
        Assert.Equal("acme/Free-Chat:fastest", model.Key.ModelName);
        Assert.Null(model.Pricing);
        Assert.Null(model.Limits.OutputTokens);
    }

    [Fact]
    public async Task HuggingFace_AModelWithNoLiveProvider_HasOnlyItsModalities()
    {
        var catalog = HuggingFace(new FakeServer().On("GET", "/v1/models", HuggingFaceList));

        var model = await catalog.GetModelAsync(new ModelKey("huggingface", "platform", "acme/Dead-Model"));

        Assert.NotNull(model);
        Assert.Null(model!.Limits);
        Assert.Null(model.Pricing);
        Assert.Null(model.Capabilities!.Tools);
        Assert.Equal(["text"], model.Capabilities.InputModalities);
    }

    [Fact]
    public async Task HuggingFace_UnknownOrForeignModels_AreNull_AndListingHonoursTheQuery()
    {
        var server = new FakeServer().On("GET", "/v1/models", HuggingFaceList);
        var catalog = HuggingFace(server);

        Assert.Null(await catalog.GetModelAsync(new ModelKey("huggingface", "platform", "nobody/nothing")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("openai", "public", "acme/Free-Chat")));

        var all = await ToListAsync(catalog.ListModelsAsync(new ModelQuery()));
        var tools = await ToListAsync(catalog.ListModelsAsync(new ModelQuery { Require = new() { Tools = true } }));
        Assert.Equal(["acme/Dead-Model", "acme/Free-Chat", "deepseek-ai/DeepSeek-V4.1-Flash-1214"], all.Select(static m => m.Key.ModelName));
        Assert.Equal(["acme/Free-Chat", "deepseek-ai/DeepSeek-V4.1-Flash-1214"], tools.Select(static m => m.Key.ModelName));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public void HuggingFace_DescribesItsCatalog_WhichNeedsNoModel()
    {
        var provider = new HuggingFaceProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("huggingface", "platform")).IsValid);
    }

    // xAI --------------------------------------------------------------------------------------------------------

    private const string XaiList = """
        {
          "models": [
            {
              "id": "grok-4.3", "aliases": ["grok-4.3-latest"], "created": 1767225600, "object": "model", "owned_by": "xai",
              "context_length": 1000000,
              "prompt_text_token_price": 12500, "cached_prompt_text_token_price": 3125, "completion_text_token_price": 25000,
              "input_modalities": ["text", "image"], "output_modalities": ["text"],
              "capabilities": { "reasoning_effort": ["low", "high"], "default_reasoning_effort": "low" }
            },
            {
              "id": "grok-plain", "aliases": [], "context_length": 8192,
              "prompt_text_token_price": 0, "completion_text_token_price": 0,
              "input_modalities": ["text"], "output_modalities": ["text"]
            }
          ]
        }
        """;

    [Fact]
    public async Task Xai_DescribesAModel_ConvertingCentsPer100MillionTokens()
    {
        var server = new FakeServer().On("GET", "/v1/language-models", XaiList);
        var catalog = Xai(server);

        var model = await catalog.GetModelAsync(new ModelKey("xai", "platform", "grok-4.3"));

        Assert.NotNull(model);
        Assert.Equal(1_000_000, model!.Limits!.ContextWindow);
        Assert.Equal(1.25m, model.Pricing!.InputPerMillion);
        Assert.Equal(2.5m, model.Pricing.OutputPerMillion);
        Assert.Equal(0.3125m, model.Pricing.CacheReadPerMillion);
        Assert.Null(model.Pricing.Tiers);
        Assert.True(model.Capabilities!.Reasoning);
        Assert.Equal(["low", "high"], model.Capabilities.ReasoningEfforts);
        Assert.Equal("low", model.Capabilities.DefaultReasoningEffort);
        Assert.True(model.Capabilities.Attachments);
        Assert.Equal(["text", "image"], model.Capabilities.InputModalities);
        Assert.Equal("2026-01-01", model.Lifecycle!.ReleaseDate);
        Assert.Equal("xai", model.Sources[ModelFieldPaths.ContextWindow].SourceId);
    }

    [Fact]
    public async Task Xai_AnAlias_IsDescribedByItsModel_AndZeroPricesAreLeftOut()
    {
        var catalog = Xai(new FakeServer().On("GET", "/v1/language-models", XaiList));

        var alias = await catalog.GetModelAsync(new ModelKey("xai", "platform", "grok-4.3-latest"));
        var plain = await catalog.GetModelAsync(new ModelKey("xai", "platform", "grok-plain"));

        Assert.Equal(1_000_000, alias!.Limits!.ContextWindow);
        Assert.Null(plain!.Pricing);
        Assert.Null(plain.Capabilities!.Reasoning);
    }

    [Fact]
    public async Task Xai_UnknownOrForeignModels_AreNull_AndListingHonoursTheQuery()
    {
        var server = new FakeServer().On("GET", "/v1/language-models", XaiList);
        var catalog = Xai(server);

        Assert.Null(await catalog.GetModelAsync(new ModelKey("xai", "platform", "grok-none")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("groq", "platform", "grok-4.3")));

        var all = await ToListAsync(catalog.ListModelsAsync(new ModelQuery()));
        var reasoning = await ToListAsync(catalog.ListModelsAsync(new ModelQuery { Require = new() { Reasoning = true } }));
        Assert.Equal(["grok-4.3", "grok-plain"], all.Select(static m => m.Key.ModelName));
        Assert.Equal(["grok-4.3"], reasoning.Select(static m => m.Key.ModelName));
    }

    [Fact]
    public void Xai_DescribesItsCatalog_WhichNeedsNoModel()
    {
        var provider = new XaiProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("xai", "platform")).IsValid);
    }

    // Groq -------------------------------------------------------------------------------------------------------

    private const string GroqList = """
        {
          "object": "list",
          "data": [
            { "id": "llama-3.1-8b-instant", "object": "model", "created": 1693721698, "owned_by": "Meta", "active": true, "context_window": 131072, "max_completion_tokens": 131072, "public_apps": null },
            { "id": "old-model", "object": "model", "created": 1693721698, "owned_by": "Meta", "active": false, "context_window": 8192, "public_apps": null },
            { "id": "whisper-large-v3", "object": "model", "created": 1693721698, "owned_by": "OpenAI", "active": true, "context_window": 448 }
          ]
        }
        """;

    [Fact]
    public async Task Groq_DescribesTheContextWindow_AndTheOutputCapWhenListed()
    {
        var catalog = Groq(new FakeServer().On("GET", "/openai/v1/models", GroqList));

        var model = await catalog.GetModelAsync(new ModelKey("groq", "platform", "llama-3.1-8b-instant"));
        var old = await catalog.GetModelAsync(new ModelKey("groq", "platform", "old-model"));

        Assert.Equal(131072, model!.Limits!.ContextWindow);
        Assert.Equal(131072, model.Limits.OutputTokens);
        Assert.Null(model.Capabilities);
        Assert.Null(model.Pricing);
        Assert.Null(model.Lifecycle);
        Assert.Equal(8192, old!.Limits!.ContextWindow);
        Assert.Null(old.Limits.OutputTokens);
        Assert.Equal("inactive", old.Lifecycle!.Status);
        Assert.Equal("groq", model.Sources[ModelFieldPaths.ContextWindow].SourceId);
    }

    [Fact]
    public async Task Groq_UnknownOrForeignModels_AreNull_AndListingHonoursTheQuery()
    {
        var server = new FakeServer().On("GET", "/openai/v1/models", GroqList);
        var catalog = Groq(server);

        Assert.Null(await catalog.GetModelAsync(new ModelKey("groq", "platform", "missing")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("xai", "platform", "llama-3.1-8b-instant")));

        var all = await ToListAsync(catalog.ListModelsAsync(new ModelQuery()));
        var other = await ToListAsync(catalog.ListModelsAsync(new ModelQuery { ProviderKey = "xai" }));
        Assert.Equal(["llama-3.1-8b-instant", "old-model", "whisper-large-v3"], all.Select(static m => m.Key.ModelName));
        Assert.Empty(other);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public void Groq_DescribesItsCatalog_WhichNeedsNoModel()
    {
        var provider = new GroqProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("groq", "platform")).IsValid);
    }

    // Helpers ----------------------------------------------------------------------------------------------------

    private static HuggingFaceModelCatalogClient HuggingFace(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://router.huggingface.co/"), "platform", Time);

    private static XaiModelCatalogClient Xai(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://api.x.ai/v1/"), "platform", Time);

    private static GroqModelCatalogClient Groq(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://api.groq.com/openai/v1/"), "platform", Time);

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
        private readonly Dictionary<(string Method, string Path), string> _routes = new();
        private int _requests;

        public int Requests => _requests;

        public FakeServer On(string method, string path, string body)
        {
            _routes[(method, path)] = body;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            if (!_routes.TryGetValue((request.Method.Method, request.RequestUri!.AbsolutePath), out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
