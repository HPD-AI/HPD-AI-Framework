using System.Runtime.InteropServices;
using System.Text.Json;
using HPD.Agent.FFI;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.FFI;

public sealed class NativeAgentExecutionFFITests
{
    [Fact]
    public async Task RunAgentStreaming_RoutesCallbackPermissionResponseAndThreadState()
    {
        var fakeClient = new FakeChatClient();
        fakeClient.EnqueueToolCall(
            "SensitiveTool",
            "call_1",
            new Dictionary<string, object?> { ["target"] = "fixture" });
        fakeClient.EnqueueTextResponse("permission accepted");

        var tool = HPDAIFunctionFactory.Create(
            static (arguments, _, cancellationToken) =>
                Task.FromResult<object?>($"tool executed for {arguments["target"]}"),
            new HPDAIFunctionFactoryOptions
            {
                Name = "SensitiveTool",
                Description = "A sensitive tool requiring FFI permission approval",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("permission_tool"),
            });

        var config = new AgentConfig
        {
            Name = "FFIAgent",
            MaxAgenticIterations = 5,
            Clients = new ClientsSettings
            {
                Chat = new ChatClientSettings
                {
                    Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" },
                    ModelName = "test-model",
                },
            },
            AgenticLoop = new AgenticLoopConfig
            {
                MaxTurnDuration = TimeSpan.FromSeconds(10),
            },
        };
        config.Clients = config.Clients with { Chat = config.Clients.Chat with { Override = ClientOverride<IChatClient>.Borrow(fakeClient, "test", "local", "test.adapter") } };

        var builder = config;
        var builderRuntime = new AgentRuntimeBuilder().WithProviderRegistry(new TestProviderRegistry(fakeClient));
        builder.Functions = [(Microsoft.Extensions.AI.AIFunction)tool];
        var agent = await builderRuntime.WithEventComposition(HPD.Agent.Tests.TestEventApplication.Composition).WithPermissions().AddAgent(builder.Name, builder).BuildAsync(CancellationToken.None);

        var agentHandle = NativeExports.RegisterManagedAgentForTesting(agent);
        var threadHandle = NativeExports.CreateConversationThreadForTesting(agentHandle);
        var streamEvents = new List<string>();
        var sawEndOfStream = false;
        var approvedRequestId = string.Empty;

        try
        {
            StreamCallback callback = (_, eventJsonPtr) =>
            {
                if (eventJsonPtr == IntPtr.Zero)
                {
                    sawEndOfStream = true;
                    return;
                }

                var eventJson = Marshal.PtrToStringUTF8(eventJsonPtr)
                    ?? throw new InvalidOperationException("FFI callback event JSON was null.");
                streamEvents.Add(eventJson);

                using var document = JsonDocument.Parse(eventJson);
                var root = document.RootElement.GetProperty("event");
                var type = root.GetProperty("type").GetString();
                if (type == "PERMISSION_REQUEST")
                {
                    approvedRequestId = root.GetProperty("requestId").GetString()
                        ?? throw new InvalidOperationException("Permission request omitted requestId.");

                    var responded = NativeExports.RespondToPermissionForTesting(
                        agentHandle,
                        approvedRequestId,
                        sourceName: root.GetProperty("sourceName").GetString()!,
                        choiceId: root.GetProperty("choices").EnumerateArray().First(choice => choice.GetProperty("kind").GetString() == "Allow").GetProperty("id").GetString()!);

                    Assert.Equal(1, responded);
                }
            };

            var result = NativeExports.RunAgentStreamingForTesting(
                agentHandle,
                "Use the sensitive tool",
                threadHandle,
                callback,
                IntPtr.Zero);

            Assert.True(result == 1, string.Join("\n", streamEvents));
            Assert.True(sawEndOfStream);
            Assert.NotEmpty(approvedRequestId);
            Assert.Contains(streamEvents, json => json.Contains("\"type\":\"PERMISSION_REQUEST\"", StringComparison.Ordinal));
            Assert.Contains(streamEvents, json => json.Contains("\"type\":\"TOOL_CALL_RESULT\"", StringComparison.Ordinal));
            Assert.Contains(streamEvents, json => json.Contains("\"type\":\"TEXT_DELTA\"", StringComparison.Ordinal) &&
                                                  json.Contains("permission accepted", StringComparison.Ordinal));
            Assert.True(NativeExports.GetMessageCountForTesting(threadHandle) >= 2);
        }
        finally
        {
            NativeExports.DestroyHandleForTesting(threadHandle);
            NativeExports.DestroyHandleForTesting(agentHandle);
        }
    }
}
