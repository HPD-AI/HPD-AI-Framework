using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.TestToolHarnesses;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.MultiAgent;
using Microsoft.Extensions.AI;
using Xunit;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Tests.Tools;

public class AgentBuilderWithToolTests
{
    [Fact]
    public void ContainerProjection_RetainsContainerAndOnlySelectedQualifiedChildren()
    {
        Assert.True(ReflectionToolFactory.TryCreateToolHarnessFactory(
            typeof(ReflectionSupportToolHarness), out var factory, out _));
        var functions = factory.CreateFunctions(new ReflectionSupportToolHarness(), null, null);

        var projected = ContainerFunctionProjection.Project(
            functions,
            function => function.Name == "lookup_order");

        Assert.Contains(projected, function => function.Name == "lookup_order");
        var container = Assert.Single(projected, function => function.Name == nameof(ReflectionSupportToolHarness));
        Assert.Equal(new[] { "lookup_order" }, (string[])container.AdditionalProperties["ChildFunctions"]!);
        Assert.Contains("Support tools for orders and returns.", container.Description);
        Assert.Contains("lookup_order", container.Description);
    }

    [Fact]
    public void ContainerProjection_RemovesContainerWhenNoChildrenSurvive()
    {
        Assert.True(ReflectionToolFactory.TryCreateToolHarnessFactory(
            typeof(ReflectionSupportToolHarness), out var factory, out _));
        var functions = factory.CreateFunctions(new ReflectionSupportToolHarness(), null, null);

        var projected = ContainerFunctionProjection.Project(functions, _ => false);

        Assert.Empty(projected);
    }

    [Fact]
    public void UnifiedSubAgentComposition_UsesOneReservedFunction()
    {
        var descriptor = new SubAgentActionDescriptor
        {
            ParentToolHarness = "TestHarness",
            RequiresToolHarnessActivation = false,
            Action = "reviewer",
            Description = "Reviews code.",
            CapabilityId = CapabilityId.Create("test:reviewer"),
            Definition = SubAgent.FromConfig("reviewer", "reviewer", "Reviews code.", new AgentConfig()),
            InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly,
            InvocationModeHandling = AgentInvocationModeHandling.ToolBody,
            ContextPolicy = SubAgentContextPolicy.Fresh,
            RequiresPermission = true
        };

        var function = SubAgentsFunctionFactory.Create([descriptor]);

        Assert.Equal("SubAgents", function.Name);
        Assert.Contains("reviewer", function.JsonSchema.GetRawText());
        Assert.Contains("continue", function.JsonSchema.GetRawText());
    }

