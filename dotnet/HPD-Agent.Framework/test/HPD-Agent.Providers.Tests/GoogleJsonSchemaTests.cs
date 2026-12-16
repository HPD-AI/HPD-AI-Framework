using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GenerativeAI.Core;
using GenerativeAI.Microsoft.Extensions;
using GenerativeAI.Types;
using HPD.Agent.Goals;
using HPD.Agent.Providers.GoogleAI;
using HPD.Agent.Providers.Tests.ToolGraphSchemas;
using Microsoft.Extensions.AI;
using Xunit.Abstractions;

namespace HPD.Agent.Providers.Tests;

/// <summary>
/// Gemini receives HPD's real schemas through <c>parametersJsonSchema</c>, with unconstrained values sent as JSON
/// text and decoded back in the returned calls.
/// </summary>
public sealed class GoogleJsonSchemaTests(ITestOutputHelper output)
{
    /// <summary>
    /// The model the live test plans with. The lite model followed the step-list contract in only about three runs
    /// in four (it wrote steps as call-like strings or returned an empty group), which is the model failing the
    /// task, not HPD's contract; the full flash model failed in about one run in twenty with the same kind of slip.
    /// Gemini does not enforce the schema it is given, so this test measures the model and cannot be made
    /// deterministic. Set HPD_LIVE_GEMINI_MODEL to try another.
    /// </summary>
    private static readonly string LiveModel = System.Environment.GetEnvironmentVariable("HPD_LIVE_GEMINI_MODEL") is { Length: > 0 } model ? model : "gemini-3.5-flash";

    private static readonly JsonSerializerOptions SdkJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    [Fact]
    public async Task StepList_IsSentAsItsJsonSchemaWithOpenValuesAsJsonText()
    {
        var sdk = new SdkSimulation();

        await sdk.Client.GetResponseAsync(Messages(), new ChatOptions { Tools = [ToolGraphSchemaProviderTests.Plan] });

        var declaration = sdk.SingleDeclaration();
        Assert.False(declaration.ContainsKey("parameters"));
        var expected = JsonNode.Parse(ToolGraphSchemaProviderTests.Plan.JsonSchema.GetRawText())!;
        var definitions = expected["$defs"]!;
        definitions["Step"]!["oneOf"]![0]!["properties"]!["args"] = JsonText(null);
        // Operator cases: each operator's operand list is an unconstrained value, so it is sent as JSON text.
        foreach (var (index, operatorName) in new[] { (2, "equals"), (3, "gt"), (4, "in"), (5, "exists") })
            definitions["Condition"]!["oneOf"]![index]!["properties"]![operatorName] = JsonText(null);
        definitions["Condition"]!["oneOf"]![1]!["required"] = new JsonArray();
        Assert.True(JsonNode.DeepEquals(expected, declaration["parametersJsonSchema"]), declaration["parametersJsonSchema"]!.ToJsonString());
        Assert.Equal("RunPlan", declaration["name"]!.GetValue<string>());
        Assert.Equal("Runs a plan of tool calls.", declaration["description"]!.GetValue<string>());
        Assert.Equal(0, sdk.Registry.Count);
    }

