using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent;
using System.ComponentModel;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;
using HPD.Events.Core;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>A scripted multi-call tool loop through a tool harness, with the tool events it journals.</summary>
public sealed class ToolHarnessFunctionCallingTests
{
    [Fact]
    public async Task AgentIterations_MathToolHarness_ExecutesMultipleToolCallsAndPersistsToolHarnessEvents()
    {
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        var chatClient = new ScriptedToolLoopChatClient();
        chatClient.EnqueueToolCall("Add", "call-add", new Dictionary<string, object?>
        {
            ["left"] = 2,
            ["right"] = 3
        });
        chatClient.EnqueueToolCall("Multiply", "call-multiply", new Dictionary<string, object?>
        {
            ["left"] = 5,
            ["right"] = 4
        });
        chatClient.EnqueueTextResponse("The answer is 20.");

        var agent = await new AgentRuntimeBuilder()
            .WithSessionStore(store)
            .AddAgent("function-validation-agent", CreateConfig()
                .WithChatClient(chatClient)
                .WithName("function-validation-agent")
                .WithToolHarness<ArithmeticToolHarness>())
            .BuildAsync();

        var first = (await agent.CreateSessionAsync("function-session")).Key;

        await agent.RunAsync(
            "Use math tools to add 2 and 3, then multiply the result by 4.",
            first.SessionId,
            first.ThreadId);

        var events = await store.CollectThreadEventsAsync(first.SessionId, first.ThreadId);
        Assert.NotNull(events);

        var starts = events.OfType<ToolCallStartEvent>().ToArray();
        var args = events.OfType<ToolCallArgsEvent>().ToArray();
        var results = events.OfType<ToolCallResultEvent>().ToArray();
        var ends = events.OfType<ToolCallEndEvent>().ToArray();

        Assert.Collection(
            starts,
            start =>
            {
                Assert.Equal("call-add", start.CallId);
                Assert.Equal("Add", start.Name);
                Assert.Equal(nameof(ArithmeticToolHarness), start.ToolHarnessName);
            },
            start =>
            {
                Assert.Equal("call-multiply", start.CallId);
                Assert.Equal("Multiply", start.Name);
                Assert.Equal(nameof(ArithmeticToolHarness), start.ToolHarnessName);
            });

        Assert.Collection(
            args,
            arg =>
            {
                Assert.Equal("call-add", arg.CallId);
                AssertJsonProperty(arg.ArgsJson, "left", 2);
                AssertJsonProperty(arg.ArgsJson, "right", 3);
            },
            arg =>
            {
                Assert.Equal("call-multiply", arg.CallId);
                AssertJsonProperty(arg.ArgsJson, "left", 5);
                AssertJsonProperty(arg.ArgsJson, "right", 4);
            });

        Assert.Collection(
            ends,
            end => Assert.Equal("call-add", end.CallId),
            end => Assert.Equal("call-multiply", end.CallId));

        Assert.Collection(
            results,
            result =>
            {
                Assert.Equal("call-add", result.CallId);
                Assert.Equal(nameof(ArithmeticToolHarness), result.ToolHarnessName);
                Assert.Contains("5", result.Result.Text ?? string.Empty);
            },
            result =>
            {
                Assert.Equal("call-multiply", result.CallId);
                Assert.Equal(nameof(ArithmeticToolHarness), result.ToolHarnessName);
                Assert.Contains("20", result.Result.Text ?? string.Empty);
            });

        var thread = await store.ProjectThreadAsync(first.SessionId, first.ThreadId, ThreadProjectionPurpose.ThreadHistory);
        Assert.NotNull(thread);
        var finalAssistantMessage = Assert.Single(thread.Messages, message =>
            message.Role == ChatRole.Assistant &&
            message.Text == "The answer is 20.");
        Assert.Equal("The answer is 20.", finalAssistantMessage.Text);
        Assert.Equal(3, chatClient.CapturedRequests.Count);
    }

    private static AgentConfig CreateConfig()
        => new()
        {
            Name = "FunctionValidationAgent",
            MaxAgenticIterations = 10,
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference { Key = "test" },
                    ModelName = "test-model"
                }
            },
            AgenticLoop = new AgenticLoopConfig
            {
                MaxTurnDuration = TimeSpan.FromMinutes(1)
            },
            ErrorHandling = new ErrorHandlingConfig
            {
                NormalizeErrors = true
            },
            Resilience = new ResilienceConfig
            {
                Retry = new RetryPolicySection
                {
                    ModelRetries = new() { MaxRetries = 0 },
                    FunctionRetries = new() { MaxRetries = 0 }
                }
            }
        };

    private static void AssertJsonProperty(string json, string propertyName, int expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.TryGetProperty(propertyName, out var property));
        Assert.Equal(expected, property.GetInt32());
    }

    private sealed class ScriptedToolLoopChatClient : IChatClient
    {
        private readonly Queue<QueuedResponse> _responses = new();
        private readonly List<IReadOnlyList<ChatMessage>> _capturedRequests = [];

        public ChatClientMetadata Metadata { get; } = new("test", defaultModelId: "test-model");

        public IReadOnlyList<IReadOnlyList<ChatMessage>> CapturedRequests => _capturedRequests;

        public void EnqueueToolCall(string functionName, string callId, Dictionary<string, object?> arguments)
            => _responses.Enqueue(new QueuedResponse(
                Text: null,
                ToolCall: new FunctionCallContent(callId, functionName, arguments)));

        public void EnqueueTextResponse(string text)
            => _responses.Enqueue(new QueuedResponse(text, ToolCall: null));

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _capturedRequests.Add(chatMessages.ToArray());
            var response = DequeueResponse();
            var message = response.ToolCall is not null
                ? new ChatMessage(ChatRole.Assistant, [response.ToolCall])
                : new ChatMessage(ChatRole.Assistant, response.Text ?? string.Empty);
            return Task.FromResult(new ChatResponse([message]));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _capturedRequests.Add(chatMessages.ToArray());
            var response = DequeueResponse();

            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();

            if (response.ToolCall is not null)
            {
                yield return new ChatResponseUpdate
                {
                    Contents = [response.ToolCall],
                    FinishReason = ChatFinishReason.ToolCalls
                };
                yield break;
            }

            yield return new ChatResponseUpdate
            {
                Contents = [new TextContent(response.Text ?? string.Empty)],
                FinishReason = ChatFinishReason.Stop
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(HPD.Agent.Providers.ProviderClientExecutionIdentity)
                ? new HPD.Agent.Providers.ProviderClientExecutionIdentity
                {
                    ProviderKey = "test",
                    BackendKey = "local",
                    Family = HPD.Agent.Providers.ProviderClientFamily.Chat,
                    ModelName = "test-model",
                    OperationAdapterKey = "test/chat",
                    UsageSemanticsKey = "test",
                    SafeConfigurationFingerprint = "test-fixture"
                }
                : null;

        public void Dispose()
        {
        }

        private QueuedResponse DequeueResponse()
        {
            if (_responses.TryDequeue(out var response))
                return response;

            throw new InvalidOperationException("No scripted chat responses remain.");
        }

        private sealed record QueuedResponse(string? Text, FunctionCallContent? ToolCall);
    }

}

public sealed class ArithmeticToolHarness
{
    [AIFunction]
    [Description("Adds two integers.")]
    public int Add(int left, int right) => left + right;

    [AIFunction]
    [Description("Multiplies two integers.")]
    public int Multiply(int left, int right) => left * right;

    [AIFunction]
    [Description("Subtracts right from left.")]
    public int Subtract(int left, int right) => left - right;
}