    [Fact]
    public void ConfigFunctionSelection_AppliesWhenHarnessWasAlreadyAddedByBuilder()
    {
        var config = new AgentConfig
        {
            ToolHarnesses =
            [
                new ToolHarnessReference
                {
                    Name = nameof(NamedWeatherToolHarness),
                    Functions = ["get_forecast"]
                }
            ]
        };
        var builder = new AgentBuilder(config)
            .WithToolHarness<NamedWeatherToolHarness>();

        typeof(AgentBuilder)
            .GetMethod("ResolveConfigToolHarnesses", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(builder, null);

        var factory = Assert.Single(
            builder._selectedToolHarnessFactories,
            factory => factory.Name == nameof(NamedWeatherToolHarness));
        Assert.Equal(new[] { "get_forecast" }, builder._toolFunctionFilters[factory.ActivationIdentity]);
    }

    [Fact]
    public void WithTool_Generic_RegistersSingleGeneratedFunction()
    {
        var builder = new AgentBuilder()
            .WithTool<NamedWeatherToolHarness>("get_weather");

        Assert.True(builder._toolFunctionFilters.TryGetValue(nameof(NamedWeatherToolHarness), out var filters));
        Assert.Equal(new[] { "get_weather" }, filters);
        Assert.Contains(builder._selectedToolHarnessFactories, f => f.Name == nameof(NamedWeatherToolHarness));
    }

    [Fact]
    public void WithTool_Generic_AcceptsQualifiedReferenceForSameToolHarness()
    {
        var builder = new AgentBuilder()
            .WithTool<NamedWeatherToolHarness>("NamedWeatherToolHarness.get_weather");

        Assert.True(builder._toolFunctionFilters.TryGetValue(nameof(NamedWeatherToolHarness), out var filters));
        Assert.Equal(new[] { "get_weather" }, filters);
    }

    [Fact]
    public void WithTool_QualifiedReference_RegistersSingleGeneratedFunction()
    {
        var builder = new AgentBuilder()
            .WithTool("NamedWeatherToolHarness.get_weather");

        Assert.True(builder._toolFunctionFilters.TryGetValue(nameof(NamedWeatherToolHarness), out var filters));
        Assert.Equal(new[] { "get_weather" }, filters);
    }

    [Fact]
    public void WithTool_MultipleCallsForSameToolHarness_MergesFunctionFilters()
    {
        var builder = new AgentBuilder()
            .WithTool<NamedWeatherToolHarness>("get_weather")
            .WithTool<NamedWeatherToolHarness>("get_forecast");

        Assert.True(builder._toolFunctionFilters.TryGetValue(nameof(NamedWeatherToolHarness), out var filters));
        Assert.Equal(new[] { "get_weather", "get_forecast" }, filters);
        Assert.Single(builder._selectedToolHarnessFactories.Where(f => f.Name == nameof(NamedWeatherToolHarness)));
    }

    [Fact]
    public void WithToolHarness_Generic_MaterializesPortableReference()
    {
        var builder = new AgentBuilder()
            .WithToolHarness<NamedWeatherToolHarness>()
            .WithToolHarness<NamedWeatherToolHarness>();

        var reference = Assert.Single(builder.Config.ToolHarnesses);
        var selected = Assert.Single(
            builder._selectedToolHarnessFactories,
            factory => factory.Name == nameof(NamedWeatherToolHarness));
        Assert.Equal(selected.ActivationIdentity, reference.Name);
    }

    [Fact]
    public void WithTool_MaterializesSelectedFunctionsOnPortableReference()
    {
        var builder = new AgentBuilder()
            .WithTool<NamedWeatherToolHarness>("get_weather")
            .WithTool<NamedWeatherToolHarness>("get_forecast");

        var reference = Assert.Single(builder.Config.ToolHarnesses);
        var selected = Assert.Single(
            builder._selectedToolHarnessFactories,
            factory => factory.Name == nameof(NamedWeatherToolHarness));
        Assert.Equal(selected.ActivationIdentity, reference.Name);
        Assert.Equal(["get_weather", "get_forecast"], reference!.Functions);
    }

    [Fact]
    public void WithToolHarnessOverride_ReplacesPortableReference()
    {
        var config = new AgentConfig
        {
            ToolHarnesses = [new() { Name = nameof(NamedWeatherToolHarness), Functions = ["get_weather"] }]
        };
        var builder = new AgentBuilder(config);
        var replacement = new ToolHarnessReference
        {
            Name = nameof(NamedWeatherToolHarness),
            Functions = ["get_forecast"]
        };

        builder.WithToolHarnessOverride(replacement);

        Assert.Same(replacement, Assert.Single(builder.Config.ToolHarnesses));
    }

    [Fact]
    public void WithTool_UnknownFunction_ThrowsHelpfulError()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new AgentBuilder().WithTool<NamedWeatherToolHarness>("missing_tool"));

