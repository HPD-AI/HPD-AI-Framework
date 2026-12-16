using FluentAssertions;
using HPD.Agent.AspNetCore.DependencyInjection;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Validation;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace HPD.Agent.AspNetCore.Tests.Unit;

/// <summary>AddHPDAgentRuntime: one hosted runtime per name, built from a runtime recipe that registers its agents.</summary>
public sealed class HPDAgentRegistrationTests
{
    [Fact]
    public async Task AddHPDAgentRuntime_BuildsTheRuntimeAtStartup_AndStopsItAtShutdown()
    {
        var probe = new LifecycleProbe();
        await using var provider = BuildProvider(services => services.AddHPDAgentRuntime(
            "hosted",
            runtime => runtime
                .AddAgent("assistant", TestAgentDefinitions.Create("assistant"))
                .WithMiddleware(probe)));
        var host = provider.GetRequiredKeyedService<HPDAgentHost>("hosted");
        host.IsStarted.Should().BeFalse();

        await StartAsync(provider);
        host.Runtime.DefaultAgentId.Should().Be("assistant");
        probe.Starts.Should().Be(1);

        await StopAsync(provider);
        probe.Stops.Should().Be(1);
    }

    [Fact]
    public async Task RuntimeName_IsNotAnAgentId()
    {
        await using var provider = BuildProvider(services => services.AddHPDAgentRuntime(
            "support",
            runtime => runtime
                .AddAgent("assistant", TestAgentDefinitions.Create("assistant"), isDefault: true)
                .AddAgent("planner", TestAgentDefinitions.Create("planner"))));
        await StartAsync(provider);

        var runtime = provider.GetRequiredKeyedService<HPDAgentHost>("support").Runtime;
        runtime.DefaultAgentId.Should().Be("assistant");
        (await runtime.Agents.ListAsync()).Select(static agent => agent.Id)
            .Should().BeEquivalentTo(["assistant", "planner"]);
        (await runtime.Agents.GetAsync("support")).Should().BeNull();
        await StopAsync(provider);
    }

    [Fact]
    public async Task UnnamedRuntime_RegistersOnlyTheRecipesAgents()
    {
        await using var provider = BuildProvider(services => services.AddHPDAgentRuntime(
            runtime => runtime.AddAgent("assistant", TestAgentDefinitions.Create("assistant"))));
        await StartAsync(provider);

        var host = provider.GetRequiredService<HPDAgentHost>();
        host.Name.Should().BeEmpty();
        (await host.Runtime.Agents.ListAsync()).Should().ContainSingle()
            .Which.Id.Should().Be("assistant");
        (await host.Runtime.Agents.GetAsync("default")).Should().BeNull();
        await StopAsync(provider);
    }

    [Fact]
    public async Task RuntimeWithoutCodeAgents_HasNoDefaultAgent()
    {
        var root = Path.Combine(Path.GetTempPath(), $"hpd-host-stored-{Guid.NewGuid():N}");
        try
        {
            await using var provider = BuildProvider(services => services.AddHPDAgentRuntime(
                "stored",
                runtime => runtime.WithAgentStore(new JsonAgentStore(root))));
            await StartAsync(provider);

            var runtime = provider.GetRequiredKeyedService<HPDAgentHost>("stored").Runtime;
            runtime.DefaultAgentId.Should().BeNull();
            (await runtime.Agents.ListAsync()).Should().BeEmpty();
            var unnamed = () => runtime.GetAgentAsync(null);
            await unnamed.Should().ThrowAsync<NoDefaultAgentException>();
            await StopAsync(provider);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NamedRuntimes_AreIndependentRuntimes()
    {
        await using var provider = BuildProvider(services => services
            .AddHPDAgentRuntime("first", runtime => runtime.AddAgent("first", TestAgentDefinitions.Create("first")))
            .AddHPDAgentRuntime("second", runtime => runtime.AddAgent("second", TestAgentDefinitions.Create("second"))));
        await StartAsync(provider);

        var first = provider.GetRequiredKeyedService<HPDAgentHost>("first");
        var second = provider.GetRequiredKeyedService<HPDAgentHost>("second");

        first.Runtime.Should().NotBeSameAs(second.Runtime);
        first.Store.Should().NotBeSameAs(second.Store);
        provider.GetRequiredService<HPDAgentHost>().Should().BeSameAs(first, "the first registration is the default");
        await StopAsync(provider);
    }

    [Fact]
    public void AddHPDAgentRuntime_RequiresARecipe()
    {
        var services = new ServiceCollection();

        var unnamed = () => services.AddHPDAgentRuntime((Action<AgentRuntimeBuilder>)null!);
        var named = () => services.AddHPDAgentRuntime("hosted", (Action<IServiceProvider, AgentRuntimeBuilder>)null!);

        unnamed.Should().Throw<ArgumentNullException>();
        named.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task Recipe_ReadsADefinitionFileThroughTheApplicationsProviderComposition()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hpd-host-agent-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, """
        name: Hosted YAML Agent
        systemInstructions: Run from hosting config.
        maxAgenticIterations: 7
        """);
        try
        {
            await using var provider = BuildProvider(services => services.AddHPDAgentRuntime(
                "hosted",
                (app, runtime) => runtime.AddAgent(
                    "assistant",
                    HpdAgentConfigSerializer.ReadFileWithSource(path, app.GetRequiredService<ProviderComposition>())!)));
            await StartAsync(provider);

            var agent = await provider.GetRequiredKeyedService<HPDAgentHost>("hosted").Runtime.GetAgentAsync("assistant");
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
    public async Task Recipe_BindsADefinitionFromConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["agent:name"] = "Hosted IConfiguration Agent",
                ["agent:systemInstructions"] = "Run from IConfiguration."
            })
            .Build();
        await using var provider = BuildProvider(services => services.AddHPDAgentRuntime(
            "configured",
            (app, runtime) => runtime.AddAgent(
                "assistant",
                HpdAgentConfigSerializer.Deserialize(
                    configuration.GetSection("agent"),
                    app.GetRequiredService<ProviderComposition>())!)));
        await StartAsync(provider);

        (await provider.GetRequiredKeyedService<HPDAgentHost>("configured").Runtime.GetAgentAsync("assistant")).Config!.Name
            .Should().Be("Hosted IConfiguration Agent");
        await StopAsync(provider);
    }

    [Fact]
    public async Task DefinitionAboveTheHostLimit_FailsStartup()
    {
        var definition = TestAgentDefinitions.Create("limited");
        definition = definition with { MaxAgenticIterations = 500 };
        await using var provider = BuildProvider(services => services.AddHPDAgentRuntime(
            "limited",
            runtime => runtime
                .AddAgent("limited", definition)
                .WithDefinitionValidationLimits(new AgentConfigValidationLimits { MaximumAgenticIterations = 10 })));

        var start = () => StartAsync(provider);

        await start.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public void AddHPDAgentRuntime_RegistersJsonOptionsWithTheRunConfigConverter()
    {
        using var provider = BuildProvider(services => services.AddHPDAgentRuntime(
            "json",
            runtime => runtime.AddAgent("json", TestAgentDefinitions.Create("json"))));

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
