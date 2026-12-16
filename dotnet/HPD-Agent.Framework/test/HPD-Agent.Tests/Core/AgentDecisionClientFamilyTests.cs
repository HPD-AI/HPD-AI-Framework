#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.
using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// The <see cref="ProviderClientFamily.Decision"/> family: an agent's <see cref="IDecisionClient"/>, resolved,
/// wrapped, accounted and lent like the agent's other provider clients.
/// </summary>
public sealed class AgentDecisionClientFamilyTests
{
    [Fact]
    public async Task AProviderNamedDecisionClient_ResolvesFromTheClientSet()
    {
        var provider = new DecisionTestProvider();
        await using var runtime = await BuildAsync(provider, Decider());

        await using var clients = await runtime.AcquireClientsAsync("decider");
        var decisions = await clients.GetDecisionClientAsync();

        Assert.NotNull(decisions);
        Assert.Same(provider.Decisions, decisions!.GetService(typeof(FakeDecisionClient)));
        var identity = clients.GetExecutionIdentity(ProviderClientFamily.Decision)!;
        Assert.Equal(("decision-test", "decision-model"), (identity.ProviderKey, identity.ModelName));
        Assert.Equal("decision-model", clients.GetResolvedConfig(ProviderClientFamily.Decision)!.ModelName);
        Assert.Equal(1, provider.Constructions.GetValueOrDefault(ProviderClientFamily.Decision));
    }

    [Fact]
    public async Task AnAgentWithoutADecisionClient_GetsNull()
    {
        var config = Decider();
        config = config with { Clients = config.Clients with { Decision = null } };
        await using var runtime = await BuildAsync(new DecisionTestProvider(), config);

        await using var clients = await runtime.AcquireClientsAsync("decider");

        Assert.Null(await clients.GetDecisionClientAsync());
    }

    [Fact]
    public async Task ADecisionClientObject_IsUsedInsteadOfTheProvider()
    {
        var provider = new DecisionTestProvider();
        var own = new FakeDecisionClient();
        var config = Decider();
        config = config.WithClientConfig<DecisionClientConfig>(HPD.Agent.Providers.ProviderClientFamily.Decision, c => c with { Override = ClientOverride<IDecisionClient>.Borrow(own, "custom", "local", "custom/decision") });
        await using var runtime = await BuildAsync(provider, config);

        await using var clients = await runtime.AcquireClientsAsync("decider");

        Assert.Same(own, (await clients.GetDecisionClientAsync())!.GetService(typeof(FakeDecisionClient)));
        Assert.Equal("custom", clients.GetExecutionIdentity(ProviderClientFamily.Decision)!.ProviderKey);
        Assert.Equal(0, provider.Constructions.GetValueOrDefault(ProviderClientFamily.Decision));
    }

    [Fact]
    public async Task TheRunsSelection_ComesBeforeTheAgentsOwn()
    {
        await using var runtime = await BuildAsync(new DecisionTestProvider(), Decider());
        var runClient = new FakeDecisionClient();
        var run = new AgentRunConfig();
        run.Clients = run.Clients with { Decision = DecisionClientConfigOverrides.FromDefinition(new DecisionClientConfig
        {
            Override = ClientOverride<IDecisionClient>.Borrow(runClient, "run", "local", "run/decision")
        }) };

        await using var clients = await runtime.AcquireClientsAsync("decider", run);

        Assert.Same(runClient, (await clients.GetDecisionClientAsync())!.GetService(typeof(FakeDecisionClient)));
        Assert.Equal("run", clients.GetExecutionIdentity(ProviderClientFamily.Decision)!.ProviderKey);
    }

    [Fact]
    public async Task DecisionClientMiddleware_WrapsTheResolvedClient_FirstOutermost()
    {
        var calls = new List<string>();
        var config = Decider()
            .UseDecisionClientMiddleware((client, _) => new RecordingDecisionClient(client, "outer", calls))
            .UseDecisionClientMiddleware((client, _) => new RecordingDecisionClient(client, "inner", calls));
        var provider = new DecisionTestProvider();
        await using var runtime = await BuildAsync(provider, config);
        await using var clients = await runtime.AcquireClientsAsync("decider");

        var decisions = (await clients.GetDecisionClientAsync())!;
        var response = await decisions.GetDecisionAsync(Request());

        Assert.Equal(["outer", "inner"], calls);
        Assert.Equal(1, provider.Decisions.Requests);
        Assert.IsType<BinaryDecisionAnswer>(response.GetAnswer("refund"));
    }

