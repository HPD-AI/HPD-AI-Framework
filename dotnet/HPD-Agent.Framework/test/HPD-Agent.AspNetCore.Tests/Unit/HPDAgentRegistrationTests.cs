using FluentAssertions;
using HPD.Agent.AspNetCore.DependencyInjection;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Validation;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace HPD.Agent.AspNetCore.Tests.Unit;

/// <summary>AddHPDAgent: one hosted runtime per name, built from a definition and a builder recipe.</summary>
public sealed class HPDAgentRegistrationTests
{
    [Fact]
    public async Task AddHPDAgent_BuildsTheRuntimeAtStartup_AndStopsItAtShutdown()
    {
        var probe = new LifecycleProbe();
        await using var provider = BuildProvider(services => services.AddHPDAgent(
            "hosted",
            TestAgentDefinitions.Create("hosted"),
            agent => agent.WithMiddleware(probe)));
        var host = provider.GetRequiredKeyedService<HPDAgentHost>("hosted");
        host.IsStarted.Should().BeFalse();

        await StartAsync(provider);
        host.Runtime.DefaultAgentId.Should().Be("hosted");
        probe.Starts.Should().Be(1);

        await StopAsync(provider);
        probe.Stops.Should().Be(1);
    }

    [Fact]
    public async Task NamedProfiles_AreIndependentRuntimes()
    {
        await using var provider = BuildProvider(services => services
            .AddHPDAgent("first", TestAgentDefinitions.Create("first"))
            .AddHPDAgent("second", TestAgentDefinitions.Create("second")));
        await StartAsync(provider);

        var first = provider.GetRequiredKeyedService<HPDAgentHost>("first");
        var second = provider.GetRequiredKeyedService<HPDAgentHost>("second");

        first.Runtime.Should().NotBeSameAs(second.Runtime);
        first.Store.Should().NotBeSameAs(second.Store);
        provider.GetRequiredService<HPDAgentHost>().Should().BeSameAs(first, "the first registration is the default");
        await StopAsync(provider);
    }

    [Fact]
    public async Task AddHPDAgentFromFile_ReadsTheDefaultAgentAtStartup()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hpd-host-agent-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, """
        name: Hosted YAML Agent
        systemInstructions: Run from hosting config.
        maxAgenticIterations: 7
        """);
        try
        {
            await using var provider = BuildProvider(services => services.AddHPDAgentFromFile("hosted", path));
            await StartAsync(provider);

            var agent = await provider.GetRequiredKeyedService<HPDAgentHost>("hosted").Runtime.GetAgentAsync(null);
            agent.Config!.Name.Should().Be("Hosted YAML Agent");
            agent.Config.MaxAgenticIterations.Should().Be(7);
            await StopAsync(provider);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task AddHPDAgentFromConfiguration_BindsTheDefaultAgent()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["agent:name"] = "Hosted IConfiguration Agent",
                ["agent:systemInstructions"] = "Run from IConfiguration."
            })
            .Build();
        await using var provider = BuildProvider(services =>
            services.AddHPDAgentFromConfiguration("configured", configuration.GetSection("agent")));
        await StartAsync(provider);

        (await provider.GetRequiredKeyedService<HPDAgentHost>("configured").Runtime.GetAgentAsync(null)).Config!.Name
            .Should().Be("Hosted IConfiguration Agent");
        await StopAsync(provider);
    }

    [Fact]
    public async Task DefinitionAboveTheHostLimit_FailsStartup()
    {
        var definition = TestAgentDefinitions.Create("limited");
        definition.MaxAgenticIterations = 500;
        await using var provider = BuildProvider(services => services.AddHPDAgent(
            "limited",
            definition,
            agent => agent.WithDefinitionValidationLimits(new AgentConfigValidationLimits { MaximumAgenticIterations = 10 })));

        var start = () => StartAsync(provider);

        await start.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public void AddHPDAgent_RegistersJsonOptionsWithTheRunConfigConverter()
    {
        using var provider = BuildProvider(services => services.AddHPDAgent("json", TestAgentDefinitions.Create("json")));

        var options = provider.GetRequiredService<IOptions<JsonOptions>>().Value;

        options.SerializerOptions.IsReadOnly.Should().BeTrue();
        options.SerializerOptions.Converters.Should().Contain(converter => converter.GetType().Name == "AgentRunConfigJsonConverter");
    }

    private static ServiceProvider BuildProvider(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTestApplicationCompositions(new FakeChatClient());
        configure(services);
        return services.BuildServiceProvider();
    }

    private static async Task StartAsync(IServiceProvider provider)
    {
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StartAsync(CancellationToken.None);
    }

    private static async Task StopAsync(IServiceProvider provider)
    {
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StopAsync(CancellationToken.None);
    }

    private sealed class LifecycleProbe : IAgentMiddleware
    {
        public int Starts;
        public int Stops;

        public Task BeforeStartAsync(BeforeStartContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Starts);
            return Task.CompletedTask;
        }

        public Task AfterStoppedAsync(AfterStoppedContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Stops);
            return Task.CompletedTask;
        }
    }
}