        Assert.Contains("Function 'missing_tool' was not found on toolharness 'NamedWeatherToolHarness'", ex.Message);
        Assert.Contains("get_weather", ex.Message);
        Assert.Contains("get_forecast", ex.Message);
    }

    [Fact]
    public void WithTool_GenericQualifiedReferenceForDifferentToolHarness_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            new AgentBuilder().WithTool<NamedWeatherToolHarness>("OtherToolHarness.get_weather"));

        Assert.Contains("targets toolharness 'OtherToolHarness'", ex.Message);
    }

    [Fact]
    public void ReflectionToolFactory_CreatesFunctionFromAIFunctionAttributes()
    {
        Assert.True(ReflectionToolFactory.TryCreateToolHarnessFactory(
            typeof(ReflectionWeatherToolHarness),
            out var factory,
            out var error));

        Assert.Null(error);
        Assert.Equal(nameof(ReflectionWeatherToolHarness), factory.Name);
        Assert.Equal(new[] { "get_weather" }, factory.FunctionNames);

        var function = Assert.Single(factory.CreateFunctions(
            new ReflectionWeatherToolHarness(),
            null,
            null));

        Assert.Equal("get_weather", function.Name);
        Assert.Equal("Gets the current weather for a city.", function.Description);
        Assert.Equal("The city to get weather for.", function.JsonSchema.GetProperty("properties").GetProperty("city").GetProperty("description").GetString());
        Assert.Equal(ReplayPolicy.Idempotent, Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(function).Replay);
    }

    [Fact]
    public void GeneratedRegistration_PreservesFunctionReplayPolicy()
    {
        var builder = new AgentBuilder()
            .WithToolHarness<NamedWeatherToolHarness>();
        var factory = Assert.Single(builder._selectedToolHarnessFactories);
        var functions = factory.CreateFunctions(new NamedWeatherToolHarness(), null, null);

        Assert.Equal(
            ReplayPolicy.Idempotent,
            Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(
                Assert.Single(functions, function => function.Name == "get_weather")).Replay);
        Assert.Equal(
            ReplayPolicy.Never,
            Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(
                Assert.Single(functions, function => function.Name == "get_forecast")).Replay);
    }

    [Fact]
    public void WithToolHarness_Generic_UsesReflectionFallbackWhenGeneratedRegistryIsMissing()
    {
        var builder = new AgentBuilder()
            .WithToolHarness<ReflectionWeatherToolHarness>();

        Assert.Contains(builder._selectedToolHarnessFactories, f => f.Name == nameof(ReflectionWeatherToolHarness));
        Assert.DoesNotContain(nameof(ReflectionWeatherToolHarness), builder._toolFunctionFilters.Keys);
    }

    [Fact]
    public void ReflectionToolFactory_CapturesCollapseMetadata()
    {
        Assert.True(ReflectionToolFactory.TryCreateToolHarnessFactory(
            typeof(ReflectionSupportToolHarness),
            out var factory,
            out var error));

        Assert.Null(error);
        Assert.True(factory.HasDescription);
        Assert.Equal("Support tools for orders and returns.", factory.Description);
        Assert.Equal("Support tools are active.", factory.FunctionResult);
        Assert.Equal("Use support tool results when available.", factory.SystemPrompt);
        Assert.Equal(new[] { "lookup_order" }, factory.FunctionNames);

        var functions = factory.CreateFunctions(new ReflectionSupportToolHarness(), null, null);
        var container = Assert.Single(functions, function => function.Name == nameof(ReflectionSupportToolHarness));
        Assert.True((bool)container.AdditionalProperties!["IsContainer"]!);
        Assert.True((bool)container.AdditionalProperties["IsToolHarnessContainer"]!);
        Assert.Equal(new[] { "lookup_order" }, (string[])container.AdditionalProperties["ChildFunctions"]!);
        Assert.Empty(factory.Middleware ?? []);
    }

    [Fact]
    public void ReflectionToolFactory_RejectsToolHarnessMiddleware()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            ReflectionToolFactory.TryCreateToolHarnessFactory(
                typeof(ReflectionMiddlewareRejectedHarness), out _, out _));
        Assert.Contains("source-generated", error.Message);
    }

    [Fact]
    public void ReflectionToolFactory_RejectsEagerToolHarnessMiddleware()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            ReflectionToolFactory.TryCreateToolHarnessFactory(
                typeof(ReflectionEagerMiddlewareRejectedHarness), out _, out _));
        Assert.Contains("source-generated", error.Message);
    }

    [Fact]
    public void GeneratedFactory_CreatesSkillCapabilityWithoutDiscoveryLeakage()
    {
        var factory = GetAdvancedFactory();
        var instance = new ReflectionAdvancedToolHarness();
        var functions = factory.CreateFunctions(instance, null, null);
        var skillDefinitions = factory.CreateSkills!(instance, null, null);
        var projected = RuntimeSkillFunctionProjector.Project(
            factory.Name,
            skillDefinitions.Select(static definition => definition.Definition).ToArray(),
            functions,
            null,
            nativeDefinitions: skillDefinitions,
            parentContainer: null);
        functions.AddRange(projected);
        var skill = Assert.Single(functions, f => f.Name == "order_support");

        Assert.Equal("Order support flow", skill.Description);
        var metadata = Assert.IsType<HPDCapabilityMetadata>(
            skill.AdditionalProperties![HPDCapabilityMetadata.AdditionalPropertiesKey]);
        Assert.Equal(HPDCapabilityKind.SkillActivation, metadata.Kind);
        Assert.Equal(2, metadata.Reveals.Length);
    }

    [Fact]
    public void GeneratedFactory_CreatesSubAgentCapability()
    {
        var factory = GetAdvancedFactory();
        var subAgent = Assert.Single(factory.CreateSubAgentActions!(
            new ReflectionAdvancedToolHarness(),
            null,
            null));

        Assert.Equal("support_escalation", subAgent.Action);
        Assert.Equal("Escalates support questions to a specialist.", subAgent.Description);
        Assert.Equal(nameof(ReflectionAdvancedToolHarness), subAgent.ParentToolHarness);
        Assert.False(subAgent.RequiresToolHarnessActivation);
    }

    [Fact]
    public Task GeneratedSubAgent_PublishesTypedInvocationLifecycle() =>
        VerifyGeneratedSubAgentLifecycleAsync(new InMemorySessionStore(TestEventApplication.Codec));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedSubAgent_PublishesTypedInvocationLifecycleWithFileJournal(bool cancelAfterFunction)
    {
        var directory = Directory.CreateTempSubdirectory("hpd-subagent-journal-");
        try
        {
            await VerifyGeneratedSubAgentLifecycleAsync(
                new FileSessionStore(directory.FullName, TestEventApplication.Codec), cancelAfterFunction);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task VerifyGeneratedSubAgentLifecycleAsync(ISessionStore store, bool cancelAfterFunction = false)
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall(
            "SubAgents",
            "call-subagent",
            new Dictionary<string, object?>
            {
                ["arguments"] = new Dictionary<string, object?>
                {
                    ["request"] = new Dictionary<string, object?>
                    {
                        ["action"] = "support_escalation",
                        ["input"] = "help with this order"
                    }
                }
            });
        var childClient = new FakeChatClient();
        childClient.EnqueueToolCall("Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?>
            {
                ["action"] = "complete", ["report"] = "child handled escalation"
            }
        });
        client.EnqueueTextResponse("parent saw escalation");

        var config = new AgentConfig
        {
            Name = "Support Parent",
            MaxAgenticIterations = 5,
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" },
                    ModelName = "test-model"
                }
            },
            AgenticLoop = new AgenticLoopConfig
            {
                MaxTurnDuration = TimeSpan.FromSeconds(20)
            }
        };
        config.Clients.Chat!.Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.adapter");

        await using var child = TestAgentFactory.CreateWithSessionStore(new AgentConfig
        {
            Name = "Support Escalation",
            Clients = new AgentClientsConfig { Chat = new ChatClientConfig
            {
                Provider = new ProviderReference { Key = "test" }, ModelName = "test-model"
            }}
        }, store, childClient);
        await child.StartAsync();
        using var services = new ServiceCollection()
            .AddSingleton<IAgentRuntimeResolver>(new RunningChildResolver(child)).BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        var builder = new AgentBuilder(config, new TestProviderRegistry(client))
            .WithEventComposition(HPD.Agent.Tests.TestEventApplication.Composition)
            .WithAgentStore(new InMemoryAgentStore())
            .WithSessionStore(store)
            .WithServiceProvider(services)
            .WithToolHarness<ReflectionAdvancedToolHarness>()
            .WithHostAutoApproval();
        if (cancelAfterFunction)
            builder.WithMiddleware(new CancelAfterSubAgentMiddleware(cancellation));
        await using var agent = await builder.BuildAsync(CancellationToken.None);
        await agent.CreateSessionAsync("generated-lifecycle");
        await agent.StartAsync();
        var input = new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "Please escalate this.")],
            SessionId = "generated-lifecycle",
            ThreadId = "main",
            RunConfig = new AgentRunConfig { Security = new AgentSecurityRunConfig { Approval = AgentApprovalPolicy.AutoApprove } }
        };
        if (cancelAfterFunction)
        {
            var parent = new ThreadKey(input.SessionId!, input.ThreadId!);
            using var observationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await agent.RunAsync(input, cancellation.Token));
            await foreach (var batch in store.ObserveThreadEventsAsync(
                parent, ThreadJournalCursor.Start(1), new ThreadObservationOptions(), observationTimeout.Token))
            {
                var finished = batch.Events.OfType<ThreadExecutionFinishedEvent>().SingleOrDefault();
                if (finished is null)
                    continue;
                Assert.Equal(ThreadExecutionOutcome.Cancelled, finished.Outcome);
                break;
            }
        }
        else
        {
            await agent.RunAsync(input, CancellationToken.None);
        }

        var parentEvents = await agent.Runtime.SessionStore!.CollectThreadEventsAsync("generated-lifecycle", "main");
        Assert.DoesNotContain(parentEvents!, evt => evt is MiddlewareErrorEvent { SourceName: "AfterFunctionMiddleware" });
        Assert.True(parentEvents!.OfType<SubAgentInvocationStartedEvent>().Any(),
            string.Join("\n", parentEvents.Select(evt => TestEventApplication.Codec.Serialize(evt))));
        var invocation = Assert.Single(parentEvents.OfType<SubAgentInvocationStartedEvent>());
        Assert.Equal("test/support-escalation", invocation.ChildAgentId);
        Assert.Equal("support_escalation", invocation.RoleName);
        Assert.Equal(SubAgentContextPolicy.Isolated, invocation.ContextPolicy);
        Assert.Equal(AgentInvocationMode.Synchronous, invocation.Mode);
        var childEvents = await store.CollectThreadEventsAsync(invocation.ChildSessionId, invocation.ChildThreadId);
        Assert.Single(childEvents!.OfType<ThreadExecutionStartedEvent>());
        Assert.Single(childEvents.OfType<ThreadExecutionFinishedEvent>());
    }

    private sealed class CancelAfterSubAgentMiddleware(CancellationTokenSource cancellation) : IAgentMiddleware
    {
        public async Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            if (context.FunctionCallId != "call-subagent")
                return;
            cancellation.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    [Fact]
    public void GeneratedFactory_CreatesMultiAgentCapability()
    {
        var factory = GetAdvancedFactory();
        var functions = factory.CreateFunctions(new ReflectionAdvancedToolHarness(), null, null);
        var workflow = Assert.Single(functions, f => f.Name == "support_workflow");

        Assert.Equal("Runs a support workflow.", workflow.Description);
        Assert.True((bool)workflow.AdditionalProperties!["IsMultiAgent"]!);
        Assert.False((bool)workflow.AdditionalProperties!["IsContainer"]!);
    }

    [Fact]
    public void GeneratedFactory_PreservesMixedCapabilitiesWithoutNameCollisions()
    {
        var factory = GetAdvancedFactory();
        var instance = new ReflectionAdvancedToolHarness();
        var functions = factory.CreateFunctions(instance, null, null);
        var skillDefinitions = factory.CreateSkills!(instance, null, null);
        functions.AddRange(RuntimeSkillFunctionProjector.Project(
            factory.Name,
            skillDefinitions.Select(static definition => definition.Definition).ToArray(),
            functions,
            null,
            nativeDefinitions: skillDefinitions,
            parentContainer: null));

        Assert.Single(functions, function => function.Name == "advanced_lookup_order");
        Assert.Single(functions, function => function.Name == "advanced_get_return_policy");
        Assert.Single(functions, function => function.Name == "order_support");
        Assert.DoesNotContain(functions, function => function.Name == "support_escalation");
        Assert.Single(functions, function => function.Name == "support_workflow");
        Assert.Equal(functions.Count, functions.Select(function => function.Name).Distinct(StringComparer.Ordinal).Count());

        var kinds = functions
            .Select(function => function.AdditionalProperties?.TryGetValue(
                HPDCapabilityMetadata.AdditionalPropertiesKey, out var value) == true
                    ? value as HPDCapabilityMetadata
                    : null)
            .Where(metadata => metadata is not null)
            .Select(metadata => metadata!.Kind)
            .ToHashSet();

        Assert.Contains(HPDCapabilityKind.Function, kinds);
        Assert.Contains(HPDCapabilityKind.SkillActivation, kinds);
        Assert.Contains(HPDCapabilityKind.MultiAgent, kinds);
    }

    [Fact]
    public async Task EagerMiddleware_InstallsExecutionRouterWithoutCollapsing()
    {
        var factory = Assert.Single(HPD.Agent.Generated.ToolHarnessRegistry.All,
            candidate => candidate.ToolHarnessType == typeof(EagerRuntimeToolHarness));
        Assert.Empty(factory.Middleware ?? []);
        Assert.Contains(factory.EagerMiddleware ?? [], descriptor =>
            descriptor.MiddlewareType == typeof(EagerRuntimeMiddleware));

        await using var agent = await new AgentBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .WithToolHarness<EagerRuntimeToolHarness>()
            .WithoutHarnessCollapsing()
            .BuildAsync();

        Assert.Contains(agent.Middlewares, middleware => middleware is ToolHarnessExecutionMiddleware);
        Assert.Contains(agent.DefaultOptions!.Tools!, tool => tool.Name == "EagerPing");
    }

    private sealed class RunningChildResolver(Agent child) : IAgentRuntimeResolver
    {
        public Task<IAgentRuntimeLease> GetOrBuildAsync(string agentId, string sessionId, string threadId,
            CancellationToken cancellationToken = default) => Task.FromResult<IAgentRuntimeLease>(new Lease(child));
        private sealed class Lease(Agent child) : IAgentRuntimeLease
        {
            public Agent Agent => child;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static ToolHarnessFactory GetAdvancedFactory()
    {
        var builder = new AgentBuilder().WithToolHarness<ReflectionAdvancedToolHarness>();
        return Assert.Single(
            builder._selectedToolHarnessFactories,
            factory => factory.Name == nameof(ReflectionAdvancedToolHarness));
    }
}

public class ReflectionWeatherToolHarness
{
    [AIFunction(
        Name = "get_weather",
        Description = "Gets the current weather for a city.",
        Replay = ReplayPolicy.Idempotent)]
    public string ReflectWeather([AIDescription("The city to get weather for.")] string city)
    {
        return $"It is sunny and 72 F in {city}.";
    }
}

[Collapse(
    "Support tools for orders and returns.",
    FunctionResult = "Support tools are active.",
    SystemPrompt = "Use support tool results when available."
)]
public class ReflectionSupportToolHarness
{
    [AIFunction(Name = "lookup_order")]
    [AIDescription("Looks up an order by order number.")]
    public string LookupOrder([AIDescription("The order number to look up.")] string orderNumber)
    {
        return $"Order {orderNumber} shipped.";
    }
}

public sealed class ReflectionScopedMiddleware : IToolHarnessMiddleware
{
}

public sealed class EagerRuntimeMiddleware : IToolHarnessMiddleware
{
}

[ToolHarnessMiddleware(typeof(EagerRuntimeMiddleware))]
public sealed class EagerRuntimeToolHarness
{
    [AIFunction]
    public string EagerPing() => "pong";
}

[Collapse("Rejected", Middlewares = [typeof(ReflectionScopedMiddleware)])]
public sealed class ReflectionMiddlewareRejectedHarness
{
    [AIFunction]
    public string Ping() => "pong";
}

[ToolHarnessMiddleware(typeof(ReflectionScopedMiddleware))]
public sealed class ReflectionEagerMiddlewareRejectedHarness
{
    [AIFunction]
    public string Ping() => "pong";
}

public class ReflectionAdvancedToolHarness
{
    [AIFunction(Name = "advanced_lookup_order")]
    public string AdvancedLookupOrder(string orderNumber) => $"Order {orderNumber} shipped.";

    [AIFunction(Name = "advanced_get_return_policy")]
    public string AdvancedGetReturnPolicy(string category) => $"{category} items can be returned.";

    [Skill]
    public static Skill OrderSupportSkill() => Skill.Create(
        name: "order_support",
        description: "Order support flow",
        instructions: SkillInstructions.FromText(
            "Use advanced_lookup_order and advanced_get_return_policy together for order questions."),
        reinforcement: SkillInstructions.FromText(
            "When using this skill, answer only from tool results."),
        capabilities:
        [
            SkillCapabilities.Function<ReflectionAdvancedToolHarness>(nameof(AdvancedLookupOrder)),
            SkillCapabilities.Function<ReflectionAdvancedToolHarness>(nameof(AdvancedGetReturnPolicy))
        ]);

    [SubAgent]
    public static SubAgent EscalationAgent() => SubAgent.FromConfig(
        "test/support-escalation",
        "support_escalation",
        "Escalates support questions to a specialist.",
        new AgentConfig
        {
            Name = "Support Escalation",
            SystemInstructions = "You are a support escalation specialist.",
            Clients = new AgentClientsConfig { Chat = new ChatClientConfig
            {
                Provider = new ProviderReference { Key = "test" }, ModelName = "test-model"
            }}
        },
        SubAgentContextPolicy.Isolated);

    [MultiAgent("Runs a support workflow.", Name = "support_workflow", StreamEvents = false)]
    public static AgentWorkflowInstance SupportWorkflow()
    {
        throw new NotSupportedException("The reflection test only validates function creation.");
    }
}
