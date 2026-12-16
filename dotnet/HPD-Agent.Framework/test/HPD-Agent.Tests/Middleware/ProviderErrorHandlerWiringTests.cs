using HPD.Agent.Middleware.Function;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;

namespace HPD.Agent.Tests.Middleware;

public sealed class ProviderErrorHandlerWiringTests
{
    [Fact]
    public async Task WithRetry_UsesSelectedProviderErrorHandler()
    {
        var config = new AgentConfig { Name = "provider-error-handler" };
        config = config with { Clients = config.Clients with { Chat = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "test" }
        } } };
        var builder = config.WithChatClient(new FakeChatClient()).WithRetry();
        var builderRuntime = new AgentRuntimeBuilder().WithProviderRegistry(new TestProviderRegistry());

        await using var agent = await builderRuntime.AddAgent(builder.Name, builder).BuildAsync();

        var retry = Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<RetryMiddleware>());
        Assert.IsType<TestErrorHandler>(retry.ProviderErrorHandler);
    }
}
