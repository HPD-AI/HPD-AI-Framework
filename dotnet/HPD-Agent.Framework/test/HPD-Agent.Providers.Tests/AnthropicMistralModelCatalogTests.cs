using System.Collections.Immutable;
using System.Net;
using System.Text;
using HPD.Agent.Providers.Anthropic;
using HPD.Agent.Providers.Mistral;

namespace HPD.Agent.Providers.Tests;

/// <summary>The native model catalogs of Anthropic and Mistral.</summary>
public sealed class AnthropicMistralModelCatalogTests
{
    private static readonly TimeProvider Time = TimeProvider.System;

    // Anthropic --------------------------------------------------------------------------------------------------

    private const string AnthropicPage1 = """
        {
          "data": [
            {
              "type": "model", "id": "claude-sonnet-4-5", "display_name": "Claude Sonnet 4.5",
              "created_at": "2025-09-29T00:00:00Z", "lifecycle": "active", "line": "sonnet",
              "max_input_tokens": 200000, "max_tokens": 64000,
              "capabilities": {
                "image_input": { "supported": true },
                "pdf_input": { "supported": true },
                "structured_outputs": { "supported": true },
                "batch": { "supported": true },
                "thinking": { "supported": true, "types": { "enabled": { "supported": true } } },
                "effort": {
                  "supported": true,
                  "low": { "supported": true }, "medium": { "supported": true }, "high": { "supported": true },
                  "xhigh": null, "max": { "supported": false }
                }
              }
            }
          ],
          "first_id": "claude-sonnet-4-5", "last_id": "claude-sonnet-4-5", "has_more": true
        }
        """;

    private const string AnthropicPage2 = """
        {
          "data": [
            {
              "type": "model", "id": "claude-3-haiku-20240307", "display_name": "Claude Haiku 3",
              "created_at": "1970-01-01T00:00:00Z", "lifecycle": "deprecated",
              "max_input_tokens": 200000, "max_tokens": 4096,
              "capabilities": { "image_input": { "supported": true }, "pdf_input": { "supported": false },
                                "thinking": { "supported": false } }
            }
          ],
          "first_id": "claude-3-haiku-20240307", "last_id": "claude-3-haiku-20240307", "has_more": false
        }
        """;

    private static FakeServer AnthropicServer() =>
        new FakeServer().On("GET", "/v1/models", uri => uri.Query.Contains("after_id=claude-sonnet-4-5") ? AnthropicPage2 : AnthropicPage1);

