using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Middleware;
using HPD.Events.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSession = HPD.Agent.Session;

namespace HPD.Agent.Tests.SubAgents;

public sealed partial class SubAgentRunConfigTests
{
    [Fact]
    public void IsAnAgentRunConfigForDirectChildren()
    {
        var config = new SubAgentRunConfig
        {
            SystemInstructions = new SystemInstructionsSettingsOverrides { Append = "child-only" },
            Clients = new AgentClientsConfigOverrides {
                Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig { ModelName = "child-model" })
            }
        };

        Assert.IsAssignableFrom<AgentRunConfig>(config);
        Assert.Equal("child-only", config.SystemInstructions!.Append);
        Assert.Equal("child-model", config.Clients.Chat.GetValueOrDefault()!.ModelName.GetValueOrDefault());
    }

    [Fact]
    public void ThroughDepthRejectsNonPositiveDepth()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SubAgentClientPropagation.ThroughDepth(0));
    }

    [Fact]
    public void ThroughDepthOneUsesDirectSingleton()
    {
        Assert.Same(
            SubAgentClientPropagation.DirectChildren,
            SubAgentClientPropagation.ThroughDepth(1));
    }

    [Fact]
    public void ExplicitPropagationShapesAreDistinct()
    {
        Assert.IsType<DirectSubAgentClientPropagation>(SubAgentClientPropagation.DirectChildren);
        Assert.Equal(3, Assert.IsType<BoundedSubAgentClientPropagation>(
            SubAgentClientPropagation.ThroughDepth(3)).Depth);
        Assert.IsType<UnboundedSubAgentClientPropagation>(SubAgentClientPropagation.EntireTree);
    }

    [Fact]
    public async Task ChildRunInheritsTheParentClientWithItsProviderPayloadInMemory()
    {
        var composition = ProviderPayloadComposition.Create();
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var parent = new ThreadKey("session", "parent");
        await store.SaveSessionAsync(new AgentSession(parent.SessionId));
        await store.AppendThreadEventsAsync(parent,
        [
            new ThreadCreatedEvent(null, null, null, null, DateTime.UtcNow)
            {
                SessionId = parent.SessionId,
                ThreadId = parent.ThreadId
            }
        ], new ThreadAppendCondition(ThreadJournalCursor.Start));
        var session = Assert.IsType<AgentSession>(await store.LoadSessionAsync(parent.SessionId));
        session.Store = store;
        var thread = Assert.IsType<Thread>(await store.ProjectThreadAsync(
            parent.SessionId, parent.ThreadId, ThreadProjectionPurpose.ThreadHistory));
        thread.Session = session;
        using var services = new ServiceCollection()
            .AddSingleton(composition)
            .BuildServiceProvider();
        var parentConfig = new AgentConfig
        {
            Name = "parent",
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference
                    {
                        Key = "test",
                        Backend = "default",
                        Authentication = new ApiKeyProviderAuthentication { SecretKey = "test:ApiKey" }
                    },
                    ModelName = "payload-model",
                    ProviderConfig = new TestPayload { Value = "payload-marker" }
                }
            }
        };
        var function = AIFunctionFactory.Create((string value) => value,
            new AIFunctionFactoryOptions { Name = "SubAgents" });
        var state = AgentLoopState.InitialSafe([], "run", "parent");
        var agentContext = new AgentContext(
            "parent",
            state,
            new EventCoordinator(),
            session,
            thread,
            CancellationToken.None,
            services: services,
            config: parentConfig);
        var before = agentContext.AsBeforeFunction(
            function,
            "tool-call",
            new Dictionary<string, object?>(),
            new AgentRunConfig(),
            null,
            null);
        var context = FunctionExecutionContext.CreateChild(before, new FunctionRequest
        {
            Function = function,
            CallId = "tool-call",
            Arguments = new Dictionary<string, object?>(),
            State = state,
            ResultMetadata = new ToolResultMetadata(),
            EventCoordinator = agentContext.EventCoordinator
        });
        var definition = SubAgent.FromConfig(
            "test/worker",
            "worker",
            "Does work.",
            new AgentConfig { Name = "worker" });

        var clients = SubAgentRuntime.ResolveChildClients(
            ((SuppliedAgentConfiguration)definition.Configuration).Config, null, context);

        Assert.Equal("payload-model", clients.Chat.GetValueOrDefault()!.ModelName.GetValueOrDefault());
        Assert.Equal("payload-marker", Assert.IsType<TestPayload>(clients.Chat.GetValueOrDefault()!.ProviderConfig.GetValueOrDefault()).Value);
        Assert.True(clients.Chat.GetValueOrDefault()!.AuthenticationIsInherited.GetValueOrDefault());
    }

    [Fact]
    public void TargetedConfigurationOverlaysSharedBaselineWithoutLeakingSiblings()
    {
        var composition = ProviderPayloadComposition.Create();
        var catalog = DeclarationCatalog();
        var shared = new SubAgentRunConfig
        {
            Target = SubAgentTarget.All,
            SystemInstructions = new() { Append = "shared" }
        };
        var worker = new SubAgentRunConfig
        {
            Target = SubAgentTarget.Declared<TestHarness>(nameof(TestHarness.Worker)),
            SystemInstructions = new() { Append = "worker" },
            Clients = new AgentClientsConfigOverrides {
                Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig
                {
                    Provider = new ProviderReference { Key = "test", Backend = "default" },
                    ModelName = "worker-model",
                    ProviderConfig = new TestPayload { Value = "worker-payload" }
                })
            }
        };
        var reviewer = new SubAgentRunConfig
        {
            Target = SubAgentTarget.Agent("coding/reviewer"),
            SystemInstructions = new() { Append = "reviewer" },
            ClientInheritance = new AgentClientInheritance
            {
                Chat = ClientFamilyInheritanceMode.UseOwn
            }
        };
        var submitted = new List<SubAgentRunConfig> { shared, worker, reviewer };
        var normalized = SubAgentRunConfigurations.Normalize(
            submitted, composition, catalog)!;
        submitted.Clear();
        var workerDeclaration = SubAgentRunConfigurations.ResolveExact(worker.Target, catalog)!;
        var reviewerDeclaration = SubAgentRunConfigurations.ResolveExact(reviewer.Target, catalog)!;
        var workerRun = SubAgentRunConfigurations.Layer(normalized[0], normalized[1], composition);
        var reviewerRun = SubAgentRunConfigurations.Layer(normalized[0], normalized[2], composition);

        // An exact entry appends to the shared entry's instructions, as any later run layer does.
        Assert.Equal("shared\nworker", workerRun.SystemInstructions!.Append);
        Assert.Equal("worker-model", workerRun.Clients.Chat.GetValueOrDefault()!.ModelName.GetValueOrDefault());
        Assert.Equal("shared\nreviewer", reviewerRun.SystemInstructions!.Append);
        Assert.False(reviewerRun.Clients.Chat.IsSpecified);
        Assert.Equal(ClientFamilyInheritanceMode.UseOwn, reviewerRun.ClientInheritance.For(ProviderClientFamily.Chat));
        Assert.Equal(
            ClientFamilyInheritanceMode.FallbackToParent,
            workerRun.ClientInheritance.For(ProviderClientFamily.Chat));
        Assert.Equal(TestHarnessWorkerIdentity, workerDeclaration.DeclarationIdentity!.CanonicalValue);
        Assert.Equal("coding/reviewer", reviewerDeclaration.Definition.AgentId);
    }

    [Fact]
    public void TargetNormalizationRejectsDuplicateAmbiguousAndUnknownTargets()
    {
        var composition = ProviderPayloadComposition.Create();
        var catalog = DeclarationCatalog(duplicateAgentId: true);
        var duplicate = Assert.Throws<AgentRunConfigurationException>(() =>
            SubAgentRunConfigurations.Normalize(
            [
                new() { Target = SubAgentTarget.All },
                new() { Target = SubAgentTarget.All }
            ], composition, catalog));
        var ambiguous = Assert.Throws<AgentRunConfigurationException>(() =>
            SubAgentRunConfigurations.Normalize(
                [new() { Target = SubAgentTarget.Agent("coding/worker") }], composition, catalog));
        var unknown = Assert.Throws<AgentRunConfigurationException>(() =>
            SubAgentRunConfigurations.Normalize(
                [new() { Target = SubAgentTarget.Agent("worker") }], composition, catalog));

        Assert.Equal("subagent_target_duplicate", duplicate.Code);
        Assert.Equal("subagent_target_ambiguous", ambiguous.Code);
        Assert.Equal("subagent_target_not_found", unknown.Code);
    }

    [Fact]
    public void OverlappingPropagationScopesResumeOuterSelectionAfterNearerScopeExpires()
    {
        var outer = new SubAgentClientPropagationScope
        {
            Client = new ChatClientConfig { ModelName = "outer" },
            Remaining = SubAgentClientPropagation.ThroughDepth(3)
        };
        var nearer = new SubAgentClientPropagationScope
        {
            Client = new ChatClientConfig { ModelName = "nearer" },
            Remaining = SubAgentClientPropagation.ThroughDepth(2)
        };
        var childRun = new SubAgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides { Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig { ModelName = "nearer" }) },
            PropagationScopes = [outer, nearer]
        };

        var descendant = SubAgentRuntime.CreateDescendantRunConfig(childRun)!;
        Assert.Equal("nearer", descendant.Clients.Chat.GetValueOrDefault()!.ModelName.GetValueOrDefault());
        Assert.Equal(2, descendant.PropagationScopes.Count);

        var afterNearerExpires = SubAgentRuntime.AdvancePropagationScopes(descendant.PropagationScopes);
        Assert.Equal("outer", Assert.Single(afterNearerExpires).Client.ModelName);
        Assert.IsType<DirectSubAgentClientPropagation>(afterNearerExpires[0].Remaining);
        Assert.Empty(SubAgentRuntime.AdvancePropagationScopes(afterNearerExpires));
    }

    [Fact]
    public void ExplicitChatPropagatesFromTheCurrentRunConfiguration()
    {
        var childRun = new SubAgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides { Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig { ModelName = "forced" }) },
            ClientPropagation = SubAgentClientPropagation.ThroughDepth(2)
        };

        var descendant = SubAgentRuntime.CreateDescendantRunConfig(childRun)!;

        Assert.Equal("forced", descendant.Clients.Chat.GetValueOrDefault()!.ModelName.GetValueOrDefault());
        Assert.IsType<DirectSubAgentClientPropagation>(Assert.Single(descendant.PropagationScopes).Remaining);
        Assert.Null(SubAgentRuntime.CreateDescendantRunConfig(new SubAgentRunConfig()));
    }

    private static string TestHarnessWorkerIdentity =>
        SubAgentDeclarationIdentity.OwnerIdentity(typeof(TestHarness)) + "\nWorker";

    private static SubAgentDeclarationCatalog DeclarationCatalog(bool duplicateAgentId = false)
    {
        var owner = SubAgentDeclarationIdentity.OwnerIdentity(typeof(TestHarness));
        SubAgentActionDescriptor Create(string member, string agentId, string action)
        {
            var identity = new SubAgentDeclarationIdentity
            {
                OwnerHarnessIdentity = owner,
                MemberName = member
            };
            return new SubAgentActionDescriptor
            {
                ParentToolHarness = nameof(TestHarness),
                RequiresToolHarnessActivation = false,
                Action = action,
                Description = action,
                CapabilityId = identity.CreateCapabilityId(),
                DeclarationMemberName = member,
                DeclarationIdentity = identity,
                Definition = SubAgent.FromConfig(
                    agentId,
                    action,
                    action,
                    new AgentConfig { Name = action }),
                InvocationModePolicy = AgentInvocationModePolicy.ModelChoice,
                InvocationModeHandling = AgentInvocationModeHandling.ToolBody,
                ContextPolicy = SubAgentContextPolicy.Fresh,
                RequiresPermission = true
            };
        }
        return SubAgentDeclarationCatalog.Create(new SubAgentActionDescriptor[]
        {
            Create(nameof(TestHarness.Worker), "coding/worker", "worker"),
            Create(nameof(TestHarness.Reviewer), "coding/reviewer", "reviewer"),
            Create("WorkerAlias", "coding/worker", "worker-alias")
        }.Take(duplicateAgentId ? 3 : 2));
    }

    private static class ProviderPayloadComposition
    {
        public static ProviderComposition Create()
        {
            var backend = new ProviderBackendDescriptor
            {
                BackendKey = "default",
                IsDefault = true,
                Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
                {
                    [ProviderClientFamily.Chat] = new() { Family = ProviderClientFamily.Chat }
                },
                Authentication =
                [
                    new ProviderAuthenticationDescriptor
                    {
                        Kind = ProviderAuthenticationKind.ApiKey,
                        IsDefault = true,
                        DefaultSecretKey = "test:ApiKey",
                        SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.Chat }
                    }
                ]
            };
            var descriptor = new TestProviderDescriptor(backend);
            var contract = new ProviderPayloadJsonContract(
                "test",
                ProviderClientFamily.Chat,
                ProviderPayloadKind.Configuration,
                typeof(TestPayload),
                TestPayloadJsonContext.Default.TestPayload);
            return ProviderComposition.Create([
                new(
                    [descriptor],
                    [new("test", ["default"], [ProviderClientFamily.Chat], static () => throw new NotSupportedException())],
                    [contract],
                    [])
            ]);
        }

        private sealed class TestProviderDescriptor(ProviderBackendDescriptor backend) : IProviderDescriptor
        {
            public string ProviderKey => "test";
            public string DisplayName => "Test";
            public Uri? DocumentationUri => null;
            public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families { get; } =
                new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
                {
                    [ProviderClientFamily.Chat] = new() { Family = ProviderClientFamily.Chat }
                };
            public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
                new Dictionary<string, ProviderBackendDescriptor> { [backend.BackendKey] = backend };
            public IReadOnlyList<string> Aliases => [];
        }
    }

    private sealed class TestPayload : IProviderConfig
    {
        public string? Value { get; set; }
    }

    private sealed class TestHarness
    {
        public static void Worker() { }
        public static void Reviewer() { }
    }

    [JsonSerializable(typeof(TestPayload))]
    private partial class TestPayloadJsonContext : JsonSerializerContext;
}
