using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using GenerativeAI;
using GenerativeAI.Microsoft;
using HPD.Agent.Providers.GoogleAI;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.Tests;

/// <summary>
/// Several calls to one tool in a Gemini response get distinct call IDs, and their results go back to Gemini under
/// the tool's name, in order. The SDK alone uses the tool name as every call's ID. Replayed HTTP only.
/// </summary>
public sealed class GoogleCallIdTests
{
    private const string Model = "gemini-2.5-flash";

    /// <summary>Three GetOrder calls with different arguments; the second carries Gemini's own call id.</summary>
    private const string ThreeCalls = """
        [{"candidates":[{"content":{"role":"model","parts":[
            {"functionCall":{"name":"GetOrder","args":{"orderId":"A-1"}}},
            {"functionCall":{"id":"gemini-call-2","name":"GetOrder","args":{"orderId":"B-2"}}},
            {"functionCall":{"name":"GetOrder","args":{"orderId":"C-3"}}}]},
          "finishReason":"STOP","index":0}],
          "usageMetadata":{"promptTokenCount":20,"candidatesTokenCount":9,"totalTokenCount":29},"responseId":"r1"}]
        """;

    private const string FinalAnswer = """
        [{"candidates":[{"content":{"role":"model","parts":[{"text":"All three orders shipped."}]},"finishReason":"STOP","index":0}],
          "usageMetadata":{"promptTokenCount":40,"candidatesTokenCount":5,"totalTokenCount":45},"responseId":"r2"}]
        """;

    [Fact]
    public async Task Same_name_calls_in_one_response_get_distinct_call_ids()
    {
        using var client = CreateClient(new SequenceHandler(ThreeCalls));

        var calls = new List<FunctionCallContent>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "orders?")]))
            calls.AddRange(update.Contents.OfType<FunctionCallContent>());

        calls.Should().HaveCount(3);
        calls.Select(static call => call.Name).Should().OnlyContain(static name => name == "GetOrder");
        calls.Select(static call => call.CallId).Should().OnlyHaveUniqueItems();
        calls[1].CallId.Should().Be("gemini-call-2", "Gemini's own id is kept when it sends one");
        calls.Select(static call => call.Arguments!["orderId"]?.ToString()).Should().Equal("A-1", "B-2", "C-3");
    }

    [Fact]
    public async Task Agent_runs_each_same_name_call_and_returns_every_result_to_gemini_in_order()
    {
        var handler = new SequenceHandler(ThreeCalls, FinalAnswer);
        using var client = CreateClient(handler);
        var invoked = new ConcurrentQueue<string>();
        var getOrder = HPDAIFunctionFactory.Create(
            (arguments, _, _) =>
            {
                var orderId = arguments.GetJson().GetProperty("orderId").GetString()!;
                invoked.Enqueue(orderId);
                return Task.FromResult<object?>($"order {orderId}: shipped");
            },
            new HPDAIFunctionFactoryOptions
            {
                Name = "GetOrder",
                Description = "Looks up an order.",
                FunctionPermission = new AIFunctionPermissionDeclaration
                {
                    RequiresPermission = false, Authority = "function/GetOrder", Source = PermissionDeclarationSource.FrameworkDefault
                },
                SchemaProvider = () => System.Text.Json.JsonDocument.Parse(
                    """{"type":"object","properties":{"orderId":{"type":"string"}},"required":["orderId"]}""").RootElement.Clone()
            });
        var config = new AgentConfig { Name = "orders", MaxAgenticIterations = 4 }.WithChatClient(client);
        config = config with { Functions = config.Functions.Add(getOrder) };

        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity("HPD-Agent.Providers.Tests")
            .AddAgent(config.Name, config)
            .BuildAsync();
        var thread = await runtime.CreateSessionAsync();
        var result = await runtime.RunAsync("Where are orders A-1, B-2 and C-3?", thread.SessionId, thread.ThreadId);

        result.Text.Should().Be("All three orders shipped.");
        invoked.Should().BeEquivalentTo(["A-1", "B-2", "C-3"]);
        handler.Bodies.Should().HaveCount(2);

        var contents = JsonNode.Parse(handler.Bodies[1])!["contents"]!.AsArray();
        var calls = contents.SelectMany(static c => c!["parts"]!.AsArray())
            .Where(static p => p!["functionCall"] is not null).Select(static p => p!["functionCall"]!).ToArray();
        var responses = contents.SelectMany(static c => c!["parts"]!.AsArray())
            .Where(static p => p!["functionResponse"] is not null).Select(static p => p!["functionResponse"]!).ToArray();
        calls.Select(static c => c["args"]!["orderId"]!.GetValue<string>()).Should().Equal("A-1", "B-2", "C-3");
        responses.Should().HaveCount(3);
        responses.Select(static r => r["name"]!.GetValue<string>()).Should().OnlyContain(static name => name == "GetOrder");
        responses.Select(static r => r["response"]!.ToJsonString()).Should().SatisfyRespectively(
            first => first.Should().Contain("A-1"),
            second => second.Should().Contain("B-2"),
            third => third.Should().Contain("C-3"));
    }

    /// <summary>The provider's stack, with the SDK model's HttpClient replaced by a replaying one.</summary>
    private static IChatClient CreateClient(HttpMessageHandler handler)
    {
        var client = GoogleAIProvider.CreateChatClient("fixture-key", "v1beta", validateAccessToken: false, Model);
        var sdk = client.GetService<GenerativeAIChatClient>()!;
        var replay = new GenerativeModel(sdk.model.Platform, Model, httpClient: new HttpClient(handler))
        {
            FunctionCallingBehaviour = sdk.model.FunctionCallingBehaviour,
            EnableAutomaticContinuation = sdk.model.EnableAutomaticContinuation
        };
        typeof(GenerativeAIChatClient)
            .GetField("<model>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sdk, replay);
        return client;
    }

    private sealed class SequenceHandler(params string[] responses) : HttpMessageHandler
    {
        private int _next;

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            if (_next >= responses.Length)
                throw new InvalidOperationException("No more replayed responses.");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responses[_next++], Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
        }
    }
}
