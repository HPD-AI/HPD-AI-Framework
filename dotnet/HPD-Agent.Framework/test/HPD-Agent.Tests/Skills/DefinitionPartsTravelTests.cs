using System.Text;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.Middleware;
using HPD.Agent.Tests.TestToolHarnesses;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Skills;

/// <summary>
/// Harness skill sources, code-supplied capability sources, and configured middleware are parts of the
/// definition: a runtime-built agent cloned from a code definition gets them as the default agent does.
/// </summary>
public sealed class DefinitionPartsTravelTests
{
    [Fact]
    public async Task SkillSources_TravelWithTheHarnessReference_ToARuntimeBuiltAgent()
    {
        var source = new InMemorySkillSource([RuntimeSkill("traveling")]);
        var definition = new AgentBuilder(new AgentConfig { Name = "worker" })
            .WithToolHarness<CombinedCapabilitiesTools>(options => options.AddSkillSource(source))
            .Config;
        var reference = Assert.Single(definition.ToolHarnesses);
        Assert.Same(source, Assert.Single(reference.SkillSources!));

        await using var root = await BuildRootAsync();
        root.RuntimeCatalog!.RegisterCode("worker", definition, "test");
        var worker = await root.RuntimeCatalog.GetOrBuildAsync("worker", CancellationToken.None);

        Assert.NotSame(definition, worker.Config);
        Assert.Same(source, Assert.Single(worker.Config!.ToolHarnesses.Single(static harness => harness.SkillSources is not null).SkillSources!));
        Assert.Contains(FunctionNames(worker), name => name == "traveling");
    }

