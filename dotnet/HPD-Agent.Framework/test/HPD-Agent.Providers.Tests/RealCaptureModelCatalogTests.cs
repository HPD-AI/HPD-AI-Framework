using System.Net;
using System.Text;
using HPD.Agent.Providers.DeepSeek;
using HPD.Agent.Providers.Groq;
using HPD.Agent.Providers.Mistral;
using HPD.Agent.Providers.Nscale;
using HPD.Agent.Providers.Xai;

namespace HPD.Agent.Providers.Tests;

/// <summary>
/// Catalog clients read against entries trimmed from live responses (captured with the providers' own API keys), so
/// the field names and units are the ones the services really use, not the ones their documentation suggests.
/// </summary>
public sealed class RealCaptureModelCatalogTests
{
    private static readonly TimeProvider Time = TimeProvider.System;

    private sealed class Body(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
    }

    private static HttpClient Serving(string json) => new(new Body(json));

    [Fact]
    public async Task Groq_ReadsPricesModalitiesAndFeatures_ThatItsListCarries()
    {
        var catalog = new GroqModelCatalogClient(Serving("""
            {"object":"list","data":[
             {"id":"qwen/qwen3.8-27b","object":"model","created":1786984846,"owned_by":"Alibaba Cloud","active":true,
              "context_window":131072,"max_completion_tokens":16384,"name":"Qwen/Qwen3.8-27B",
              "input_modalities":["text","image"],"output_modalities":["text"],
              "pricing":{"prompt":"0.0000008","completion":"0.000004","image":"0","request":"0","input_cache_read":"0.0000004"},
              "supported_features":["tools","json_mode","reasoning"]},
             {"id":"allam-2-7b","object":"model","active":true,"context_window":4096,"max_completion_tokens":4096}
            ]}
            """), new Uri("https://api.groq.com/openai/v1/"), "platform", Time);

        var rich = await catalog.GetModelAsync(new ModelKey("groq", "platform", "qwen/qwen3.8-27b"));
        var plain = await catalog.GetModelAsync(new ModelKey("groq", "platform", "allam-2-7b"));

        Assert.Equal(new ModelLimits(131072, null, 16384), rich!.Limits);
        Assert.Equal(0.8m, rich.Pricing!.InputPerMillion);
        Assert.Equal(4m, rich.Pricing.OutputPerMillion);
        Assert.Equal(0.4m, rich.Pricing.CacheReadPerMillion);
        Assert.True(rich.Capabilities!.Tools);
        Assert.True(rich.Capabilities.Reasoning);
        Assert.Equal(["text", "image"], rich.Capabilities.InputModalities);
        Assert.Equal("Qwen/Qwen3.8-27B", rich.DisplayName);
        // An entry that lists no features leaves them unknown instead of "no".
        Assert.Null(plain!.Capabilities);
        Assert.Null(plain.Pricing);
        Assert.Equal(4096, plain.Limits!.ContextWindow);
    }

    [Fact]
    public async Task Xai_ReportsItsLongContextRate_AsATier_AndItsReasoningEfforts()
    {
        var catalog = new XaiModelCatalogClient(Serving("""
            {"models":[
             {"id":"grok-4.20-0309-non-reasoning","created":1773014400,"object":"model","owned_by":"xai",
              "input_modalities":["text","image"],"output_modalities":["text"],
              "prompt_text_token_price":12500,"cached_prompt_text_token_price":2000,"completion_text_token_price":25000,
              "prompt_text_token_price_long_context":25000,"cached_prompt_text_token_price_long_context":4000,
              "completion_text_token_price_long_context":50000,"long_context_threshold":200000,
              "aliases":["grok-4.20-non-reasoning","grok-4.20-non-reasoning-latest"]},
             {"id":"grok-4.3","created":1773014400,"object":"model","owned_by":"xai",
              "input_modalities":["text","image"],"output_modalities":["text"],
              "prompt_text_token_price":12500,"completion_text_token_price":25000,
              "capabilities":{"reasoning_effort":["none","low","medium","high","xhigh"],"default_reasoning_effort":"low"}}
            ]}
            """), new Uri("https://api.x.ai/v1/"), "platform", Time);

        var model = await catalog.GetModelAsync(new ModelKey("xai", "platform", "grok-4.20-non-reasoning-latest"));
        var reasoning = await catalog.GetModelAsync(new ModelKey("xai", "platform", "grok-4.3"));

        // Cents per 100M tokens: 12500 is $1.25 per million, as OpenRouter lists the same model.
        Assert.Equal(1.25m, model!.Pricing!.InputPerMillion);
        Assert.Equal(2.5m, model.Pricing.OutputPerMillion);
        Assert.Equal(0.2m, model.Pricing.CacheReadPerMillion);
        var tier = Assert.Single(model.Pricing.Tiers!);
        Assert.Equal("context", tier.Kind);
        Assert.Equal(200_000, tier.Threshold);
        Assert.Equal(2.5m, tier.InputPerMillion);
        Assert.Equal(5m, tier.OutputPerMillion);
        Assert.Equal(0.4m, tier.CacheReadPerMillion);
        Assert.Null(model.Limits);
        Assert.True(reasoning!.Capabilities!.Reasoning);
        Assert.Equal("low", reasoning.Capabilities.DefaultReasoningEffort);
        Assert.Contains("xhigh", reasoning.Capabilities.ReasoningEfforts!);
    }

