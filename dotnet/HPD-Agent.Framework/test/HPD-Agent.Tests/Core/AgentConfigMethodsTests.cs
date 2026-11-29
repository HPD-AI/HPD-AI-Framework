#pragma warning disable MEAI001
using HPD.Agent.Goals;
using HPD.Agent.MCP;
using HPD.Agent.Middleware.Function;
using HPD.Agent.Middleware.Image;
using HPD.Agent.Permissions;
using HPD.Agent.Planning;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.TestToolHarnesses;
using HPD.Agent.ToolHarness.WebSearch;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// The <see cref="AgentConfig"/> methods write the same definition as the builder methods of the same name: the
/// same portable data, and the same process-local members by reference.
/// </summary>
public sealed class AgentConfigMethodsTests
{
    private static string Portable(AgentConfig config) =>
        HpdAgentConfigSerializer.Serialize(AgentConfigCopies.PortablePart(config));

    private static void AssertSamePortablePart(AgentConfig expected, AgentConfig actual) =>
        Assert.Equal(Portable(expected), Portable(actual));

    [Fact]
    public void CoreSetters_WriteTheSamePortableDefinitionDeterministically()
    {
        static AgentConfig Builder() => new AgentConfig()
            .WithName("Reviewer")
            .WithInstructions("Review diffs.")
            .WithMaxFunctionCallTurns(7)
            .WithContinuationExtensionAmount(2)
            .WithBackgroundResponses(background => background.AutoPollToCompletion = true)
            .WithReasoning(ReasoningEffort.High, ReasoningOutput.Summary)
            .WithReasoningInModelHistory()
            .WithValidation(enableAsync: true)
            .WithCompaction(compaction => compaction.Automatic = null)
            .WithParentCommunication()
            .WithUserQuestions()
            .WithGoals(goals => goals.Enabled = true)
            .WithPlanMode()
            .WithProvider("test", "test-model")
            .WithImageHandling(new ImageMiddlewareOptions())
            .WithoutHarnessCollapsing();

        var config = new AgentConfig()
            .WithName("Reviewer")
            .WithInstructions("Review diffs.")
            .WithMaxFunctionCallTurns(7)
            .WithContinuationExtensionAmount(2)
            .WithBackgroundResponses(background => background.AutoPollToCompletion = true)
            .WithReasoning(ReasoningEffort.High, ReasoningOutput.Summary)
            .WithReasoningInModelHistory()
            .WithValidation(enableAsync: true)
            .WithCompaction(compaction => compaction.Automatic = null)
            .WithParentCommunication()
            .WithUserQuestions()
            .WithGoals(goals => goals.Enabled = true)
            .WithPlanMode()
            .WithProvider("test", "test-model")
            .WithImageHandling(new ImageMiddlewareOptions())
            .WithoutHarnessCollapsing();

        AssertSamePortablePart(Builder(), config);
        Assert.Equal("Reviewer", config.Name);
        Assert.True(config.PlanMode!.Enabled);
        Assert.Equal("test", config.Clients.Chat!.Provider!.Key);
    }

