using HPD.Agent.Middleware;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using HPD.Agent.Tests.Infrastructure;

namespace HPD.Agent.Tests.Middleware;

public sealed class ConfiguredMiddlewareTests
{
    [Fact]
    public async Task ConfiguredMiddlewares_ResolveAndPreserveOrder()
    {
        var config = new AgentConfig
        {
            Name = "configured-middleware",
            Middlewares =
            [
                "TestConfiguredFirst",
                "TestConfiguredSecond"
            ]
        };

        await using var agent = await new AgentRuntimeBuilder()
            .AddAgent(config.Name, config
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();

        var configured = (await agent.GetAgentAsync()).Middlewares
            .Where(static middleware => middleware is TestConfiguredFirst or TestConfiguredSecond)
            .Select(static middleware => middleware.GetType())
            .ToArray();

        Assert.Equal(
            [typeof(TestConfiguredFirst), typeof(TestConfiguredSecond)],
            configured);
    }

    [Theory]
    [InlineData(false, "middleware_config_not_supported")]
    [InlineData(true, "middleware_config_not_supported")]
    public async Task SuppliedConfiguration_IsNeverSilentlyIgnored(bool addBuilderInstance, string expectedCode)
    {
        using var json = JsonDocument.Parse("{\"enabled\":true}");
        var builder = new AgentConfig
        {
            Middlewares = [new MiddlewareReference { Name = "TestConfiguredFirst", Config = json.RootElement.Clone() }]
        }.WithChatClient(new FakeChatClient());
        var builderRuntime = new AgentRuntimeBuilder();
        if (addBuilderInstance) builderRuntime.WithMiddleware(new TestConfiguredFirst());

        var exception = await Assert.ThrowsAsync<AgentRunConfigurationException>(() => builderRuntime.AddAgent(builder.Name, builder).BuildWithDefaultAgentAsync());
        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        var failure = Assert.IsType<AgentRunConfigurationException>(Assert.Single(aggregate.InnerExceptions));
        Assert.Equal(expectedCode, failure.Code);
    }

    [Fact]
    public async Task ConfigurableMiddleware_ConflictsWithDiRegistration()
    {
        using var json = JsonDocument.Parse("{}");
        using var services = new ServiceCollection().AddSingleton<TestConfigurable>().BuildServiceProvider();
        var builder = new AgentConfig
        {
            Middlewares = [new MiddlewareReference { Name = "TestConfigurable", Config = json.RootElement.Clone() }]
        }.WithChatClient(new FakeChatClient());
        var builderRuntime = new AgentRuntimeBuilder().WithServiceProvider(services);

        var exception = await Assert.ThrowsAsync<AgentRunConfigurationException>(() => builderRuntime.AddAgent(builder.Name, builder).BuildWithDefaultAgentAsync());
        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        var failure = Assert.IsType<AgentRunConfigurationException>(Assert.Single(aggregate.InnerExceptions));
        Assert.Equal("middleware_config_conflict", failure.Code);
    }

    [Fact]
    public async Task MiddlewareIdentity_IsCaseSensitive()
    {
        var config = new AgentConfig { Middlewares = ["testconfiguredfirst"] };
        var exception = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            new AgentRuntimeBuilder()
                .AddAgent(config.Name, config
                    .WithChatClient(new FakeChatClient()))
                .BuildWithDefaultAgentAsync());
        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        var failure = Assert.IsType<AgentRunConfigurationException>(Assert.Single(aggregate.InnerExceptions));
        Assert.Equal("middleware_not_found", failure.Code);
    }

    [Fact]
    public async Task UnknownConfiguredMiddleware_FailsTheBuild()
    {
        var config = new AgentConfig
        {
            Name = "unknown-middleware",
            Middlewares = ["TestMiddlewareThatDoesNotExist"]
        };

        var exception = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            new AgentRuntimeBuilder()
                .AddAgent(config.Name, config
                    .WithChatClient(new FakeChatClient()))
                .BuildWithDefaultAgentAsync());