    private static AnthropicModelCatalogClient Anthropic(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://api.anthropic.com"), "platform", Time);

    [Fact]
    public async Task Anthropic_DescribesAChatModel_FromItsListedCapabilities()
    {
        var model = await Anthropic(AnthropicServer()).GetModelAsync(new ModelKey("anthropic", "platform", "claude-sonnet-4-5"));

        Assert.NotNull(model);
        Assert.Equal("Claude Sonnet 4.5", model!.DisplayName);
        Assert.Null(model.Limits!.ContextWindow);
        Assert.Equal(200000, model.Limits.InputTokens);
        Assert.Equal(64000, model.Limits.OutputTokens);
        Assert.True(model.Capabilities!.Reasoning);
        Assert.Equal(["low", "medium", "high"], model.Capabilities.ReasoningEfforts);
        Assert.True(model.Capabilities.StructuredOutput);
        Assert.True(model.Capabilities.Attachments);
        Assert.Null(model.Capabilities.Tools);
        Assert.Equal(["text", "image", "pdf"], model.Capabilities.InputModalities);
        Assert.Null(model.Pricing);
        Assert.Equal("2025-09-29", model.Lifecycle!.ReleaseDate);
        Assert.Equal("active", model.Lifecycle.Status);
        Assert.Equal("anthropic", model.Sources[ModelFieldPaths.InputTokens].SourceId);
    }

    [Fact]
    public async Task Anthropic_FollowsTheCursor_AndSkipsAnUnknownReleaseDate()
    {
        var server = AnthropicServer();
        var catalog = Anthropic(server);

        var haiku = await catalog.GetModelAsync(new ModelKey("anthropic", "platform", "claude-3-haiku-20240307"));

        Assert.NotNull(haiku);
        Assert.Equal(2, server.Requests);
        Assert.Null(haiku!.Lifecycle!.ReleaseDate);
        Assert.Equal("deprecated", haiku.Lifecycle.Status);
        Assert.Equal(["text", "image"], haiku.Capabilities!.InputModalities);
        Assert.Null(haiku.Capabilities.ReasoningEfforts);
        Assert.False(haiku.Capabilities.Reasoning);
    }

    [Fact]
    public async Task Anthropic_AnUnlistedModel_OrAnotherProvidersModel_IsUnknown()
    {
        var server = AnthropicServer();
        var catalog = Anthropic(server);

        Assert.Null(await catalog.GetModelAsync(new ModelKey("anthropic", "platform", "claude-nope")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("openai", "public", "claude-sonnet-4-5")));
    }

    [Fact]
    public async Task Anthropic_ListsEveryPage_ThatMatchesTheQuery()
    {
        var catalog = Anthropic(AnthropicServer());

        var all = await catalog.ListModelsAsync(new ModelQuery()).ToListAsync();
        Assert.Equal(["claude-3-haiku-20240307", "claude-sonnet-4-5"], all.Select(model => model.Key.ModelName).ToArray());

        var searched = await catalog.ListModelsAsync(new ModelQuery { Search = "sonnet" }).ToListAsync();
        Assert.Equal(["claude-sonnet-4-5"], searched.Select(model => model.Key.ModelName).ToArray());

        Assert.Empty(await catalog.ListModelsAsync(new ModelQuery { ProviderKey = "mistral" }).ToListAsync());
    }

    [Theory]
    [InlineData("https://api.anthropic.com", "https://api.anthropic.com/v1/models?limit=1000")]
    [InlineData("https://proxy.example/anthropic/v1/", "https://proxy.example/anthropic/v1/models?limit=1000")]
    public void Anthropic_BuildsTheModelsAddress_WithOrWithoutV1(string endpoint, string expected) =>
        Assert.Equal(new Uri(expected), AnthropicModelCatalogClient.ModelsUri(new Uri(endpoint)));

    [Fact]
    public void Anthropic_DeclaresItsCatalog_WhichNeedsNoModel()
    {
        var provider = new AnthropicProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("anthropic", "platform")).IsValid);
    }

    // Mistral ----------------------------------------------------------------------------------------------------

    private const string MistralModels = """
        {
          "object": "list",
          "data": [
            {
              "id": "mistral-large-2512", "object": "model", "type": "base", "created": 1764547200, "owned_by": "mistralai",
              "name": "mistral-large-2512", "aliases": ["mistral-large-latest"], "max_context_length": 262144,
              "deprecation": null,
              "capabilities": { "completion_chat": true, "function_calling": true, "vision": true, "reasoning": false,
                                "audio": false, "embedding": false }
            },
            {
              "id": "mistral-embed", "object": "model", "type": "base", "created": 1700000000, "owned_by": "mistralai",
              "name": null, "aliases": [], "max_context_length": 8192, "deprecation": "2027-01-01T00:00:00Z",
              "capabilities": { "completion_chat": false, "function_calling": false, "embedding": true }
            },
            {
              "id": "voxtral-small-latest", "object": "model", "TYPE": "base", "created": 1750000000,
              "name": "Voxtral Small", "max_context_length": 32000,
              "capabilities": { "completion_chat": true, "audio": true, "reasoning": true }
            },
            {
              "id": "ft:mistral-small:acme:1234", "object": "model", "TYPE": "fine-tuned", "created": 1760000000,
              "max_context_length": 32768, "capabilities": { "completion_chat": true }
            }
          ]
        }
        """;

    private static MistralModelCatalogClient Mistral(FakeServer server) =>
        new(new HttpClient(server), new Uri("https://api.mistral.ai"), "platform", Time);

    [Fact]
    public async Task Mistral_DescribesAChatModel_FromItsCard()
    {
        var server = new FakeServer().On("GET", "/v1/models", MistralModels);

        var model = await Mistral(server).GetModelAsync(new ModelKey("mistral", "platform", "mistral-large-2512"));

        Assert.NotNull(model);
        Assert.Equal("mistral-large-2512", model!.DisplayName);
        Assert.Equal(262144, model.Limits!.ContextWindow);
        Assert.Null(model.Limits.OutputTokens);
        Assert.True(model.Capabilities!.Tools);
        Assert.False(model.Capabilities.Reasoning);
        Assert.Equal(["text", "image"], model.Capabilities.InputModalities);
        Assert.Null(model.Capabilities.OutputModalities);
        Assert.Null(model.Pricing);
        Assert.Equal("2025-12-01", model.Lifecycle!.ReleaseDate);
        Assert.Null(model.Lifecycle.Status);
    }

    [Fact]
    public async Task Mistral_ResolvesAnAlias_AndMarksEmbeddingAndDeprecatedModels()
    {
        var server = new FakeServer().On("GET", "/v1/models", MistralModels);
        var catalog = Mistral(server);

        var alias = await catalog.GetModelAsync(new ModelKey("mistral", "platform", "mistral-large-latest"));
        Assert.Equal("mistral-large-latest", alias!.Key.ModelName);
        Assert.Equal(262144, alias.Limits!.ContextWindow);

        var embed = await catalog.GetModelAsync(new ModelKey("mistral", "platform", "mistral-embed"));
        Assert.Equal("mistral-embed", embed!.DisplayName);
        Assert.Equal(["embedding"], embed.Capabilities!.OutputModalities);
        Assert.Equal("deprecated", embed.Lifecycle!.Status);
        // Mistral's "deprecation" is the date the model is marked deprecated; its retirement date is a separate, unexposed one.
        Assert.Null(embed.Lifecycle.ShutdownDate);

        var voxtral = await catalog.GetModelAsync(new ModelKey("mistral", "platform", "voxtral-small-latest"));
        Assert.Equal(["text", "audio"], voxtral!.Capabilities!.InputModalities);
        Assert.True(voxtral.Capabilities.Reasoning);
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task Mistral_AnUnlistedModel_OrAnotherProvidersModel_IsUnknown()
    {
        var catalog = Mistral(new FakeServer().On("GET", "/v1/models", MistralModels));

        Assert.Null(await catalog.GetModelAsync(new ModelKey("mistral", "platform", "missing")));
        Assert.Null(await catalog.GetModelAsync(new ModelKey("openai", "public", "mistral-large-2512")));
    }

    [Fact]
    public async Task Mistral_ListsEveryModelButFineTunedOnes_ThatMatchTheQuery()
    {
        var catalog = Mistral(new FakeServer().On("GET", "/v1/models", MistralModels));

        var all = await catalog.ListModelsAsync(new ModelQuery()).ToListAsync();
        Assert.Equal(["mistral-embed", "mistral-large-2512", "voxtral-small-latest"],
            all.Select(model => model.Key.ModelName).ToArray());

        var searched = await catalog.ListModelsAsync(new ModelQuery { Search = "large" }).ToListAsync();
        Assert.Equal(["mistral-large-2512"], searched.Select(model => model.Key.ModelName).ToArray());
    }

    [Fact]
    public void Mistral_DeclaresItsCatalog_WhichNeedsNoModel()
    {
        var provider = new MistralProvider();
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.True(provider.ValidateConfiguration(CatalogConfig("mistral", "platform")).IsValid);
    }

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
        private readonly Dictionary<(string Method, string Path), Func<Uri, string>> _routes = new();
        private int _requests;

        public int Requests => _requests;

        public FakeServer On(string method, string path, string body) => On(method, path, _ => body);

        public FakeServer On(string method, string path, Func<Uri, string> body)
        {
            _routes[(method, path)] = body;
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            var uri = request.RequestUri!;
            if (!_routes.TryGetValue((request.Method.Method, uri.AbsolutePath), out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body(uri), Encoding.UTF8, "application/json")
            });
        }
    }
}