    [Fact]
    public async Task ComposedPlan_IsSentWhole_OnlyOpenValuesBecomeJsonText_AndRecursiveRequiredMembersOptional()
    {
        var plan = ToolGraphSchemaProviderTests.ComposedPlan;
        var sdk = new SdkSimulation();

        var started = System.Diagnostics.Stopwatch.StartNew();
        await sdk.Client.GetResponseAsync(Messages(), new ChatOptions { Tools = [plan] });
        started.Stop();

        var sent = sdk.SingleDeclaration()["parametersJsonSchema"]!;
        var composed = JsonNode.Parse(plan.JsonSchema.GetRawText())!;
        var differences = ToolGraphSchemaProviderTests.Differences(composed, sent, "$", int.MaxValue);
        // An open value {} becomes {"type":"string","description":"... Write this value as JSON text."}: a type is added.
        var openValues = differences.Where(static d => d.Contains(".type: added \"string\"", StringComparison.Ordinal)).ToList();
        var described = differences.Where(static d => d.Contains(".description", StringComparison.Ordinal)).ToList();
        var required = differences.Where(static d => d.Contains(".required", StringComparison.Ordinal)).ToList();
        var other = differences.Except(openValues).Except(required).Except(described).ToList();
        output.WriteLine($"gemini: {differences.Count} differences from the composed schema: {openValues.Count} open values as JSON text, "
            + $"{required.Count} required lists relaxed, {other.Count} other; request built in {started.ElapsedMilliseconds} ms; live acceptance: untested live");
        foreach (var line in openValues.Concat(required).Concat(other).Take(40))
            output.WriteLine("  " + line);

        Assert.Empty(other);
        // The relaxed lists: repeat.until (twice) and the value step's key, which a union branch without a required key no longer tells apart.
        Assert.Equal(3, required.Count);
        Assert.Equal(composed["$defs"]!.AsObject().Count, sent["$defs"]!.AsObject().Count);
        Assert.Equal(
            composed["$defs"]!["expression"]!["anyOf"]!.AsArray().Count, sent["$defs"]!["expression"]!["anyOf"]!.AsArray().Count);
        // The composed schema has no minItems on operand arrays (a Gemini-safe ref loop); maxItems still travels.
        Assert.Null(sent["$defs"]!["op.equals"]!["properties"]!["equals"]!["minItems"]);
        Assert.Equal(3, sent["$defs"]!["op.equals"]!["properties"]!["equals"]!["maxItems"]!.GetValue<int>());
        // literal's value is the one open value of the vocabulary; it travels as JSON text.
        Assert.Equal("string", sent["$defs"]!["literal"]!["properties"]!["literal"]!["type"]!.GetValue<string>());
        Assert.Equal(0, sdk.Registry.Count);
    }

    [Fact]
    public async Task MinimalPlan_IsSentUnchanged_AnOpenObjectIsNotRewrittenToJsonText()
    {
        var plan = ToolGraphSchemaProviderTests.MinimalPlan;
        var sdk = new SdkSimulation();

        await sdk.Client.GetResponseAsync(Messages(), new ChatOptions { Tools = [plan] });

        var sent = sdk.SingleDeclaration()["parametersJsonSchema"]!;
        var differences = ToolGraphSchemaProviderTests.Differences(JsonNode.Parse(plan.JsonSchema.GetRawText()), sent, "$", int.MaxValue);
        output.WriteLine("gemini (minimal): request shape: the schema is sent byte for byte (items {\"type\":\"object\"} stays an object, it is not rewritten to JSON text as the empty open value {} is); live acceptance: untested live");
        Assert.Empty(differences);
        Assert.Equal(0, sdk.Registry.Count);
    }

    [Fact]
    public async Task ComposedPlan_OpenValuesInCalls_AreDecodedThroughTheExpressionUnion()
    {
        var sdk = new SdkSimulation
        {
            ResponseArguments = """
                {"steps":[
                  {"call":"fetch","args":"{\"q\":1}","when":{"equals":["${a.meta}",{"literal":"{\"k\":[1,2]}"}]}},
                  {"id":"v","value":{"in":["${a}",["x",{"literal":"[true]"}]]}}
                ]}
                """
        };

        var call = await sdk.CallAsync(streaming: false, ToolGraphSchemaProviderTests.ComposedPlan);

        Assert.Equal(
            """{"steps":[{"call":"fetch","args":{"q":1},"when":{"equals":["${a.meta}",{"literal":{"k":[1,2]}}]}},{"id":"v","value":{"in":["${a}",["x",{"literal":[true]}]]}}]}""",
            JsonSerializer.Serialize(call.Arguments));
    }