    [Fact]
    public async Task DeepSeek_ReadsItsContextOutputCapAndEffortLevels_AsReasoning()
    {
        var catalog = new DeepSeekModelCatalogClient(Serving("""
            {"object":"list","data":[
             {"id":"deepseek-flash","object":"model","owned_by":"deepseek","name":"DeepSeek-V4.1-Flash",
              "context_window":1048576,"max_output_tokens":393216,
              "input_modalities":["text","image"],"output_modalities":["text"],
              "effort":{"supported_levels":["low","high","max"],"default_level":"high"},
              "api_capabilities":{"anthropic_messages":{"system_prompt_update":"in-history"}}}
            ]}
            """), new Uri("https://api.deepseek.com/"), "platform", Time);

        var model = await catalog.GetModelAsync(new ModelKey("deepseek", "platform", "deepseek-flash"));

        Assert.Equal(new ModelLimits(1048576, null, 393216), model!.Limits);
        Assert.True(model.Capabilities!.Reasoning);
        Assert.Equal(["low", "high", "max"], model.Capabilities.ReasoningEfforts);
        Assert.Equal("high", model.Capabilities.DefaultReasoningEffort);
        Assert.Equal(["text", "image"], model.Capabilities.InputModalities);
    }

    [Fact]
    public async Task Mistral_UsesItsReleaseDate_NotTheSyntheticCreatedStamp_AndResolvesAliases()
    {
        var catalog = new MistralModelCatalogClient(Serving("""
            {"object":"list","data":[
             {"id":"codestral-2508","object":"model","created":1797348599,"owned_by":"mistralai","type":"base",
              "capabilities":{"completion_chat":true,"function_calling":true,"reasoning":false,"completion_fim":true,
                "vision":false,"embedding":false,"audio":false},
              "name":"codestral-2508","max_context_length":256000,
              "aliases":["codestral-latest","mistral-code-latest"],"deprecation":null,"released_at":"2025-07-30"}
            ]}
            """), new Uri("https://api.mistral.ai/v1/"), "platform", Time);

        var model = await catalog.GetModelAsync(new ModelKey("mistral", "platform", "codestral-latest"));

        Assert.Equal(256000, model!.Limits!.ContextWindow);
        Assert.Equal("2025-07-30", model.Lifecycle!.ReleaseDate);
        Assert.True(model.Capabilities!.Tools);
        Assert.False(model.Capabilities.Reasoning);
        Assert.Null(model.Lifecycle.Status);
    }

    [Fact]
    public async Task Nscale_ReadsItsPricesAsUsdPerMillion_AsTheyAreReported()
    {
        var catalog = new NscaleModelCatalogClient(Serving("""
            {"object":"list","data":[
             {"object":"model","id":"Qwen/Qwen3.8-27B","created":1785918179,"owned_by":"Qwen","context_length":1048576,
              "quantization":"bf16","pricing":{"input":0.2,"output":2.5,"cached_input_read":0.15}}
            ]}
            """), new Uri("https://inference.api.nscale.com/v1/"), "platform", Time);

        var model = await catalog.GetModelAsync(new ModelKey("nscale", "platform", "Qwen/Qwen3.8-27B"));
        var provider = new NscaleProvider();

        Assert.Equal(new ModelLimits(1048576, null, null), model!.Limits);
        Assert.Equal(0.2m, model.Pricing!.InputPerMillion);
        Assert.Equal(2.5m, model.Pricing.OutputPerMillion);
        Assert.Equal(0.15m, model.Pricing.CacheReadPerMillion);
        Assert.False(provider.GetMetadata().Families[ProviderClientFamily.ModelCatalog].BindsModelToClient);
        Assert.Null(await catalog.GetModelAsync(new ModelKey("nscale", "platform", "missing")));
    }
}