        Assert.Equal("middleware_configuration_invalid", exception.Code);
        Assert.Equal("middlewares", exception.Path);
        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        var failure = Assert.IsType<AgentRunConfigurationException>(Assert.Single(aggregate.InnerExceptions));
        Assert.Equal("middleware_not_found", failure.Code);
        Assert.Equal("middlewares[0]", failure.Path);
    }

    [Fact]
    public async Task ChildDefinitionMiddleware_SupersedesTheRuntimeInstanceOfTheSameType()
    {
        await using var parent = await new AgentRuntimeBuilder()
            .WithMiddleware(new TestConfiguredFirst())
            .WithMiddleware(new TestConfiguredSecond())
            .AddAgent("parent", new AgentConfig { Name = "parent" }
                .WithChatClient(new FakeChatClient()))
            .BuildAsync();
        var sharedFirst = Assert.Single((await parent.GetAgentAsync()).Middlewares.OfType<TestConfiguredFirst>());
        var sharedSecond = Assert.Single((await parent.GetAgentAsync()).Middlewares.OfType<TestConfiguredSecond>());
        using var settings = JsonDocument.Parse("{\"limit\":7}");
        var catalog = parent.Catalog!;
        catalog.RegisterCode("test/declares", new AgentConfig
        {
            Name = "declares",
            Middlewares =
            [
                "TestConfiguredFirst",
                new MiddlewareReference { Name = "TestConfigurable", Config = settings.RootElement.Clone() }
            ]
        }, "test");
        catalog.RegisterCode("test/plain", new AgentConfig { Name = "plain" }, "test");

        var declaring = await catalog.GetOrBuildAsync("test/declares", CancellationToken.None);
        var plain = await catalog.GetOrBuildAsync("test/plain", CancellationToken.None);

        // The declared middleware replaces the shared instance; undeclared runtime middleware stays shared.
        Assert.NotSame(sharedFirst, Assert.Single(declaring.Middlewares.OfType<TestConfiguredFirst>()));
        Assert.Same(sharedSecond, Assert.Single(declaring.Middlewares.OfType<TestConfiguredSecond>()));
        Assert.Equal(7, Assert.Single(declaring.Middlewares.OfType<TestConfigurable>()).Config.AgentDefaults.Limit);
        Assert.Same(sharedFirst, Assert.Single(plain.Middlewares.OfType<TestConfiguredFirst>()));
        Assert.Same(sharedSecond, Assert.Single(plain.Middlewares.OfType<TestConfiguredSecond>()));
        Assert.Empty(plain.Middlewares.OfType<TestConfigurable>());
    }

    [Fact]
    public async Task UnresolvableConfiguredMiddleware_FailsTheBuild()
    {
        var config = new AgentConfig
        {
            Name = "unresolved-middleware",
            Middlewares = ["TestDependencyOnly"]
        };

        var exception = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            new AgentRuntimeBuilder()
                .AddAgent(config.Name, config
                    .WithChatClient(new FakeChatClient()))
                .BuildWithDefaultAgentAsync());

        Assert.Equal("middleware_configuration_invalid", exception.Code);
        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        var failure = Assert.IsType<AgentRunConfigurationException>(Assert.Single(aggregate.InnerExceptions));
        Assert.Equal("middleware_unresolved", failure.Code);
        Assert.Contains(nameof(TestDependencyOnly), failure.Message);
    }
}

[Middleware("TestConfiguredFirst")]
public sealed class TestConfiguredFirst : IAgentMiddleware;

[Middleware("TestConfiguredSecond")]
public sealed class TestConfiguredSecond : IAgentMiddleware;

public sealed record TestConfigurableConfig
{
    [RunOverridable] public int Limit { get; init; } = 3;
}

[Middleware("TestConfigurable")]
public sealed class TestConfigurable(IConfig<TestConfigurableConfig> config) : IAgentMiddleware
{
    public IConfig<TestConfigurableConfig> Config { get; } = config;
}

[Middleware("TestDependencyOnly")]
public sealed class TestDependencyOnly : IAgentMiddleware
{
    public TestDependencyOnly(IServiceProvider services, string value)
    {
    }
}