    [Fact]
    public async Task TheDecisionAccountingWrapper_RecordsADecisionOperation()
    {
        var collector = new MessageTurnUsageCollector("turn-decision");
        collector.ConfigureCommitter((terminal, _) =>
        {
            var usageEvent = (ProviderOperationUsageEvent)terminal with { ThreadSequenceNumber = 1 };
            collector.TryAcceptCommitted(new(
                usageEvent.EventId, usageEvent.MessageTurnId, usageEvent.ThreadSequenceNumber,
                usageEvent.ProviderAttemptId, usageEvent.ProviderRequestId, usageEvent.Attempt,
                usageEvent.OperationKind, usageEvent.Family, usageEvent.Outcome, usageEvent.Usage,
                usageEvent.ProviderKey, usageEvent.ModelId, usageEvent.ResponseId));
            return ValueTask.FromResult<AgentEvent>(usageEvent);
        });
        var inner = new FakeDecisionClient();
        using var accounted = new UsageAccountingDecisionClient(inner, "decision-test", "decision-model");

        using (ProviderOperationAccountingScope.Push(collector))
            await accounted.GetDecisionAsync(Request(), new DecisionOptions { ModelId = "per-call-model" });

        inner.Requests.Should().Be(1);
        var measurement = (await collector.CloseAsync()).Operations.Should().ContainSingle().Subject;
        measurement.OperationKind.Should().Be(ProviderOperationKind.Decision);
        measurement.Family.Should().Be(ProviderClientFamily.Decision);
        measurement.ProviderKey.Should().Be("decision-test");
        measurement.ModelId.Should().Be("per-call-model");
        measurement.Usage!.TotalTokenCount.Should().Be(11);
    }

    [Fact]
    public void AgentClientsConfig_StoresTheDecisionFamily()
    {
        var clients = new AgentClientsConfig();
        var decision = new DecisionClientConfig { ModelName = "decision-model" };

        clients = clients.WithFamilyConfig(ProviderClientFamily.Decision, decision);

        Assert.Same(decision, clients.Decision);
        Assert.Same(decision, clients.GetFamilyConfig(ProviderClientFamily.Decision));
        Assert.Throws<ArgumentException>(() =>
            clients.WithFamilyConfig(ProviderClientFamily.Decision, new ChatClientConfig()));
    }

    [Fact]
    public void ChildAgents_FallBackToTheParentsDecisionClient_ByDefault()
    {
        Assert.Equal(ClientFamilyInheritanceMode.FallbackToParent, new AgentClientInheritance().For(ProviderClientFamily.Decision));
    }

    [Fact]
    public void TheDecisionFamily_SerializesUnderClients()
    {
        var config = new AgentConfig { Name = "decider" };
        config = config with { Clients = config.Clients with { Decision = new DecisionClientConfig
        {
            Provider = new ProviderReference { Key = "decision-test" },
            ModelName = "decision-model"
        } } };

        var json = JsonSerializer.Serialize(config, HPDJsonContext.Default.AgentConfig);
        var read = JsonSerializer.Deserialize(json, HPDJsonContext.Default.AgentConfig)!;

        Assert.Equal("decision-model", read.Clients.Decision!.ModelName);
        Assert.Equal("decision-test", read.Clients.Decision.Provider!.Key);
    }

    private static DecisionRequest Request() =>
        new([new BinaryDecisionQuestion("refund", "Is the customer asking for a refund?")])
        {
            Contents = [new TextContent("I was charged twice, please refund one of them.")]
        };

    private static AgentConfig Decider()
    {
        var config = new AgentConfig { Name = "decider" };
        config = config with { Clients = config.Clients with { Chat = new ChatClientConfig { Provider = new ProviderReference { Key = "decision-test" } } } };
        config = config with { Clients = config.Clients with { Decision = new DecisionClientConfig
        {
            Provider = new ProviderReference { Key = "decision-test" },
            ModelName = "decision-model"
        } } };
        return config;
    }

    private static Task<AgentRuntime> BuildAsync(DecisionTestProvider provider, AgentConfig config) =>
        new AgentRuntimeBuilder(DecisionTestProvider.Composition(provider))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(config.Name!, config)
            .BuildAsync();

