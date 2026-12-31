using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.Middleware.V2;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests;

/// <summary>End-to-end coverage for middleware settings composed into a harness configuration.</summary>
public sealed class ComposedMiddlewareConfigTests
{
    private const string Serialized = """
        {"toolHarnesses":[{"name":"HPD-Agent.ToolHarness.Runtime.Tests:HPD.Agent.Tests:ComposedSettingsHarness","config":{
          "maxItems":15,
          "middlewares":[{"name":"composedLimit","config":{"limit":7}}]}}]}
        """;

    [Fact]
    public async Task SerializedMiddlewareSettings_ApplyWithoutRedeclaringThemOnTheHarness()
    {
        await using var agent = await Builder(HpdAgentConfigSerializer.Deserialize(Serialized))
            .WithToolHarness<ComposedSettingsHarness>().BuildAgentAsync();
        Assert.Equal("15:7", await Invoke(agent, agent.CaptureRunConfig(null)));
    }

    [Fact]
    public async Task TypedBuilderSettings_ReplaceOwnerFieldsButKeepSerializedMiddlewareSettings()
    {
        await using var agent = await Builder(HpdAgentConfigSerializer.Deserialize(Serialized))
            .WithToolHarness<ComposedSettingsHarness>(options => options.Configure(new ComposedOwnerSettings { MaxItems = 20 }))
            .BuildAgentAsync();
        Assert.Equal("20:7", await Invoke(agent, agent.CaptureRunConfig(null)));
    }

    [Fact]
    public async Task TypedMiddlewareRunOverride_AndIdentityReset_UseTheGeneratedDefinition()
    {
        await using var agent = await Builder(HpdAgentConfigSerializer.Deserialize(Serialized))
            .WithToolHarness<ComposedSettingsHarness>().BuildAgentAsync();

        var typed = new AgentRunConfig();
        typed.Harnesses.For<ComposedSettingsHarness>().Middleware<ComposedLimitMiddleware>()
            .Override(new ComposedLimitSettings { Limit = 3 });
        Assert.Equal("15:3", await Invoke(agent, agent.CaptureRunConfig(typed)));

        var reset = new AgentRunConfig();
        reset.Harnesses.For<ComposedSettingsHarness>().Middleware<ComposedLimitMiddleware>()
            .Override(new ComposedLimitSettings(), "/limit");
        Assert.Equal("15:7", await Invoke(agent, agent.CaptureRunConfig(reset))); // a reset returns to the agent definition, not the library default
    }

    [Theory]
    [InlineData("""{"name":"ComposedSettingsHarness","config":{"middlewares":[{"name":"ComposedLimit","config":{"limit":1}}]}}""", "MiddlewareNotDeclared")]
    [InlineData("""{"name":"ComposedSettingsHarness","config":{"middlewares":[{"name":"composedLimit","config":{"fixedMode":"x"}}]}}""", "override_not_overridable")]
    public async Task InvalidMiddlewareRunPatches_FailBeforeExecution(string entry, string code)
    {
        await using var agent = await Builder().WithToolHarness<ComposedSettingsHarness>().BuildAgentAsync();
        var run = HpdAgentConfigSerializer.DeserializeRunConfig($$"""{"harnesses":[{{entry}}]}""")!;
        var error = Assert.Throws<AgentRunConfigurationException>(() => agent.CaptureRunConfig(run));
        Assert.Equal(code, error.Code);
    }

    private const string GlobalConfig = """
        {"middlewares":[{"name":"globalLimit","config":{"limit":7,"label":"agent"}}]}
        """;

