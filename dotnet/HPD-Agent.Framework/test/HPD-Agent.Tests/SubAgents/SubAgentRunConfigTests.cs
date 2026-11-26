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
            SystemInstructions = new SystemInstructionsRunConfig { Append = "child-only" },
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig { ModelName = "child-model" }
            }
        };

        Assert.IsAssignableFrom<AgentRunConfig>(config);
        Assert.Equal("child-only", config.SystemInstructions!.Append);
        Assert.Equal("child-model", config.Clients.Chat!.ModelName);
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
    public void DurablePolicyFingerprintIncludesInitialRunConfiguration()
    {
        var chat = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "test" },
            ModelName = "child-model"
        };
        var first = SubAgentExecutionPolicy.Create(
            new AgentRunConfig { SystemInstructions = new() { Append = "first" } },
            new AgentClientsConfig { Chat = chat },
            new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource> { [ProviderClientFamily.Chat] = SubAgentClientSelectionSource.InputSubAgentRun },
            new AgentSecurityRunConfig(),
            new NoSubAgentClientPropagation());
        var second = SubAgentExecutionPolicy.Create(
            new AgentRunConfig { SystemInstructions = new() { Append = "second" } },
            new AgentClientsConfig { Chat = chat },
            new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource> { [ProviderClientFamily.Chat] = SubAgentClientSelectionSource.InputSubAgentRun },
            new AgentSecurityRunConfig(),
            new NoSubAgentClientPropagation());

        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
    }

    [Fact]
    public void DurablePolicyFingerprintIncludesToolOutputPolicy()
    {
        var chat = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "test" },
            ModelName = "child-model"
        };
        SubAgentExecutionPolicy Create(bool enabled) => SubAgentExecutionPolicy.Create(
            new AgentRunConfig
            {
                ToolOutputs = new ToolOutputRunPolicy
                {
                    Enabled = enabled,
                    RetrievalLimits = new ContentRetrievalLimits { MaxReadCallsPerTurn = 3 }
                }
            },
            new AgentClientsConfig { Chat = chat },
            new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource>
            {
                [ProviderClientFamily.Chat] = SubAgentClientSelectionSource.InputSubAgentRun
            },
            new AgentSecurityRunConfig(),
            new NoSubAgentClientPropagation());

        Assert.NotEqual(Create(true).Fingerprint, Create(false).Fingerprint);
    }

    [Fact]
    public void DurablePolicyRejectsRuntimeOnlyInitialConfiguration()
    {
        var run = new AgentRunConfig
        {
            Streaming = new StreamingRunConfig { Callback = _ => Task.CompletedTask }
        };
        var chat = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "test" },
            ModelName = "child-model"
        };

        var error = Assert.Throws<InvalidOperationException>(() =>
            SubAgentExecutionPolicy.Create(
                run,
                new AgentClientsConfig { Chat = chat },
                new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource> { [ProviderClientFamily.Chat] = SubAgentClientSelectionSource.InputSubAgentRun },
                new AgentSecurityRunConfig(),
                new NoSubAgentClientPropagation()));

        Assert.Equal("subagent_run_config_not_portable", error.Message);
    }

    [Fact]
    public void DurablePolicyFingerprintIncludesAuthenticationAndAuthority()
    {
        SubAgentExecutionPolicy Create(string accountId, AgentApprovalPolicy approval)
        {
            var clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference
                    {
                        Key = "openai",
                        Authentication = new OAuthProviderAuthentication { AccountId = accountId }
                    },
                    ModelName = "child-model"
                }
            };
            return SubAgentExecutionPolicy.Create(
                null,
                clients,
                new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource>
                {
                    [ProviderClientFamily.Chat] = SubAgentClientSelectionSource.InputSubAgentRun
                },
                new AgentSecurityRunConfig { Approval = approval },
                new NoSubAgentClientPropagation());
        }

        var baseline = Create("personal", AgentApprovalPolicy.ReviewProtectedActions);

        Assert.NotEqual(baseline.Fingerprint,
            Create("work", AgentApprovalPolicy.ReviewProtectedActions).Fingerprint);
        Assert.NotEqual(baseline.Fingerprint,
            Create("personal", AgentApprovalPolicy.AutoApprove).Fingerprint);
    }

    [Fact]
    public void LockedSelectionAllowsPerTurnOptionsButRejectsSelectionChangesAndUnavailableFamilies()
    {
        var policy = SubAgentExecutionPolicy.Create(
            null,
            new AgentClientsConfig
            {
                Transport = AgentModelTransportMode.Chat,
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference { Key = "test" },
                    ModelName = "locked-model"
                }
            },
            new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource>
            {
                [ProviderClientFamily.Chat] = SubAgentClientSelectionSource.InputSubAgentRun
            },
            new AgentSecurityRunConfig(),
            new NoSubAgentClientPropagation());

        var applied = policy.ApplyLockedSelections(new AgentClientsConfig
        {
            Chat = new ChatClientConfig { Temperature = 0.25, MaxOutputTokens = 512 }
        });
        Assert.Equal("locked-model", applied.Chat!.ModelName);
        Assert.Equal(0.25, applied.Chat.Temperature);
        Assert.Equal(512, applied.Chat.MaxOutputTokens);
        Assert.False(applied.Chat.AuthenticationIsInherited);

        Assert.Throws<InvalidOperationException>(() => policy.ApplyLockedSelections(new AgentClientsConfig
        {
            Chat = new ChatClientConfig { ModelName = "different" }
        }));
        Assert.Throws<InvalidOperationException>(() => policy.ApplyLockedSelections(new AgentClientsConfig
        {
            Embeddings = new EmbeddingsClientConfig { ModelName = "new-family" }
        }));
    }

    [Fact]
    public void ProviderPayloadsSurviveDurablePolicyAndHydrateAtExecution()
    {
        var composition = ProviderPayloadComposition.Create();
        var chat = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "test",
                Backend = "default",
                Authentication = new ApiKeyProviderAuthentication { SecretKey = "test:ApiKey" }
            },
            ModelName = "payload-model",
            ProviderConfig = new TestPayload { Value = "payload-marker" }
        };
        var policy = SubAgentExecutionPolicy.Create(
            new AgentRunConfig { Clients = new AgentClientsConfig { Chat = chat } },
            new AgentClientsConfig { Chat = chat },
            new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource>
            {
                [ProviderClientFamily.Chat] = SubAgentClientSelectionSource.InputSubAgentRun
            },
            new AgentSecurityRunConfig(),
            new NoSubAgentClientPropagation(),
            composition: composition);

        Assert.Equal(
            "payload-marker",
            Assert.IsType<TestPayload>(policy.LockedClients.Chat!.ProviderConfig).Value);
        Assert.Contains("\"providerConfig\"", policy.PortableLockedClients, StringComparison.Ordinal);

        var durableJson = JsonSerializer.Serialize(
            policy,
            AgentEventJsonContext.Default.SubAgentExecutionPolicy);
        var restored = JsonSerializer.Deserialize(
            durableJson,
            AgentEventJsonContext.Default.SubAgentExecutionPolicy)!;
        restored.Validate();

        var hydrated = restored.Hydrate(composition);
        Assert.Equal(
            "payload-marker",
            Assert.IsType<TestPayload>(hydrated.LockedClients.Chat!.ProviderConfig).Value);
        Assert.Equal(
            "payload-marker",
            Assert.IsType<TestPayload>(
                hydrated.InitialRunConfig!.Clients.Chat!.ProviderConfig).Value);
    }

    [Fact]
    public async Task ChildAdmissionAcceptsPortableProviderPayload()
    {
        var composition = ProviderPayloadComposition.Create();
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var parent = new ThreadKey("session", "parent");
        await store.SaveSessionAsync(new AgentSession(parent.SessionId));
        await store.AppendThreadEventsAsync(parent,
        [
            new ThreadCreatedEvent("parent", null, null, null, null, DateTime.UtcNow)
            {
                SessionId = parent.SessionId,
                ThreadId = parent.ThreadId
            }
        ], new ThreadAppendCondition(ThreadJournalCursor.Start(1)));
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
        var state = AgentLoopState.InitialSafe([], "run", "conversation", "parent");
        var agentContext = new AgentContext(
            "parent",
            "conversation",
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
        var context = new FunctionExecutionContext(before, new FunctionRequest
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

        var policy = SubAgentRuntime.ResolveExecutionPolicy(
            definition, CapabilityId.Create("test:worker"), context);

        Assert.Equal(
            "payload-marker",
            Assert.IsType<TestPayload>(policy.LockedClients.Chat!.ProviderConfig).Value);
        Assert.Contains("\"providerConfig\"", policy.PortableLockedClients, StringComparison.Ordinal);
        Assert.True(policy.ApplyLockedSelections(new AgentClientsConfig())
            .Chat!.AuthenticationIsInherited);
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
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference { Key = "test", Backend = "default" },
                    ModelName = "worker-model",
                    ProviderConfig = new TestPayload { Value = "worker-payload" }
                }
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
        var workerRun = SubAgentRunConfigurations.Merge(normalized[0], normalized[1], composition);
        var reviewerRun = SubAgentRunConfigurations.Merge(normalized[0], normalized[2], composition);

        Assert.Equal("worker", workerRun.SystemInstructions!.Append);
        Assert.Equal("worker-model", workerRun.Clients.Chat!.ModelName);
        Assert.Equal("reviewer", reviewerRun.SystemInstructions!.Append);
        Assert.Null(reviewerRun.Clients.Chat);
        Assert.Equal(ClientFamilyInheritanceMode.UseOwn, reviewerRun.ClientInheritance.Chat);
        Assert.Equal(
            ClientFamilyInheritanceMode.FallbackToParent,
            workerRun.ClientInheritance.Chat);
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
            Remaining = new RemainingSubAgentClientPropagation(2),
            Source = SubAgentClientSelectionSource.InputSubAgentRun
        };
        var nearer = new SubAgentClientPropagationScope
        {
            Client = new ChatClientConfig { ModelName = "nearer" },
            Remaining = new RemainingSubAgentClientPropagation(1),
            Source = SubAgentClientSelectionSource.InputSubAgentRun
        };
        var policy = SubAgentExecutionPolicy.Create(
            null,
            new AgentClientsConfig { Chat = new ChatClientConfig { ModelName = "current" } },
            new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource>
            {
                [ProviderClientFamily.Chat] = SubAgentClientSelectionSource.InputSubAgentRun
            },
            new AgentSecurityRunConfig(),
            new RemainingSubAgentClientPropagation(1),
            propagationScopes: [outer, nearer]);

        var descendant = SubAgentRuntime.CreateDescendantRunConfig(policy)!;
        Assert.Equal("nearer", descendant.Clients.Chat!.ModelName);
        Assert.Equal(2, descendant.PropagationScopes.Count);

        var afterNearerExpires = SubAgentRuntime.AdvancePropagationScopes(descendant.PropagationScopes);
        Assert.Equal("outer", Assert.Single(afterNearerExpires).Client.ModelName);
        Assert.Equal(1, Assert.IsType<RemainingSubAgentClientPropagation>(
            afterNearerExpires[0].Remaining).RemainingDepth);
        Assert.Empty(SubAgentRuntime.AdvancePropagationScopes(afterNearerExpires));
    }

    [Fact]
    public void ExecutionFingerprintIncludesTargetIdentityAndPropagationScopes()
    {
        var identity = new SubAgentDeclarationIdentity
        {
            OwnerHarnessIdentity = "assembly:Harness",
            MemberName = "Worker"
        };
        var scope = new SubAgentClientPropagationScope
        {
            Client = new ChatClientConfig { ModelName = "forced" },
            Remaining = new RemainingSubAgentClientPropagation(2),
            Source = SubAgentClientSelectionSource.InputSubAgentRun
        };
        SubAgentExecutionPolicy Create(SubAgentTarget target, bool includeScope) =>
            SubAgentExecutionPolicy.Create(
                null,
                new AgentClientsConfig { Chat = new ChatClientConfig { ModelName = "current" } },
                new Dictionary<ProviderClientFamily, SubAgentClientSelectionSource>
                {
                    [ProviderClientFamily.Chat] = SubAgentClientSelectionSource.InputSubAgentRun
                },
                new AgentSecurityRunConfig(),
                new NoSubAgentClientPropagation(),
                target: target,
                resolvedDeclarationIdentity: identity,
                propagationScopes: includeScope ? [scope] : []);

        Assert.NotEqual(
            Create(SubAgentTarget.All, false).Fingerprint,
            Create(SubAgentTarget.Agent("coding/worker"), false).Fingerprint);
        Assert.NotEqual(
            Create(SubAgentTarget.All, false).Fingerprint,
            Create(SubAgentTarget.All, true).Fingerprint);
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