    internal sealed class FakeDecisionClient : IDecisionClient
    {
        private int _requests;
        public int Requests => _requests;

        public Task<DecisionResponse> GetDecisionAsync(
            DecisionRequest request, DecisionOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(new DecisionResponse(
                [.. request.Questions.Select(static question => (DecisionAnswer)new BinaryDecisionAnswer(question.Id, 0.9))])
            {
                ModelId = options?.ModelId ?? "decision-model",
                Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 1, TotalTokenCount = 11 }
            });
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose() { }
    }

    private sealed class RecordingDecisionClient(IDecisionClient inner, string name, List<string> calls)
        : DelegatingDecisionClient(inner)
    {
        public override Task<DecisionResponse> GetDecisionAsync(
            DecisionRequest request, DecisionOptions? options = null, CancellationToken cancellationToken = default)
        {
            calls.Add(name);
            return base.GetDecisionAsync(request, options, cancellationToken);
        }
    }

    /// <summary>A "decision-test" provider of chat and decision clients.</summary>
    private sealed class DecisionTestProvider :
        IProvider,
        IProviderClientFactory<IChatClient>,
        IProviderClientFactory<IDecisionClient>
    {
        private static readonly ProviderClientFamily[] AllFamilies =
            [ProviderClientFamily.Chat, ProviderClientFamily.Decision];

        public FakeChatClient Chat { get; } = new();
        public FakeDecisionClient Decisions { get; } = new();
        public ConcurrentDictionary<ProviderClientFamily, int> Constructions { get; } = new();

        public static ProviderComposition Composition(DecisionTestProvider provider) =>
            ProviderComposition.Create([
                new ProviderManifestFragment(
                    [new Descriptor()],
                    [new ProviderRuntimeFactoryRegistration("decision-test", ["local"], AllFamilies, () => provider)],
                    [],
                    [])
            ]);

        public string ProviderKey => "decision-test";
        public string DisplayName => "Decision test";

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
            ProviderClientCredentialBinding.ConstructionTime;

        ValueTask<ProviderClientConstruction<IChatClient>> IProviderClientFactory<IChatClient>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) =>
            Create<IChatClient>(context, Chat);

        ValueTask<ProviderClientConstruction<IDecisionClient>> IProviderClientFactory<IDecisionClient>.CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken) =>
            Create<IDecisionClient>(context, Decisions);

        private ValueTask<ProviderClientConstruction<TClient>> Create<TClient>(
            ProviderClientConstructionContext context,
            TClient client)
            where TClient : class
        {
            Constructions.AddOrUpdate(context.EffectiveConfig.Family, 1, static (_, count) => count + 1);
            return ValueTask.FromResult(new ProviderClientConstruction<TClient>
            {
                Client = client,
                Owner = ProviderClientConstructionUtilities.Own()
            });
        }

        public ProviderMetadata GetMetadata() => new()
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            Families = Descriptor.FamilyDescriptors
        };

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
            ProviderValidationResult.Success();

        public HPD.Agent.ErrorHandling.IProviderErrorHandler CreateErrorHandler() =>
            new HPD.Agent.ErrorHandling.GenericErrorHandler();

        private sealed class Descriptor : IProviderDescriptor
        {
            internal static readonly IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> FamilyDescriptors =
                AllFamilies.ToDictionary(family => family, family => new ProviderFamilyDescriptor
                {
                    Family = family,
                    Lifetime = ProviderFamilyLifetime.ReusableClient
                });

            public string ProviderKey => "decision-test";
            public string DisplayName => "Decision test";
            public Uri? DocumentationUri => null;
            public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families => FamilyDescriptors;
            public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
                new Dictionary<string, ProviderBackendDescriptor>
                {
                    ["local"] = new()
                    {
                        BackendKey = "local",
                        IsDefault = true,
                        Families = FamilyDescriptors,
                        Authentication =
                        [
                            new ProviderAuthenticationDescriptor
                            {
                                Kind = ProviderAuthenticationKind.Anonymous,
                                IsDefault = true,
                                SupportedFamilies = AllFamilies.ToHashSet()
                            }
                        ]
                    }
                };
            public IReadOnlyList<string> Aliases => [];
        }
    }
}
