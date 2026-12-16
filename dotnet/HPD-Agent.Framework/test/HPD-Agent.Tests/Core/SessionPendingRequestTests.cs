using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>A session's pending requests are found whichever of its threads raised them.</summary>
public sealed class SessionPendingRequestTests
{
    [Fact]
    public async Task PendingRequests_AreFoundAcrossASessionsThreads()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Erase", "call_1", new Dictionary<string, object?>());
        client.EnqueueToolCall("Erase", "call_2", new Dictionary<string, object?>());
        client.EnqueueTextResponse("done");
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
        var main = (await runtime.CreateSessionAsync()).Key;
        var sessionId = main.SessionId;
        var otherSession = (await runtime.CreateSessionAsync()).SessionId;

        var second = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "second")).ThreadId);
        await using var requests = runtime.Subscribe<PermissionRequestEvent>(sessionId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var firstRun = runtime.RunAsync("erase it", main.SessionId, main.ThreadId, cancellationToken: timeout.Token);
        var first = await requests.Reader.ReadAsync(timeout.Token);
        var secondRun = runtime.RunAsync("erase it", second.SessionId, second.ThreadId, cancellationToken: timeout.Token);
        var secondRequest = await requests.Reader.ReadAsync(timeout.Token);

        var pending = runtime.GetPendingRequests(sessionId);
        Assert.Equal(
            new[] { first.RequestId, secondRequest.RequestId }.ToHashSet(),
            pending.Select(snapshot => Assert.IsType<PermissionRequestEvent>(snapshot.Request).RequestId).ToHashSet());
        Assert.Equal(
            new[] { main.ThreadId, second.ThreadId }.ToHashSet(),
            pending.Select(snapshot => ((PermissionRequestEvent)snapshot.Request).ThreadId).ToHashSet());
        Assert.Empty(runtime.GetPendingRequests(otherSession));

        foreach (var request in new[] { first, secondRequest })
        {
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
        }
        await firstRun;
        await secondRun;
        Assert.Empty(runtime.GetPendingRequests(sessionId));
    }
}