    [Fact]
    public async Task StoredSkillSelectors_AreDefinitionData_AndUseTheRuntimesSkillStore()
    {
        var store = new ContentStoreSkillStore(new InMemoryContentStore(), ContentStoreScopes.Skills);
        await store.InstallAsync(CreatePackage("support", "1"));
        var definition = new AgentBuilder(new AgentConfig { Name = "worker" })
            .WithToolHarness<CombinedCapabilitiesTools>(options => options.AddSkillsFromStore(SkillQuery.ByIds("support")))
            .Config;

        // A selector against the runtime's store is portable and round-trips.
        var json = HpdAgentConfigSerializer.Serialize(definition);
        var restored = HpdAgentConfigSerializer.Deserialize(json)!;
        var query = Assert.Single(Assert.Single(restored.ToolHarnesses).StoredSkills!);
        Assert.Equal(["support"], query.Ids!);
        Assert.Contains("\"storedSkills\"", json, StringComparison.Ordinal);

        await using var root = await new AgentBuilder(RootConfig(), TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithSkillStore(store)
            .WithHostAutoApproval()
            .BuildAsync();
        root.RuntimeCatalog!.RegisterCode("worker", restored, "test");
        var worker = await root.RuntimeCatalog.GetOrBuildAsync("worker", CancellationToken.None);

        Assert.Contains(FunctionNames(worker), name => name == "support_skill");
    }

    [Fact]
    public async Task ExplicitSkillStores_AreProcessLocal_AndTravelToARuntimeBuiltAgent()
    {
        var store = new ContentStoreSkillStore(new InMemoryContentStore(), ContentStoreScopes.Skills);
        await store.InstallAsync(CreatePackage("explicit", "1"));
        var definition = new AgentBuilder(new AgentConfig { Name = "worker" })
            .WithToolHarness<CombinedCapabilitiesTools>(options => options.AddSkillsFromStore(store))
            .Config;
        var reference = Assert.Single(definition.ToolHarnesses);
        Assert.Null(reference.StoredSkills);
        Assert.Same(store, Assert.Single(reference.SkillStores!).Store);

        await using var root = await BuildRootAsync();
        root.RuntimeCatalog!.RegisterCode("worker", definition, "test");
        var worker = await root.RuntimeCatalog.GetOrBuildAsync("worker", CancellationToken.None);

        Assert.Contains(FunctionNames(worker), name => name == "explicit_skill");
    }

    [Fact]
    public async Task CapabilitySources_TravelWithTheDefinition_ToARuntimeBuiltAgent()
    {
        var factory = new MarkerSourceFactory();
        var definition = new AgentBuilder(new AgentConfig { Name = "worker" })
            .AddCapabilitySource(new AgentCapabilitySourceRegistration(
                factory,
                CapabilitySourceInitialLoadPolicy.Required,
                CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood))
            .Config;
        Assert.Same(factory, Assert.Single(definition.CapabilitySources).Factory);
        var copy = definition.Clone();
        Assert.Same(definition.CapabilitySources[0], Assert.Single(copy.CapabilitySources));

        await using var root = await BuildRootAsync();
        root.RuntimeCatalog!.RegisterCode("worker", definition, "test");
        await Assert.ThrowsAnyAsync<Exception>(() => root.RuntimeCatalog.GetOrBuildAsync("worker", CancellationToken.None));

        // The runtime-built agent created a source from the definition's factory; the root never did.
        Assert.Equal(1, factory.Creates);
    }

    [Fact]
    public async Task ConfiguredMiddleware_IsDefinitionData_AndARuntimeBuiltAgentConstructsItsOwn()
    {
        var definition = new AgentBuilder(new AgentConfig { Name = "worker" })
            .WithMiddleware<TestConfigurable>(new TestConfigurableConfig { Limit = 7 })
            .Config;
        var reference = Assert.Single(definition.Middlewares);
        Assert.Equal("TestConfigurable", reference.Name);
        Assert.Equal(7, reference.Config!.Value.GetProperty("limit").GetInt32());
        Assert.NotNull(HpdAgentConfigSerializer.Serialize(definition));

        await using var root = await BuildRootAsync();
        root.RuntimeCatalog!.RegisterCode("worker", definition, "test");
        var worker = await root.RuntimeCatalog.GetOrBuildAsync("worker", CancellationToken.None);

        Assert.Empty(root.Middlewares.OfType<TestConfigurable>());
        Assert.Equal(7, Assert.Single(worker.Middlewares.OfType<TestConfigurable>()).Config.AgentDefaults.Limit);
    }

    public static TheoryData<string, Action<AgentConfig>> LiveParts() => new()
    {
        { "toolHarnesses[0].skillSources", config => config.ToolHarnesses.Add(new ToolHarnessReference
            {
                Name = nameof(CombinedCapabilitiesTools),
                SkillSources = [new InMemorySkillSource()]
            }) },
        { "toolHarnesses[0].skillStores", config => config.ToolHarnesses.Add(new ToolHarnessReference
            {
                Name = nameof(CombinedCapabilitiesTools),
                SkillStores = [new ToolHarnessSkillStoreSource(
                    new ContentStoreSkillStore(new InMemoryContentStore(), ContentStoreScopes.Skills),
                    new SkillQuery())]
            }) },
        { "capabilitySources", config => config.CapabilitySources.Add(new AgentCapabilitySourceRegistration(
                new MarkerSourceFactory(),
                CapabilitySourceInitialLoadPolicy.Required,
                CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood)) }
    };

    [Theory]
    [MemberData(nameof(LiveParts))]
    public void ToPortable_RefusesALivePart_AtItsPath(string path, Action<AgentConfig> set)
    {
        var config = new AgentConfig { Name = "live" };
        set(config);

        var error = Assert.Throws<AgentRunConfigurationException>(() => config.ToPortable());

        Assert.Equal("RuntimeOnlyProviderConfiguration", error.Code);
        Assert.Equal(path, error.Path);
        Assert.Empty(AgentConfigCopies.ProcessLocalMembers(AgentConfigCopies.PortablePart(config)));
    }

    private static Task<Agent> BuildRootAsync() =>
        new AgentBuilder(RootConfig(), TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .BuildAsync();

    private static AgentConfig RootConfig() => new()
    {
        Name = "root",
        Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
    };

    private static IEnumerable<string> FunctionNames(Agent agent) =>
        agent.DefaultOptions!.Tools!.OfType<AIFunction>().Select(static function => function.Name);

    private static Skill RuntimeSkill(string name) => Skill.Create(
        id: name + "@1",
        name: name,
        description: "Provides runtime-specific guidance.",
        instructions: SkillInstructions.FromText("Use runtime guidance."),
        capabilities:
        [
            SkillCapabilities.Resource(name + "_guide", "Reads the guide.", "Runtime guide.")
        ]);

    private static SkillPackage CreatePackage(string id, string version) => new()
    {
        Manifest = new SkillPackageManifest
        {
            Id = id,
            Name = id + "_skill",
            Description = "Provides installed guidance.",
            Version = version
        },
        Instructions = new MemoryStream(Encoding.UTF8.GetBytes("Installed instructions."))
    };

    /// <summary>Counts source creations and fails each, so a build that uses it is observable.</summary>
    private sealed class MarkerSourceFactory : IAgentCapabilitySourceFactory
    {
        public int Creates;
        public CapabilitySourceId Id { get; } = CapabilitySourceId.Create("test.marker");

        public ValueTask<IAgentCapabilitySource> CreateAsync(IServiceProvider? services, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Creates);
            throw new InvalidOperationException("marker source created");
        }
    }
}
