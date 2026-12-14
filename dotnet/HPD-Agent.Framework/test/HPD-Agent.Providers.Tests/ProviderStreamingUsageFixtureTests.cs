using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Reflection;
using System.Text;
using Amazon.BedrockRuntime;
using Amazon.Runtime;
using Amazon.Runtime.EventStreams;
using FluentAssertions;
using GenerativeAI;
using GenerativeAI.Microsoft;
using HPD.Agent.Providers.Anthropic;
using HPD.Agent.Providers.Bedrock;
using HPD.Agent.Providers.Cohere;
using HPD.Agent.Providers.DashScope;
using HPD.Agent.Providers.GoogleAI;
using HPD.Agent.Providers.HuggingFace;
using HPD.Agent.Providers.Mistral;
using HPD.Agent.Providers.Ollama;
using HPD.Agent.Providers.OnnxRuntime;
using HPD.Agent.Providers.OpenAI;
using HPD.Agent.Providers.OpenAICompatible;
using HPD.Agent.Providers.OpenRouter;
using HPD.Agent.Providers.Together;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Tests;

/// <summary>
/// Replays each shipped provider's wire stream through the pinned SDK's real <see cref="IChatClient"/> and the HPD
/// stack the provider builds, then accumulates the streamed usage with the semantics the stack declares.
/// No live API is called: every HTTP response is served by <see cref="ReplayHandler"/>.
/// </summary>
/// <remarks>
/// The evidence for each wire shape (SDK source file and line, upstream wire behaviour) is in
/// <c>docs-notes/provider-usage-semantics-audit.md</c>. Recorded streams live in <c>StreamingUsageFixtures/</c>.
/// </remarks>
public sealed class ProviderStreamingUsageFixtureTests
{
    // ---------------------------------------------------------------------------------------------------------------
    // google-ai: Google_GenerativeAI.Microsoft 4.2.0
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>streamGenerateContent</c> as the SDK reads it (a JSON array, see <c>ApiBase.StreamAsync</c>): Gemini puts
    /// <c>usageMetadata</c> on every chunk, as running totals for the request.
    /// </summary>
    private const string GeminiStream = """
        [{"candidates":[{"content":{"role":"model","parts":[{"text":"Hel"}]},"index":0}],
          "usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":2,"totalTokenCount":14},
          "modelVersion":"gemini-2.5-flash","responseId":"gemini-fixture"},
         {"candidates":[{"content":{"role":"model","parts":[{"text":"lo"}]},"index":0}],
          "usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":5,"totalTokenCount":17},
          "modelVersion":"gemini-2.5-flash","responseId":"gemini-fixture"},
         {"candidates":[{"content":{"role":"model","parts":[{"text":"!"}]},"finishReason":"STOP","index":0}],
          "usageMetadata":{"promptTokenCount":12,"candidatesTokenCount":9,"totalTokenCount":21},
          "modelVersion":"gemini-2.5-flash","responseId":"gemini-fixture"}]
        """;

    [Fact]
    public async Task GoogleAI_streams_usage_on_every_chunk_which_crashed_the_old_final_only_declaration()
    {
        using var client = CreateGeminiClient(GeminiStream);

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().HaveCount(3);
        // The catalog this replaces declared google-ai FinalOnly; this is the live failure it caused.
        var finalOnly = () => Accumulate(updates, UsageUpdateSemantics.FinalOnly);
        finalOnly.Should().Throw<InvalidOperationException>()
            .WithMessage("A final-only provider emitted more than one usage update.");
    }

