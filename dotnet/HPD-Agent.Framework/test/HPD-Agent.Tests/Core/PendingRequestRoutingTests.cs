using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

public sealed class PendingRequestRoutingTests
{
    [Fact]
    public async Task PendingPermissionRequest_IsFoundByItsThread()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Erase", "call_1", new Dictionary<string, object?>());
        client.EnqueueTextResponse("done");
        var config = new AgentConfig { Name = "asker" };
        config = config.WithChatClientConfig(c => c with { Provider = new ProviderReference { Key = "test" } });
        config = config.WithChatClientConfig(c => c with { ModelName = "test-model" });
        config = config.WithChatClientConfig(c => c with { Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat") });
        config = config with { Functions = config.Functions.Add(HPDAIFunctionFactory.Create(
            async (_, _, _) => "erased",
            new HPDAIFunctionFactoryOptions
            {
                Name = "Erase",
                Description = "Erases a value",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("Erase")
            })) };
        var builder = new AgentRuntimeBuilder().WithProviderRegistry(new TestProviderRegistry(client));
        builder.WithEventComposition(TestEventApplication.Composition)
            .WithSessionStore(new InMemorySessionStore(TestEventApplication.Codec))
            .WithPermissions();
        await using var runtime = await builder.AddAgent("asker", config).BuildAsync();
        var thread = (await runtime.CreateSessionAsync()).Key;
        await using var requests = runtime.Subscribe<PermissionRequestEvent>(thread);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = runtime.RunAsync("erase it", thread.SessionId, thread.ThreadId, cancellationToken: timeout.Token);
        var request = await requests.Reader.ReadAsync(timeout.Token);

        var pending = Assert.Single(runtime.GetPendingRequests(thread));
        Assert.Equal(request.RequestId, Assert.IsType<PermissionRequestEvent>(pending.Request).RequestId);
        Assert.Empty(runtime.GetPendingRequests(new ThreadKey(thread.SessionId, "other")));

        var answer = await runtime.RunAsync(new RespondInputEvent
        {
            Response = new PermissionResponseEvent(request.RequestId, request.SourceName, "allow_once")
            {
                SessionId = request.SessionId,
                ThreadId = request.ThreadId,
                ThreadExecutionId = request.ThreadExecutionId
            }
        }, timeout.Token);

        Assert.True(Assert.IsType<AgentInputResult.Responded>(answer).Result.Accepted);
        await run;
        Assert.Empty(runtime.GetPendingRequests(thread));
    }
}