    [Fact]
    public async Task GlobalMiddleware_ReadsAgentDefaultsAndPerRunOverrides()
    {
        await using var agent = await Builder(HpdAgentConfigSerializer.Deserialize(GlobalConfig))
            .WithToolHarness<ComposedSettingsHarness>().BuildAgentAsync();
        var middleware = agent.Middlewares.OfType<GlobalLimitMiddleware>().Single();
        Assert.Equal(7, middleware.Config.AgentDefaults.Limit);

        var serialized = HpdAgentConfigSerializer.DeserializeRunConfig("""
            {"middlewares":[{"name":"globalLimit","config":{"limit":2}}]}
            """)!;
        var current = middleware.Config.For(Context(agent, agent.CaptureRunConfig(serialized)));
        Assert.Equal((2, "agent"), (current.Limit, current.Label));

        var typed = new AgentRunConfig();
        typed.Middlewares.For<GlobalLimitMiddleware>().Override(new GlobalLimitConfig { Limit = 3 });
        Assert.Equal(3, middleware.Config.For(Context(agent, agent.CaptureRunConfig(typed))).Limit);

        var reset = new AgentRunConfig();
        reset.Middlewares.For<GlobalLimitMiddleware>().Override(new GlobalLimitConfig(), "/limit");
        Assert.Equal(7, middleware.Config.For(Context(agent, agent.CaptureRunConfig(reset))).Limit);

        // The instance spans runs; only its configuration varies per run.
        Assert.Same(middleware, agent.Middlewares.OfType<GlobalLimitMiddleware>().Single());
        Assert.Equal(7, middleware.Config.For(Context(agent, agent.CaptureRunConfig(null))).Limit);
    }