    [Fact]
    public async Task ExistingUnionTool_IsSentUnchanged()
    {
        var goal = GoalFunction();
        var sdk = new SdkSimulation();

        await sdk.Client.GetResponseAsync(Messages(), new ChatOptions { Tools = [goal] });

        var sent = sdk.SingleDeclaration()["parametersJsonSchema"]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(goal.JsonSchema.GetRawText()), sent), sent.ToJsonString());
        Assert.NotNull(sent["properties"]!["operation"]!["oneOf"]);
    }

    [Fact]
    public async Task ToolWithoutProperties_StillSendsItsSchema()
    {
        var sdk = new SdkSimulation();
        var declaration = AIFunctionFactory.Create(() => "pong", "ping", "Replies pong.").AsDeclarationOnly();

        await sdk.Client.GetResponseAsync(Messages(), new ChatOptions { Tools = [declaration] });

        var sent = sdk.SingleDeclaration();
        Assert.False(sent.ContainsKey("parameters"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(declaration.JsonSchema.GetRawText()), sent["parametersJsonSchema"]));
    }

    [Fact]
    public async Task ResponseFormatSchema_IsSentAsResponseJsonSchema()
    {
        var sdk = new SdkSimulation();
        var schema = ToolGraphSchemaProviderTests.Plan.JsonSchema;

        await sdk.Client.GetResponseAsync(Messages(), new ChatOptions { ResponseFormat = ChatResponseFormat.ForJsonSchema(schema, "plan") });

        var generation = sdk.Body!["generationConfig"]!.AsObject();
        Assert.False(generation.ContainsKey("responseSchema"));
        var expected = JsonNode.Parse(schema.GetRawText())!;
        expected["$defs"]!["Condition"]!["oneOf"]![1]!["required"] = new JsonArray();
        Assert.True(JsonNode.DeepEquals(expected, generation["responseJsonSchema"]), generation["responseJsonSchema"]!.ToJsonString());
        Assert.Equal("application/json", generation["responseMimeType"]!.GetValue<string>());
    }

    [Fact]
    public async Task ConcurrentCalls_NeverSeeEachOthersSchemas()
    {
        var sdk = new SdkSimulation();
        var tools = Enumerable.Range(0, 32)
            .Select(index => (AITool)new SchemaDeclaration("same_name", "{\"type\":\"object\",\"properties\":{\"v" + index + "\":{\"type\":\"integer\"}}}"))
            .ToArray();

        var bodies = await Task.WhenAll(tools.Select(async tool =>
        {
            var call = new SdkSimulation(sdk.Adapter);
            await call.Client.GetResponseAsync(Messages(), new ChatOptions { Tools = [tool] });
            return (Expected: ((AIFunctionDeclaration)tool).JsonSchema, Sent: call.SingleDeclaration()["parametersJsonSchema"]);
        }));

        Assert.All(bodies, body => Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body.Expected.GetRawText()), body.Sent)));
        Assert.Equal(0, sdk.Registry.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenValuesInCalls_AreDecodedBeforeBinding(bool streaming)
    {
        var sdk = new SdkSimulation
        {
            ResponseArguments = """
                {"steps":[
                  {"call":"search","args":"{\"query\":\"HPD Graph\"}"},
                  {"steps":[{"call":"fetch","args":"[1,{\"a\":2}]","when":{"not":{"in":"[\"ok\",1]"}}}]},
                  {"choose":[{"when":{"all":[{"gt":"[3,1]"},{"exists":"[\"n\"]"}]},"steps":[{"call":"deep","args":"{\"x\":{\"y\":[true]}}"}]}]},
                  {"call":"plain","args":"not json"},
                  {"call":"none"}
                ]}
                """
        };

        var call = await sdk.CallAsync(streaming, ToolGraphSchemaProviderTests.Plan);

        var arguments = JsonSerializer.SerializeToNode(call.Arguments)!;
        var steps = arguments["steps"]!;
        Assert.Equal("HPD Graph", steps[0]!["args"]!["query"]!.GetValue<string>());
        Assert.Equal(2, steps[1]!["steps"]![0]!["args"]![1]!["a"]!.GetValue<int>());
        Assert.Equal("ok", steps[1]!["steps"]![0]!["when"]!["not"]!["in"]![0]!.GetValue<string>());
        Assert.Equal(3, steps[2]!["choose"]![0]!["when"]!["all"]![0]!["gt"]![0]!.GetValue<int>());
        Assert.Equal("n", steps[2]!["choose"]![0]!["when"]!["all"]![1]!["exists"]![0]!.GetValue<string>());
        Assert.True(steps[2]!["choose"]![0]!["steps"]![0]!["args"]!["x"]!["y"]![0]!.GetValue<bool>());
        Assert.Equal("not json", steps[3]!["args"]!.GetValue<string>());
        Assert.Null(steps[4]!["args"]);
        Assert.Equal(0, sdk.Registry.Count);

        var binding = Bind(ToolGraphSchemaProviderTests.Plan, call);
        Assert.Empty(binding.Errors);
        Assert.Equal(JsonValueKind.Object, binding.EffectiveJson.GetProperty("steps")[0].GetProperty("args").ValueKind);
    }

    [Fact]
    public async Task CallsOfToolsWithoutOpenValues_AreLeftAsTheSdkParsedThem()
    {
        var sdk = new SdkSimulation { ResponseArguments = """{"operation":{"action":"get"}}""" };

        var call = await sdk.CallAsync(streaming: false, GoalFunction(), "goal");

        Assert.Equal("""{"operation":{"action":"get"}}""", JsonSerializer.Serialize(call.Arguments));
    }

    [SkippableFact]
    public async Task Live_GeminiPlansThroughTheGeneratedStepListContract()
    {
        var apiKey = LiveApiKey();
        Skip.If(apiKey is null, "Set GOOGLE_API_KEY, or HPD_LIVE_ENV_FILE to a .env file that defines it, to run the live Gemini test.");

        using var client = GoogleAIProvider.CreateChatClient(apiKey!, "v1beta", new GoogleAIProviderConfig().ValidateAccessToken, LiveModel);
        var plan = ToolGraphSchemaProviderTests.Plan;
        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.User, """
                Make a plan with exactly two steps.
                Step 1: call the tool "search" with args {"query": "HPD Graph", "limit": 5}.
                Step 2: a group of two steps run together: call "fetch" with args {"url": "https://example.com", "retries": 2},
                and call "summarize" with args {"maxWords": 50}.
                Pass each args value as the JSON object given.
                """)],
            new ChatOptions { Tools = [plan], ToolMode = ChatToolMode.RequireSpecific(plan.Name), Temperature = 0 });

        var call = Assert.Single(response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>());
        var binding = Bind(plan, call);
        output.WriteLine("arguments: " + JsonSerializer.Serialize(call.Arguments));
        Assert.True(binding.Errors.Count == 0,
            string.Join("; ", binding.Errors.Select(error => $"{error.Property}: {error.ErrorCode}: {error.ErrorMessage}")));
        output.WriteLine("bound: " + binding.EffectiveJson.GetRawText());

        var steps = binding.EffectiveJson.GetProperty("steps");
        Assert.Equal(2, steps.GetArrayLength());
        Assert.Equal("search", steps[0].GetProperty("call").GetString());
        Assert.Equal("HPD Graph", steps[0].GetProperty("args").GetProperty("query").GetString());
        var group = steps[1].GetProperty("steps");
        Assert.Equal(2, group.GetArrayLength());
        Assert.All(group.EnumerateArray(), step => Assert.Equal(JsonValueKind.Object, step.GetProperty("args").ValueKind));
        Assert.Equal(2, group[0].GetProperty("args").GetProperty("retries").GetInt32());
    }

    private static AIFunctionBindingResult Bind(AIFunction function, FunctionCallContent call) =>
        ((HPDAIFunctionFactory.HPDAIFunction)function).ArgumentBinder!(JsonSerializer.SerializeToElement(call.Arguments));

    private static JsonObject JsonText(string? description) => new()
    {
        ["type"] = "string",
        ["description"] = description is null ? "Write this value as JSON text." : description + " Write this value as JSON text."
    };

    private static AIFunction GoalFunction()
    {
        var registration = typeof(AgentGoalToolHarness).Assembly.GetTypes().Single(type => type.Name == "AgentGoalToolHarnessRegistration");
        var create = registration.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == "CreateToolHarness" && method.GetParameters().Length == 3);
        return Assert.Single((IEnumerable<AIFunction>)create.Invoke(null, [new AgentGoalToolHarness(), null, null])!);
    }

    private static ChatMessage[] Messages() => [new(ChatRole.User, "plan")];

    private static string? LiveApiKey()
    {
        if (System.Environment.GetEnvironmentVariable("GOOGLE_API_KEY") is { Length: > 0 } key)
            return key;
        if (System.Environment.GetEnvironmentVariable("HPD_LIVE_ENV_FILE") is not { Length: > 0 } path || !File.Exists(path))
            return null;
        return File.ReadLines(path)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("GOOGLE_API_KEY=", StringComparison.Ordinal))
            .Select(line => line["GOOGLE_API_KEY=".Length..].Trim().Trim('"'))
            .FirstOrDefault(value => value.Length > 0);
    }

    /// <summary>
    /// The SDK's own request conversion and response parsing, with the HTTP exchange replaced: the request body is
    /// built with <c>ToGenerateContentRequest</c>, rewritten by HPD's platform adapter as it would be before
    /// sending, and the reply is parsed with <c>ToChatResponse</c> or <c>ToChatResponseUpdate</c>.
    /// </summary>
    private sealed class SdkSimulation : IChatClient
    {
        private readonly GoogleImageToolResultPlatformAdapter _adapter;

        public SdkSimulation(GoogleImageToolResultPlatformAdapter? adapter = null)
        {
            _adapter = adapter ?? new("test", "v1beta", false, "gemini-3-flash-preview");
            Client = new GoogleJsonSchemaChatClient(this, Registry);
        }

        public GoogleImageToolResultPlatformAdapter Adapter => _adapter;

        public GoogleJsonSchemaRegistry Registry => _adapter.Schemas;

        public IChatClient Client { get; }

        public JsonObject? Body { get; private set; }

        public string? ResponseArguments { get; init; }

        public JsonObject SingleDeclaration() =>
            Assert.Single(Body!["tools"]![0]!["functionDeclarations"]!.AsArray())!.AsObject();

        public async Task<FunctionCallContent> CallAsync(bool streaming, AIFunction tool, string? name = null)
        {
            var options = new ChatOptions { Tools = [tool] };
            IEnumerable<AIContent> contents;
            if (streaming)
            {
                var collected = new List<AIContent>();
                await foreach (var update in Client.GetStreamingResponseAsync(Messages(), options))
                    collected.AddRange(update.Contents);
                contents = collected;
            }
            else
            {
                contents = (await Client.GetResponseAsync(Messages(), options)).Messages.SelectMany(message => message.Contents);
            }

            var call = Assert.Single(contents.OfType<FunctionCallContent>());
            Assert.Equal(name ?? tool.Name, call.Name);
            return call;
        }

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await SendAsync(messages, options, cancellationToken);
            return Reply(options).ToChatResponse(options)!;
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await SendAsync(messages, options, cancellationToken);
            yield return TextReply().ToChatResponseUpdate(options);
            yield return Reply(options).ToChatResponseUpdate(options);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        private async Task SendAsync(IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                "https://generativelanguage.googleapis.com/v1beta/models/gemini-3-flash-preview:generateContent")
            {
                Content = new StringContent(JsonSerializer.Serialize(messages.ToGenerateContentRequest(options), SdkJson), Encoding.UTF8, "application/json")
            };
            await ((IPlatformAdapter)_adapter).AddAuthorizationAsync(request, false, cancellationToken);
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
        }

        private static GenerateContentResponse TextReply() =>
            JsonSerializer.Deserialize<GenerateContentResponse>("""{"candidates":[{"content":{"role":"model","parts":[{"text":"ok"}]}}]}""", SdkJson)!;

        private GenerateContentResponse Reply(ChatOptions? options)
        {
            if (ResponseArguments is null)
                return TextReply();

            var name = ((AIFunctionDeclaration)options!.Tools![0]).Name;
            var reply = new JsonObject
            {
                ["candidates"] = new JsonArray(new JsonObject
                {
                    ["content"] = new JsonObject
                    {
                        ["role"] = "model",
                        ["parts"] = new JsonArray(new JsonObject
                        {
                            ["functionCall"] = new JsonObject { ["name"] = name, ["args"] = JsonNode.Parse(ResponseArguments) }
                        })
                    }
                })
            };
            return JsonSerializer.Deserialize<GenerateContentResponse>(reply.ToJsonString(), SdkJson)!;
        }
    }

    private sealed class SchemaDeclaration(string name, string schema) : AIFunctionDeclaration
    {
        public override string Name => name;
        public override string Description => "probe";
        public override JsonElement JsonSchema { get; } = JsonDocument.Parse(schema).RootElement.Clone();
    }
}