    [Fact]
    public async Task GoogleAI_declares_cumulative_snapshot_and_keeps_the_latest_running_total()
    {
        using var client = CreateGeminiClient(GeminiStream);

        var updates = await StreamAsync(client);

        var declaration = Declaration(client, GoogleAIProvider.StreamingUsage);
        declaration.Semantics.Should().Be(UsageUpdateSemantics.CumulativeSnapshot);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(12);
        usage.OutputTokenCount.Should().Be(9);
        usage.TotalTokenCount.Should().Be(21);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // anthropic: Anthropic 12.59.0
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Anthropic_folds_message_start_and_message_delta_usage_into_one_terminal_update()
    {
        // Recorded stream: message_start carries input_tokens 31 (output 7), message_delta the cumulative output 547.
        var handler = ReplayHandler.FromFile("anthropic-message-stream.sse", "text/event-stream");
        var sdk = new global::Anthropic.AnthropicClient(new global::Anthropic.Core.ClientOptions
        {
            ApiKey = "fixture-key",
            BaseUrl = "https://fixture.invalid",
            HttpClient = new HttpClient(handler),
            MaxRetries = 0
        });
        using var client = AnthropicProvider.CreateChatClient(sdk, "claude-opus-4-8", 4096);

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().ContainSingle();
        var declaration = Declaration(client, AnthropicProvider.StreamingUsage);
        declaration.Semantics.Should().Be(UsageUpdateSemantics.FinalOnly);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(31);
        usage.OutputTokenCount.Should().Be(547);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // openai / azure-openai / codex: Microsoft.Extensions.AI.OpenAI 11.1.0
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task OpenAI_responses_reports_usage_once_on_response_completed()
    {
        var handler = new ReplayHandler(Sse(
            ("response.created", """{"type":"response.created","sequence_number":0,"response":{"id":"resp_fixture","object":"response","created_at":1741290958,"status":"in_progress","model":"gpt-5","output":[],"usage":null}}"""),
            ("response.output_text.delta", """{"type":"response.output_text.delta","sequence_number":1,"item_id":"msg_fixture","output_index":0,"content_index":0,"delta":"Hi"}"""),
            ("response.completed", """{"type":"response.completed","sequence_number":2,"response":{"id":"resp_fixture","object":"response","created_at":1741290958,"status":"completed","model":"gpt-5","output":[],"usage":{"input_tokens":11,"input_tokens_details":{"cached_tokens":4},"output_tokens":7,"output_tokens_details":{"reasoning_tokens":2},"total_tokens":18}}}""")),
            "text/event-stream");
        using var client = OpenAIStreamingUsage.CreateChatClient(CreateOpenAIClient(handler), "gpt-5", null, "openai");

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().ContainSingle();
        var declaration = Declaration(client, OpenAIStreamingUsage.Responses("openai"));
        declaration.Semantics.Should().Be(UsageUpdateSemantics.FinalOnly);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(11);
        usage.OutputTokenCount.Should().Be(7);
        usage.TotalTokenCount.Should().Be(18);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAI_chat_completions_forwards_every_usage_chunk_as_request_totals(bool repeatedUsage)
    {
        // OpenAI sends usage once, on a final chunk with no choices. OpenAI-compatible servers behind the same client
        // may repeat the running totals on several chunks; the cumulative declaration is right for both.
        var chunks = new List<string>
        {
            """{"id":"chatcmpl-fixture","object":"chat.completion.chunk","created":1,"model":"gpt-4.1","choices":[{"index":0,"delta":{"role":"assistant","content":"Hi"},"finish_reason":null}]""" +
                (repeatedUsage ? ""","usage":{"prompt_tokens":11,"completion_tokens":1,"total_tokens":12}}""" : "}"),
            """{"id":"chatcmpl-fixture","object":"chat.completion.chunk","created":1,"model":"gpt-4.1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            """{"id":"chatcmpl-fixture","object":"chat.completion.chunk","created":1,"model":"gpt-4.1","choices":[],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18}}"""
        };
        var handler = new ReplayHandler(DataLines(chunks), "text/event-stream");
        using var client = OpenAIStreamingUsage.CreateChatClient(
            CreateOpenAIClient(handler), "gpt-4.1", OpenAIChatApi.ChatCompletions, "openai");

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<UsageContent>()
            .Should().HaveCount(repeatedUsage ? 2 : 1);
        var declaration = Declaration(client, OpenAIStreamingUsage.ChatCompletions("openai"));
        declaration.Semantics.Should().Be(UsageUpdateSemantics.CumulativeSnapshot);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(11);
        usage.OutputTokenCount.Should().Be(7);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // bedrock: AWS.Bedrock.MEAI 1.1.1 over AWSSDK.BedrockRuntime
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Bedrock_reports_usage_once_from_the_converse_stream_metadata_event()
    {
        var body = EventStream(
            ("messageStart", """{"role":"assistant"}"""),
            ("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"text":"Hi"}}"""),
            ("contentBlockStop", """{"contentBlockIndex":0}"""),
            ("messageStop", """{"stopReason":"end_turn"}"""),
            ("metadata", """{"usage":{"inputTokens":11,"outputTokens":7,"totalTokens":18},"metrics":{"latencyMs":42}}"""));
        var handler = new ReplayHandler(body, "application/vnd.amazon.eventstream");
        using var runtime = new AmazonBedrockRuntimeClient(
            new BasicAWSCredentials("fixture-access-key", "fixture-secret-key"),
            new AmazonBedrockRuntimeConfig
            {
                RegionEndpoint = Amazon.RegionEndpoint.USEast1,
                HttpClientFactory = new ReplayHttpClientFactory(handler),
                MaxErrorRetry = 0
            });
        using var client = BedrockProvider.CreateChatClient(runtime, "anthropic.claude-3-haiku-20240307-v1:0");

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().ContainSingle();
        var declaration = Declaration(client, BedrockProvider.StreamingUsage);
        declaration.Semantics.Should().Be(UsageUpdateSemantics.FinalOnly);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(11);
        usage.OutputTokenCount.Should().Be(7);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // ollama: OllamaSharp 5.5.0
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Ollama_reports_usage_once_on_the_done_line()
    {
        var handler = new ReplayHandler(string.Join("\n",
            """{"model":"llama3.2","created_at":"2026-01-01T00:00:00Z","message":{"role":"assistant","content":"Hi"},"done":false}""",
            """{"model":"llama3.2","created_at":"2026-01-01T00:00:01Z","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","total_duration":10,"load_duration":1,"prompt_eval_count":11,"prompt_eval_duration":2,"eval_count":7,"eval_duration":3}"""),
            "application/x-ndjson");
        var endpoint = new Uri("http://fixture.invalid:11434/");
        var sdk = new global::OllamaSharp.OllamaApiClient(new HttpClient(handler) { BaseAddress = endpoint }, "llama3.2");
        using var client = OllamaProvider.CreateChatClient(sdk, "llama3.2", endpoint, null);

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().ContainSingle();
        var declaration = Declaration(client, OllamaProvider.StreamingUsage);
        declaration.Semantics.Should().Be(UsageUpdateSemantics.FinalOnly);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(11);
        usage.OutputTokenCount.Should().Be(7);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // dashscope: Cnblogs.DashScope.AI 1.1.2
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task DashScope_streams_running_usage_totals_on_every_event()
    {
        // Recorded stream: ten events, each with usage; output_tokens grows 1, 2, 3, 8, 16, ... 40.
        var handler = ReplayHandler.FromFile("dashscope-single-generation-message-sse.txt", "text/event-stream");
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://dashscope.aliyuncs.com/api/v1/") };
        var sdk = new global::Cnblogs.DashScope.Core.DashScopeClientCore(
            http,
            new global::Cnblogs.DashScope.Core.DashScopeClientWebSocketPool(
                new NoWebSocketFactory(), new global::Cnblogs.DashScope.Core.DashScopeOptions { ApiKey = "fixture-key" }));
        using var client = DashScopeProvider.CreateChatClient(sdk, "qwen-max", useVl: false);

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().HaveCount(10);
        var finalOnly = () => Accumulate(updates, UsageUpdateSemantics.FinalOnly);
        finalOnly.Should().Throw<InvalidOperationException>("the old catalog declared dashscope FinalOnly");
        var declaration = Declaration(client, DashScopeProvider.StreamingUsage);
        declaration.Semantics.Should().Be(UsageUpdateSemantics.CumulativeSnapshot);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(8);
        usage.OutputTokenCount.Should().Be(40);
        usage.TotalTokenCount.Should().Be(48);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // cohere: Cohere 1.0.1 (fakes streaming with one non-streaming call)
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Cohere_yields_one_update_from_a_non_streaming_call()
    {
        var handler = new ReplayHandler("""
            {"id":"cohere-fixture","finish_reason":"COMPLETE",
             "message":{"role":"assistant","content":[{"type":"text","text":"Hi"}]},
             "usage":{"billed_units":{"input_tokens":11,"output_tokens":7},"tokens":{"input_tokens":11,"output_tokens":7}}}
            """, "application/json");
        var sdk = new global::Cohere.CohereClient("fixture-key", new HttpClient(handler), new Uri("https://fixture.invalid/"));
        using var client = CohereProvider.CreateChatClient(sdk, "command-r-plus");

        var updates = await StreamAsync(client);

        handler.Requests.Should().Be(1);
        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().ContainSingle();
        var declaration = Declaration(client, CohereProvider.StreamingUsage);
        declaration.Semantics.Should().Be(UsageUpdateSemantics.FinalOnly);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(11);
        usage.OutputTokenCount.Should().Be(7);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // mistral (Mistral 1.0.0) and together (Together 0.9.1): usage forwarded from any chunk that carries it
    // ---------------------------------------------------------------------------------------------------------------

    private static readonly string[] OpenAIShapedChunks =
    [
        """{"id":"chunk-fixture","object":"chat.completion.chunk","created":1,"model":"fixture-model","choices":[{"index":0,"delta":{"role":"assistant","content":"Hi"},"finish_reason":null}]}""",
        """{"id":"chunk-fixture","object":"chat.completion.chunk","created":1,"model":"fixture-model","choices":[{"index":0,"delta":{"content":""},"finish_reason":"stop"}],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18}}"""
    ];

    /// <summary>
    /// Mistral 1.0.0 and Together 0.9.1 read each SSE <c>data</c> payload as an event object with a <c>data</c>
    /// property holding the chunk (Mistral's <c>CompletionEvent</c>, Together's <c>ChatCompletionEvent</c>). This is
    /// the shape their parsers accept; both providers document the bare chunk, which these SDKs cannot read (see the audit).
    /// </summary>
    private static string SdkEventLines(IEnumerable<string> chunks) =>
        DataLines(chunks.Select(static chunk => "{\"data\":" + chunk + "}"));

    [Fact]
    public async Task Mistral_forwards_the_usage_chunk_and_declares_cumulative_snapshot()
    {
        var handler = new ReplayHandler(SdkEventLines(OpenAIShapedChunks), "text/event-stream");
        var sdk = MistralProvider.CreateMistralClient("fixture-key", new HttpClient(handler), new Uri("https://fixture.invalid/"));
        using var client = MistralProvider.CreateChatClient(sdk, "mistral-small-latest");

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().ContainSingle();
        var declaration = Declaration(client, MistralProvider.StreamingUsage);
        declaration.Semantics.Should().Be(UsageUpdateSemantics.CumulativeSnapshot);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(11);
        usage.OutputTokenCount.Should().Be(7);
    }

    [Fact]
    public async Task Together_forwards_the_usage_chunk_and_declares_cumulative_snapshot()
    {
        // Together's documented chunk: every delta carries token_id and role; usage is null until the last chunk.
        var handler = new ReplayHandler(SdkEventLines(
        [
            """{"id":"together-fixture","object":"chat.completion.chunk","created":1,"model":"meta-llama/Llama-3.3-70B-Instruct-Turbo","choices":[{"index":0,"text":"Hi","logprobs":null,"finish_reason":null,"seed":null,"delta":{"token_id":13347,"role":"assistant","content":"Hi","tool_calls":null}}],"usage":null}""",
            """{"id":"together-fixture","object":"chat.completion.chunk","created":1,"model":"meta-llama/Llama-3.3-70B-Instruct-Turbo","choices":[{"index":0,"text":"","logprobs":null,"finish_reason":"eos","seed":42,"delta":{"token_id":128009,"role":"assistant","content":"","tool_calls":null}}],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18}}"""
        ]), "text/event-stream");
        var sdk = new global::Together.TogetherClient("fixture-key", new HttpClient(handler), new Uri("https://fixture.invalid/"));
        using var client = TogetherProvider.CreateChatClient(sdk, "meta-llama/Llama-3.3-70B-Instruct-Turbo");

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().ContainSingle();
        var declaration = Declaration(client, TogetherProvider.StreamingUsage);
        declaration.Semantics.Should().Be(UsageUpdateSemantics.CumulativeSnapshot);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(11);
        usage.OutputTokenCount.Should().Be(7);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // HPD-owned clients: normalised to one terminal usage update (FinalOnly by construction)
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task HuggingFace_reports_the_latest_router_usage_once_after_the_stream()
    {
        // HuggingFace 0.4.2's source-generation context omits both ChatRequest and ChatCompletionChunk, so its stream
        // fails before a request is sent (see the audit). The chunks are parsed into the SDK's own model type with the
        // reflection resolver, which honours the same attributes, and projected by the code GetStreamingResponseAsync runs.
        string[] wire =
        [
            """{"id":"hf-fixture","object":"chat.completion.chunk","created":1,"model":"fixture-model","system_fingerprint":"x","choices":[{"index":0,"delta":{"role":"assistant","content":"Hi"},"finish_reason":null}],"usage":{"prompt_tokens":11,"completion_tokens":1,"total_tokens":12}}""",
            """{"id":"hf-fixture","object":"chat.completion.chunk","created":1,"model":"fixture-model","system_fingerprint":"x","choices":[{"index":0,"delta":{"role":"assistant","content":"!"},"finish_reason":"stop"}],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18}}"""
        ];
        var options = new System.Text.Json.JsonSerializerOptions
        {
            TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
        };
        var chunks = wire.Select(json => global::HuggingFace.ChatCompletionChunk.FromJson(json, options)!).ToAsyncEnumerable();
        var sdk = new global::HuggingFace.HuggingFaceInferenceClient("fixture-key");
        using var client = new HuggingFaceProvider.HuggingFaceConfiguredChatClient(sdk, "fixture-model");

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in HuggingFaceProvider.HuggingFaceConfiguredChatClient.ProjectStreamAsync(chunks))
            updates.Add(update);

        updates.SelectMany(static update => update.Contents).OfType<TextContent>().Select(static text => text.Text)
            .Should().ContainInOrder("Hi", "!");
        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().ContainSingle();
        var declaration = Declaration(client, HuggingFaceProvider.HuggingFaceConfiguredChatClient.StreamingUsage);
        declaration.Semantics.Should().Be(UsageUpdateSemantics.FinalOnly);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(11);
        usage.OutputTokenCount.Should().Be(7);
    }

    public static TheoryData<string, string[]> OpenAICompatibleWireShapes => new()
    {
        {
            // OpenAI's include_usage shape: a final chunk with no choices.
            "terminal-chunk",
            [
                """{"id":"c1","model":"m","created":1,"choices":[{"index":0,"delta":{"role":"assistant","content":"Hi"},"finish_reason":"stop"}]}""",
                """{"id":"c1","model":"m","created":1,"choices":[],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18}}"""
            ]
        },
        {
            // Usage on the chunk that also carries the last delta and the finish reason.
            "with-last-delta",
            [
                """{"id":"c1","model":"m","created":1,"choices":[{"index":0,"delta":{"role":"assistant","content":"H"},"finish_reason":null}]}""",
                """{"id":"c1","model":"m","created":1,"choices":[{"index":0,"delta":{"content":"i"},"finish_reason":"stop"}],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18}}"""
            ]
        },
        {
            // Running totals repeated on every chunk.
            "every-chunk",
            [
                """{"id":"c1","model":"m","created":1,"choices":[{"index":0,"delta":{"role":"assistant","content":"H"},"finish_reason":null}],"usage":{"prompt_tokens":11,"completion_tokens":1,"total_tokens":12}}""",
                """{"id":"c1","model":"m","created":1,"choices":[{"index":0,"delta":{"content":"i"},"finish_reason":"stop"}],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18}}"""
            ]
        }
    };

    [Theory]
    [MemberData(nameof(OpenAICompatibleWireShapes))]
    public async Task OpenAI_compatible_client_reports_one_terminal_usage_for_every_wire_shape(string shape, string[] chunks)
    {
        var handler = new ReplayHandler(DataLines(chunks), "text/event-stream");
        using var client = new OpenAICompatibleChatClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://fixture.invalid/v1/") },
            new OpenAICompatibleChatClientOptions
            {
                ProviderKey = "deepseek",
                DisplayName = "Fixture",
                ProviderUri = new Uri("https://fixture.invalid/v1/"),
                DefaultModelId = "m"
            });

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<TextContent>().Select(static text => text.Text)
            .Aggregate(string.Empty, static (all, text) => all + text).Should().Be("Hi", shape);
        updates.Last().Contents.Should().ContainSingle().Which.Should().BeOfType<UsageContent>();
        updates.Select(static update => update.FinishReason).Should().Contain(ChatFinishReason.Stop);
        var declaration = client.GetService<ProviderStreamingUsageSemanticsDeclaration>()!;
        declaration.Semantics.Should().Be(UsageUpdateSemantics.FinalOnly);
        declaration.AdapterId.Should().Be("deepseek/HPD.OpenAICompatibleChatClient");
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(11);
        usage.OutputTokenCount.Should().Be(7);
    }

    [Fact]
    public async Task OpenRouter_reports_the_usage_chunk_whose_choices_are_empty()
    {
        // OpenRouter's include_usage chunk has "choices": []; the client used to skip it before reading usage.
        var handler = new ReplayHandler(DataLines(
        [
            """{"id":"gen-fixture","model":"openai/gpt-4o","created":1,"choices":[{"index":0,"delta":{"role":"assistant","content":"Hi"},"finish_reason":null}]}""",
            """{"id":"gen-fixture","model":"openai/gpt-4o","created":1,"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            """{"id":"gen-fixture","model":"openai/gpt-4o","created":1,"choices":[],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18}}"""
        ]), "text/event-stream");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://openrouter.ai/api/v1/") };
        using var client = new OpenRouterChatClient(http, "openai/gpt-4o");

        var updates = await StreamAsync(client);

        updates.SelectMany(static update => update.Contents).OfType<UsageContent>().Should().ContainSingle();
        var declaration = Declaration(client, OpenRouterChatClient.StreamingUsage);
        declaration.Semantics.Should().Be(UsageUpdateSemantics.FinalOnly);
        var usage = Accumulate(updates, declaration.Semantics)!;
        usage.InputTokenCount.Should().Be(11);
        usage.OutputTokenCount.Should().Be(7);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Every shipped chat provider declares
    // ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Every_shipped_third_party_chat_adapter_has_a_chat_declaration()
    {
        ProviderStreamingUsageSemanticsDeclaration[] declarations =
        [
            AnthropicProvider.StreamingUsage,
            HPD.Agent.Providers.AzureAI.AzureAIProvider.StreamingUsage,
            BedrockProvider.StreamingUsage,
            CohereProvider.StreamingUsage,
            DashScopeProvider.StreamingUsage,
            GoogleAIProvider.StreamingUsage,
            HuggingFaceProvider.HuggingFaceConfiguredChatClient.StreamingUsage,
            MistralProvider.StreamingUsage,
            OllamaProvider.StreamingUsage,
            OnnxRuntimeProvider.StreamingUsage,
            OpenAIStreamingUsage.Responses("openai"),
            OpenAIStreamingUsage.ChatCompletions("openai"),
            OpenRouterChatClient.StreamingUsage,
            TogetherProvider.StreamingUsage
        ];

        declarations.Should().OnlyContain(static declaration =>
            declaration.Family == ProviderClientFamily.Chat &&
            !string.IsNullOrWhiteSpace(declaration.AdapterId) &&
            !string.IsNullOrWhiteSpace(declaration.FixtureId));
        declarations.Select(static declaration => declaration.AdapterId).Should().OnlyHaveUniqueItems();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    private static IChatClient CreateGeminiClient(string body)
    {
        var client = GoogleAIProvider.CreateChatClient("fixture-key", "v1beta", validateAccessToken: false, "gemini-2.5-flash");
        // GenerativeAIChatClient builds its GenerativeModel with a private HttpClient and offers no way to pass one.
        // Swap in a model on the same platform adapter whose HttpClient replays the fixture.
        var sdk = client.GetService<GenerativeAIChatClient>()
            ?? throw new InvalidOperationException("The Google stack no longer exposes GenerativeAIChatClient.");
        var replay = new GenerativeModel(
            sdk.model.Platform, "gemini-2.5-flash", httpClient: new HttpClient(new ReplayHandler(body, "application/json")))
        {
            FunctionCallingBehaviour = sdk.model.FunctionCallingBehaviour,
            EnableAutomaticContinuation = sdk.model.EnableAutomaticContinuation
        };
        var field = typeof(GenerativeAIChatClient).GetField("<model>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("GenerativeAIChatClient.model is no longer an auto-property.");
        field.SetValue(sdk, replay);
        return client;
    }

    private static global::OpenAI.OpenAIClient CreateOpenAIClient(HttpMessageHandler handler) => new(
        new ApiKeyCredential("fixture-key"),
        new global::OpenAI.OpenAIClientOptions
        {
            Endpoint = new Uri("https://fixture.invalid/v1/"),
            Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
            RetryPolicy = new ClientRetryPolicy(0)
        });

    private static ProviderStreamingUsageSemanticsDeclaration Declaration(
        IChatClient client, ProviderStreamingUsageSemanticsDeclaration expected)
    {
        var declared = client.GetService<ProviderStreamingUsageSemanticsDeclaration>();
        declared.Should().Be(expected, "the stack the provider builds must answer its own declaration");
        return declared!;
    }

    private static async Task<List<ChatResponseUpdate>> StreamAsync(IChatClient client)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "fixture")]))
            updates.Add(update);
        return updates;
    }

    private static UsageDetails? Accumulate(IEnumerable<ChatResponseUpdate> updates, UsageUpdateSemantics semantics)
    {
        var accumulator = new ProviderUsageAccumulator(semantics);
        foreach (var usage in updates.SelectMany(static update => update.Contents).OfType<UsageContent>())
            accumulator.Observe(usage.Details);
        return accumulator.Usage;
    }

    private static string DataLines(IEnumerable<string> chunks) =>
        string.Concat(chunks.Select(static chunk => $"data: {chunk}\n\n")) + "data: [DONE]\n\n";

    private static string Sse(params (string Event, string Data)[] events) =>
        string.Concat(events.Select(static item => $"event: {item.Event}\ndata: {item.Data}\n\n"));

    private static byte[] EventStream(params (string EventType, string Json)[] events)
    {
        using var buffer = new MemoryStream();
        foreach (var (eventType, json) in events)
        {
            var messageType = new EventStreamHeader(":message-type");
            messageType.SetString("event");
            var type = new EventStreamHeader(":event-type");
            type.SetString(eventType);
            var contentType = new EventStreamHeader(":content-type");
            contentType.SetString("application/json");
            var frame = new EventStreamMessage(
                [messageType, type, contentType], Encoding.UTF8.GetBytes(json)).ToByteArray();
            buffer.Write(frame);
        }
        return buffer.ToArray();
    }

    /// <summary>Serves one recorded body for every request and counts the requests.</summary>
    private sealed class ReplayHandler(byte[] body, string mediaType) : HttpMessageHandler
    {
        public ReplayHandler(string body, string mediaType) : this(Encoding.UTF8.GetBytes(body), mediaType) { }

        public int Requests { get; private set; }

        public static ReplayHandler FromFile(string name, string mediaType) =>
            new(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StreamingUsageFixtures", name)), mediaType);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }

    private sealed class ReplayHttpClientFactory(HttpMessageHandler handler) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(handler, disposeHandler: false);
    }

    private sealed class NoWebSocketFactory : global::Cnblogs.DashScope.Core.IDashScopeClientWebSocketFactory
    {
        public global::Cnblogs.DashScope.Core.DashScopeClientWebSocket GetClientWebSocket(string apiKey, string? workspaceId = null) =>
            throw new NotSupportedException("The fixtures use HTTP streaming only.");
    }
}