    [Theory]
    [InlineData("""{"middlewares":[{"name":"GlobalLimit","config":{"limit":1}}]}""", "MiddlewareNotRegistered")]
    [InlineData("""{"middlewares":[{"name":"globalLimit","config":{"label":"x"}}]}""", "override_not_overridable")]
    [InlineData("""{"middlewares":[{"name":"globalLimit"},{"name":"globalLimit"}]}""", "DuplicateMiddleware")]
    public async Task GlobalMiddleware_InvalidRunEntriesFailBeforeExecution(string run, string code)
    {
        await using var agent = await Builder(HpdAgentConfigSerializer.Deserialize(GlobalConfig))
            .WithToolHarness<ComposedSettingsHarness>().BuildAgentAsync();
        var error = Assert.Throws<AgentRunConfigurationException>(() =>
            agent.CaptureRunConfig(HpdAgentConfigSerializer.DeserializeRunConfig(run)!));
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public async Task BuilderConfiguration_ConstructsConfigurableMiddlewareAndRejectsInstances()
    {
        await using var agent = await Builder()
            .WithMiddleware<GlobalLimitMiddleware>(new GlobalLimitConfig { Limit = 9 })
            .WithToolHarness<ComposedSettingsHarness>(options => options
                .ConfigureMiddleware<ComposedLimitMiddleware>(new ComposedLimitSettings { Limit = 11 }))
            .BuildAgentAsync();
        Assert.Equal(9, agent.Middlewares.OfType<GlobalLimitMiddleware>().Single().Config.AgentDefaults.Limit);
        Assert.Equal("10:11", await Invoke(agent, agent.CaptureRunConfig(null)));

        var instance = new GlobalLimitMiddleware(new GlobalLimitMiddleware.Unbound());
        Assert.Throws<InvalidOperationException>(() => new AgentRuntimeBuilder().WithMiddleware(instance));
    }

    private static FunctionExecutionContext Context(Agent agent, AgentRunConfig config)
    {
        var tool = Assert.Single(agent.DefaultOptions!.Tools!.OfType<AIFunction>(), tool => tool.Name == "ReadComposedSettings");
        var request = MiddlewareTestHelpers.CreateFunctionRequest(tool) with { RunConfig = config };
        return FunctionExecutionContext.CreateChild(MiddlewareTestHelpers.CreateBeforeIterationContext(), request);
    }

    [Fact]
    public async Task MiddlewareThatTakesTheHarnessSettings_ReadsThemAndHasNoneOfItsOwn()
    {
        await using var agent = await Builder(HpdAgentConfigSerializer.Deserialize("""
            {"toolHarnesses":[{"name":"HPD-Agent.ToolHarness.Runtime.Tests:HPD.Agent.Tests:OwnerReadingHarness","config":{"maxItems":15}}]}
            """)).WithToolHarness<OwnerReadingHarness>().BuildAgentAsync();
        var factory = Assert.Single(HPD.Agent.Generated.ToolHarnessRegistry.All,
            static candidate => candidate.ToolHarnessType == typeof(OwnerReadingHarness));
        var descriptor = Assert.Single(factory.EagerMiddleware!);
        Assert.Null(descriptor.Config);

        Assert.Equal(15, Read(null));
        var run = new AgentRunConfig();
        run.Harnesses.For<OwnerReadingHarness>().Override(new ComposedOwnerSettings { MaxItems = 3 });
        Assert.Equal(3, Read(run));

        int Read(AgentRunConfig? config)
        {
            var captured = agent.CaptureRunConfig(config);
            var context = new ToolHarnessActivationContext(factory.ActivationIdentity, "activation", null, captured);
            var middleware = Assert.IsType<OwnerReadingMiddleware>(descriptor.Factory(context).Middleware);
            return middleware.Config.For(context).MaxItems;
        }
    }

    private static AgentConfig Builder(AgentConfig? config = null) =>
        (config ?? new AgentConfig()).WithChatClient(new MiddlewareTestHelpers.TestChatClient());

    private static async Task<object?> Invoke(Agent agent, AgentRunConfig config)
    {
        var tool = Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(Assert.Single(
            agent.DefaultOptions!.Tools!.OfType<AIFunction>(), tool => tool.Name == "ReadComposedSettings"));
        var request = MiddlewareTestHelpers.CreateFunctionRequest(tool) with { RunConfig = config };
        var context = FunctionExecutionContext.CreateChild(MiddlewareTestHelpers.CreateBeforeIterationContext(), request);
        var arguments = new AIFunctionArguments();
        using var json = JsonDocument.Parse("{}");
        arguments.SetJson(json.RootElement.Clone());
        return await tool.InvokeAsync(arguments, context);
    }
}

[AgentConfig]
public sealed partial record ComposedOwnerSettings
{
    [RunConfig(Combine.Replace)] public partial int MaxItems { get; init; } = 10;
}

[AgentConfig]
public sealed partial record ComposedLimitSettings
{
    [RunConfig(Combine.Replace)] public partial int Limit { get; init; } = 5;
    public partial string FixedMode { get; init; } = "construction";
}

[Middleware(Identity)]
public sealed class ComposedLimitMiddleware(IConfig<ComposedLimitSettings> config) : IToolHarnessMiddleware
{
    public const string Identity = "composedLimit";
    public IConfig<ComposedLimitSettings> Config { get; } = config;
}

[ToolHarnessMiddleware(typeof(ComposedLimitMiddleware))]
public sealed class ComposedSettingsHarness(IConfig<ComposedOwnerSettings> settings)
{
    [AIFunction]
    public string ReadComposedSettings(FunctionExecutionContext context) =>
        $"{settings.For(context).MaxItems}:{settings.Middleware<ComposedLimitSettings>(context, ComposedLimitMiddleware.Identity).Limit}";
}

public sealed class OwnerReadingMiddleware(IConfig<ComposedOwnerSettings> config) : IToolHarnessMiddleware
{
    public IConfig<ComposedOwnerSettings> Config { get; } = config;
}

[ToolHarnessMiddleware(typeof(OwnerReadingMiddleware))]
public sealed class OwnerReadingHarness(IConfig<ComposedOwnerSettings> settings)
{
    [AIFunction]
    public string ReadOwnerSettings(FunctionExecutionContext context) => settings.For(context).MaxItems.ToString();
}

[AgentConfig]
public sealed partial record GlobalLimitConfig
{
    [RunConfig(Combine.Replace)] public partial int Limit { get; init; } = 5;
    public partial string Label { get; init; } = "library";
}

[Middleware(Identity)]
public sealed class GlobalLimitMiddleware(IConfig<GlobalLimitConfig> config) : IAgentMiddleware
{
    public const string Identity = "globalLimit";
    public IConfig<GlobalLimitConfig> Config { get; } = config;

    /// <summary>A handle the framework did not create, for exercising the instance guard.</summary>
    public sealed class Unbound : IConfig<GlobalLimitConfig>
    {
        public GlobalLimitConfig AgentDefaults => new();
        public GlobalLimitConfig For(IConfigContext context) => new();
        public TConfig Middleware<TConfig>(IConfigContext context, string identity) where TConfig : class => throw new NotSupportedException();
    }
}