    [Fact]
    public void ResilienceAndPII_WriteTheSamePortableDefinitionDeterministically_AndKeepStrategiesByReference()
    {
        Func<Exception, int, CancellationToken, Task<TimeSpan?>> retryStrategy = static (_, _, _) => Task.FromResult<TimeSpan?>(null);
        Func<FunctionResultContent, bool> errorDetector = static _ => true;
        Func<string, CancellationToken, Task<IEnumerable<PIIMatch>>> piiDetector = static (_, _) => Task.FromResult<IEnumerable<PIIMatch>>([]);

        var builder = new AgentConfig()
            .WithErrorHandling(maxConsecutiveCalls: 4)
            .WithRetry(retry => retry.FunctionRetries.MaxRetries = 2)
            .WithFunctionTimeout(TimeSpan.FromSeconds(9))
            .WithErrorFormatting(includeDetailedErrors: false)
            .WithPIIProtection(pii => pii.EmailStrategy = PIIStrategy.Mask)
            .WithFunctionRetryStrategy(retryStrategy)
            .WithModelRetryStrategy(retryStrategy)
            .WithErrorDetector(errorDetector)
            .WithExternalPIIDetector(piiDetector);
        var config = new AgentConfig()
            .WithErrorHandling(maxConsecutiveCalls: 4)
            .WithRetry(retry => retry.FunctionRetries.MaxRetries = 2)
            .WithFunctionTimeout(TimeSpan.FromSeconds(9))
            .WithErrorFormatting(includeDetailedErrors: false)
            .WithPIIProtection(pii => pii.EmailStrategy = PIIStrategy.Mask)
            .WithFunctionRetryStrategy(retryStrategy)
            .WithModelRetryStrategy(retryStrategy)
            .WithErrorDetector(errorDetector)
            .WithExternalPIIDetector(piiDetector);

        AssertSamePortablePart(builder, config);
        Assert.Equal(4, config.Resilience!.CircuitBreaker!.MaxConsecutiveCalls);
        Assert.Equal(2, config.Resilience.Retry!.FunctionRetries.MaxRetries);
        Assert.Equal(PIIStrategy.Mask, config.Privacy!.PII!.EmailStrategy);
        Assert.Same(builder.Resilience!.FunctionRetryStrategy, config.Resilience.FunctionRetryStrategy);
        Assert.Same(builder.Resilience.ModelRetryStrategy, config.Resilience.ModelRetryStrategy);
        Assert.Same(builder.Resilience.ErrorDetector, config.Resilience.ErrorDetector);
        Assert.Same(builder.Privacy!.ExternalPIIDetector, config.Privacy.ExternalPIIDetector);
    }

    [Fact]
    public void TotalErrorThreshold_CustomDetector_IsProcessLocalOnTheDefinition()
    {
        Func<FunctionResultContent, bool> detector = static _ => false;

        var config = new AgentConfig().WithTotalErrorThreshold(threshold =>
        {
            threshold.MaxTotalErrors = 4;
            threshold.CustomErrorDetector = detector;
        });

        Assert.Equal(4, config.Resilience!.TotalErrors!.MaxTotalErrors);
        Assert.Same(detector, config.Resilience.ErrorDetector);
    }

    [Fact]
    public void PermissionOverrides_WriteTheSamePortableDefinitionDeterministically()
    {
        var builder = new AgentConfig()
            .RequirePermissionFor("DeleteAll")
            .DisablePermissionFor("ReadAll")
            .RequirePermissionFor("Temporary")
            .ClearPermissionOverride("Temporary");
        var config = new AgentConfig()
            .RequirePermissionFor("DeleteAll")
            .DisablePermissionFor("ReadAll")
            .RequirePermissionFor("Temporary")
            .ClearPermissionOverride("Temporary");

        AssertSamePortablePart(builder, config);
        Assert.Equal(2, config.Permissions!.Overrides.Count);
    }

    [Fact]
    public void HarnessesAndTools_WriteTheSamePortableDefinitionDeterministically_AndKeepInstancesByReference()
    {
        var instance = new NamedWeatherToolHarness();
        var builder = new AgentConfig()
            .WithTool<NamedWeatherToolHarness>("get_weather")
            .WithTool<NamedWeatherToolHarness>("get_forecast")
            .WithToolHarness(instance);
        var config = new AgentConfig()
            .WithTool<NamedWeatherToolHarness>("get_weather")
            .WithTool<NamedWeatherToolHarness>("get_forecast")
            .WithToolHarness(instance);

        AssertSamePortablePart(builder, config);
        var reference = Assert.Single(config.ToolHarnesses);
        Assert.Equal(["get_weather", "get_forecast"], reference.Functions);
        Assert.Same(instance, reference.Instance);
        Assert.Same(Assert.Single(builder.ToolHarnesses).Instance, reference.Instance);
    }

    [Fact]
    public void ToolHarnessOverride_ReplacesTheReferenceToTheSameHarness()
    {
        var config = new AgentConfig().WithToolHarness<NamedWeatherToolHarness>();
        var identity = Assert.Single(config.ToolHarnesses).Name;

        var replacement = new ToolHarnessReference { Name = identity, Functions = ["get_weather"] };
        config.WithToolHarnessOverride(replacement);

        Assert.Same(replacement, Assert.Single(config.ToolHarnesses));

        // References match by exact activation identity only; a short name is another reference.
        config.WithToolHarnessOverride(new ToolHarnessReference { Name = nameof(NamedWeatherToolHarness) });
        Assert.Equal([identity, nameof(NamedWeatherToolHarness)], config.ToolHarnesses.Select(static reference => reference.Name));
    }

    [Fact]
    public void WebSearch_WritesTheSamePortableDefinitionDeterministically()
    {
        var builder = new AgentConfig()
            .WithTavilyWebSearch(tavily => tavily.WithApiKeySecret("Tavily:TestKey"))
            .WithDefaultWebSearchProvider("tavily");
        var config = new AgentConfig()
            .WithTavilyWebSearch(tavily => tavily.WithApiKeySecret("Tavily:TestKey"))
            .WithDefaultWebSearchProvider("tavily");

        AssertSamePortablePart(builder, config);
        var reference = Assert.Single(config.ToolHarnesses);
        Assert.IsType<WebSearchTools>(reference.Instance);
        var context = Assert.IsType<WebSearchContext>(reference.Context);
        Assert.Equal("tavily", context.DefaultProvider);
        // The API key is resolved from the runtime's secrets (Tavily:ApiKey by default), so no literal is needed.
        Assert.IsType<WebSearchTools>(Assert.Single(new AgentConfig().WithTavilyWebSearch().ToolHarnesses).Instance);
    }

    [Fact]
    public void Mcp_AddsTheSameCapabilitySourceDeterministically()
    {
        const string manifest = """{"servers":[]}""";
        var builder = new AgentConfig().WithMcpContent(manifest, "tools");
        var config = new AgentConfig().WithMcpContent(manifest, "tools");

        AssertSamePortablePart(builder, config);
        var expected = Assert.Single(builder.CapabilitySources);
        var actual = Assert.Single(config.CapabilitySources);
        Assert.Equal(expected.Factory.Id, actual.Factory.Id);
        Assert.IsType<McpCapabilitySourceFactory>(actual.Factory);
        Assert.Equal(expected.InitialLoadPolicy, actual.InitialLoadPolicy);
        Assert.Equal(expected.RefreshFailurePolicy, actual.RefreshFailurePolicy);
    }

    [Fact]
    public void ClientWrappersChatClientAndFunctions_AreTheSameProcessLocalMembersDeterministically()
    {
        Func<IChatClient, IServiceProvider?, IChatClient> chatWrapper = static (client, _) => client;
        Func<ITextToSpeechClient, IServiceProvider?, ITextToSpeechClient> speechWrapper = static (client, _) => client;
        Action<ChatOptions> configureOptions = static _ => { };
        var function = (HPDAIFunctionFactory.HPDAIFunction)HPDAIFunctionFactory.Import(
            AIFunctionFactory.Create(() => "native", "Native"),
            explicitlyUngoverned: true);
        var client = new FakeChatClient();

        var builder = new AgentConfig()
            .UseChatClientMiddleware(chatWrapper)
            .UseTextToSpeechClientMiddleware(speechWrapper)
            .WithOptionsConfiguration(configureOptions)
            .WithNativeFunction(function)
            .WithChatClient(client);
        var config = new AgentConfig()
            .UseChatClientMiddleware(chatWrapper)
            .UseTextToSpeechClientMiddleware(speechWrapper)
            .WithOptionsConfiguration(configureOptions)
            .WithNativeFunction(function)
            .WithChatClient(client);

        AssertSamePortablePart(builder, config);
        Assert.Same(chatWrapper, Assert.Single(config.Clients.Chat!.Middleware));
        Assert.Same(speechWrapper, Assert.Single(config.Clients.TextToSpeech!.Middleware));
        Assert.Same(configureOptions, config.Clients.Chat.ConfigureOptions);
        Assert.Same(function, Assert.Single(config.Functions));
        Assert.Same(client, config.Clients.Chat.Override!.Client);
        var expectedOverride = Assert.IsType<ClientOverride<IChatClient>.Transferred>(builder.Clients.Chat!.Override);
        var actualOverride = Assert.IsType<ClientOverride<IChatClient>.Transferred>(config.Clients.Chat.Override);
        Assert.Equal(expectedOverride.Lifetime, actualOverride.Lifetime);
        Assert.Equal(RuntimeOverrideLifetime.Agent, actualOverride.Lifetime);
    }

    [Fact]
    public async Task ImageHandling_IsDerivedFromTheDefinition_WithItsProcessLocalStrategy()
    {
        var strategy = new PassThroughImageStrategy();
        var config = new AgentConfig { Name = "vision", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } }
            .WithImageHandling(strategy);

        Assert.Same(strategy, config.ImageHandling!.Strategy);
        Assert.Throws<ArgumentException>(() => new AgentConfig().WithImageHandling(
            new ImageMiddlewareOptions { ProcessingStrategy = "Ocr" }));

        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(config.Name, config)
            .BuildAsync();
        Assert.Single((await agent.GetAgentAsync()).Middlewares.OfType<ImageMiddleware>());
    }

    private const string PlannerYaml = """
        name: Planner
        goals:
          enabled: true
        planMode:
          enabled: true
        resilience:
          retry:
            functionRetries:
              maxRetries: 2
        privacy:
          pii:
            emailStrategy: 2 # Mask (PIIStrategy is written as a number)
        """;

    private static AgentConfig PlannerFromMethods() => new AgentConfig { Name = "Planner" }
        .WithGoals()
        .WithPlanMode()
        .WithRetry(retry => retry.FunctionRetries.MaxRetries = 2)
        .WithPIIProtection(pii => pii.EmailStrategy = PIIStrategy.Mask);

    private static AgentConfig PlannerFromYaml()
    {
        var config = HpdAgentConfigSerializer.Deserialize(PlannerYaml, HPD.Serialization.HpdConfigFormat.Yaml)!;
        Assert.True(config.Goals!.Enabled);
        Assert.True(config.PlanMode!.Enabled);
        return config;
    }

    private static IReadOnlyList<string> MiddlewareTypes(Agent agent) =>
        agent.Middlewares.Select(static middleware => middleware.GetType().FullName!).ToArray();

    private static IReadOnlyList<string> ToolNames(Agent agent) =>
        (agent.DefaultOptions?.Tools ?? []).Select(static tool => tool.Name).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task ALoadedDefinitionAndAMethodBuiltDefinition_GetTheSameImpliedParts()
    {
        var fromYaml = PlannerFromYaml();
        fromYaml.Clients.Chat = TestChatProviderComposition.Chat();
        var fromMethods = PlannerFromMethods();
        fromMethods.Clients.Chat = TestChatProviderComposition.Chat();

        await using var loaded = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(fromYaml.Name, fromYaml)
            .BuildAsync();
        await using var coded = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(fromMethods.Name, fromMethods)
            .BuildAsync();

        var loadedAgent = await loaded.GetAgentAsync();
        var codedAgent = await coded.GetAgentAsync();
        Assert.Equal(MiddlewareTypes(loadedAgent), MiddlewareTypes(codedAgent));
        Assert.Equal(ToolNames(loadedAgent), ToolNames(codedAgent));
        Assert.IsType<PIIMiddleware>((await coded.GetAgentAsync()).Middlewares[0]);
        Assert.Single((await coded.GetAgentAsync()).Middlewares.OfType<RetryMiddleware>());
        Assert.Single((await coded.GetAgentAsync()).Middlewares.OfType<AgentPlanAgentMiddleware>());
        Assert.NotEmpty(ToolNames(codedAgent));
    }

    [Fact]
    public async Task AStoredLoadedDefinitionAndACodeDefinition_GetTheSameImpliedPartsFromTheRuntime()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("stored");
        client.EnqueueTextResponse("code");
        await using var root = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("root", new AgentConfig { Name = "root", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } })
            .BuildAsync();
        var stored = PlannerFromYaml();
        stored.Clients.Chat = TestChatProviderComposition.Chat();
        var code = PlannerFromMethods();
        code.Clients.Chat = TestChatProviderComposition.Chat();
        await root.Agents.CreateAsync("stored-planner", stored);
        root.Catalog.RegisterCode("code-planner", code, "test");

        await root.RunAsync("plan", agentId: "stored-planner");
        await root.RunAsync("plan", agentId: "code-planner");
        var storedAgent = await root.Catalog.GetOrBuildAsync("stored-planner", CancellationToken.None);
        var codeAgent = await root.Catalog.GetOrBuildAsync("code-planner", CancellationToken.None);

        Assert.Equal(MiddlewareTypes(storedAgent), MiddlewareTypes(codeAgent));
        Assert.Equal(ToolNames(storedAgent), ToolNames(codeAgent));
        Assert.Single(codeAgent.Middlewares.OfType<RetryMiddleware>());
        Assert.Single(codeAgent.Middlewares.OfType<AgentPlanAgentMiddleware>());
        Assert.Empty((await root.GetAgentAsync()).Middlewares.OfType<RetryMiddleware>());
    }
}
