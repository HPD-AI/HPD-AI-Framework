using FluentAssertions;
using HPD.Agent;
using HPD.Agent.Hosting.Tests;
using HPD.Agent.Hosting.Tests.Infrastructure;

namespace HPD.Agent.Hosting.Tests.Data;

public class AgentRuntimeAgentStoreDxTests
{
    [Fact]
    public async Task BuildAsync_WithoutAgentStore_UsesARuntimeOwnedInMemoryStore()
    {
        var agentId = $"default-store-{Guid.NewGuid():N}";

        await using var first = await CreateRuntime(agentId, CreateConfig("First Agent")).BuildAsync();
        await using var second = await CreateRuntime(agentId).BuildAsync();

        // Code agents are never written to a store, so the second runtime sees only its own definition.
        (await second.GetAgentAsync(agentId)).Config!.Name.Should().Be(agentId);
        (await second.Agents.GetAsync(agentId))!.Source.Should().Be(AgentDefinitionSource.Code);
    }

    [Fact]
    public async Task BuildAsync_WithConfiguredStore_NeverSavesTheCodeAgent()
    {
        var store = new RecordingAgentStore();
        var agentId = $"persist-{Guid.NewGuid():N}";

        await using var runtime = await CreateRuntime(agentId, CreateConfig("Code Agent"))
            .WithAgentStore(store)
            .BuildAsync();
        var agent = await runtime.GetAgentAsync(agentId);

        agent.Config!.Name.Should().Be("Code Agent");
        store.SaveCount.Should().Be(0);
        (await store.LoadAsync(agentId)).Should().BeNull();
        typeof(AgentConfig).GetProperty("AgentId").Should().BeNull();
        typeof(AgentConfig).GetProperty("AgentStore").Should().BeNull();
    }

    [Fact]
    public async Task BuildAsync_WithAgentId_DefaultsNameToAgentId()
    {
        var agentId = $"identity-{Guid.NewGuid():N}";

        await using var runtime = await CreateRuntime(agentId).BuildAsync();
        var agent = await runtime.GetAgentAsync(agentId);

        agent.AgentId.Should().Be(agentId);
        agent.Name.Should().Be(agentId);
        agent.Config!.Name.Should().Be(agentId);
    }

    [Fact]
    public async Task BuildAsync_WithAgentId_DoesNotOverwriteExplicitName()
    {
        var agentId = $"identity-name-{Guid.NewGuid():N}";

        await using var runtime = await CreateRuntime(agentId, CreateConfig("Display Name")).BuildAsync();
        var agent = await runtime.GetAgentAsync(agentId);

        agent.AgentId.Should().Be(agentId);
        agent.Name.Should().Be("Display Name");
        agent.Config!.Name.Should().Be("Display Name");
    }

    [Fact]
    public async Task BuildAsync_StoredAgent_IsLoadedFromTheStoreWhenItRuns()
    {
        var store = new RecordingAgentStore();
        var agentId = $"load-{Guid.NewGuid():N}";

        await store.SaveAsync(new StoredAgent
        {
            Id = agentId,
            Config = CreateConfig("Stored Agent")
        });
        store.SaveCount = 0;

        await using var runtime = await new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .WithAgentStore(store)
            .BuildAsync();
        var agent = await runtime.GetAgentAsync(agentId);

        agent.Config!.Name.Should().Be("Stored Agent");
        agent.Config.SystemInstructions.Text.Should().Be("Stored instructions");
        store.SaveCount.Should().Be(0);
    }

    [Fact]
    public async Task BuildAsync_CodeAgentId_IsReservedAgainstTheStore()
    {
        var store = new InMemoryAgentStore();
        var agentId = $"override-{Guid.NewGuid():N}";

        await store.SaveAsync(new StoredAgent
        {
            Id = agentId,
            Config = CreateConfig("Stored Agent")
        });

        await using var runtime = await CreateRuntime(agentId, CreateConfig("Code Override"))
            .WithAgentStore(store)
            .BuildAsync();
        var agent = await runtime.GetAgentAsync(agentId);

        // The code definition owns the id; the stored definition of the same id is neither merged nor run.
        agent.Config!.Name.Should().Be("Code Override");
        agent.Config.SystemInstructions.Text.Should().Be("Stored instructions");
        var update = () => runtime.Agents.UpdateAsync(agentId, CreateConfig("Edited"));
        await update.Should().ThrowAsync<AgentDefinitionReadOnlyException>();
    }

    [Fact]
    public async Task BuildAsync_WithStoragePath_StoresOnlyWhatTheApplicationCreates()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hpd-agent-store-{Guid.NewGuid():N}");
        var agentId = $"json-{Guid.NewGuid():N}";

        try
        {
            await using (var runtime = await new AgentRuntimeBuilder()
                .WithProviderRegistry(new TestProviderRegistry(new FakeChatClient()))
                .WithEventComposition(TestEventApplication.Composition)
                .WithAgentStore(path)
                .BuildAsync())
            {
                await runtime.Agents.CreateAsync(agentId, CreateConfig("Json Stored Agent"));
            }

            await using var loaded = await new AgentRuntimeBuilder()
                .WithProviderRegistry(new TestProviderRegistry(new FakeChatClient()))
                .WithEventComposition(TestEventApplication.Composition)
                .WithAgentStore(path)
                .BuildAsync();

            (await loaded.GetAgentAsync(agentId)).Config!.Name.Should().Be("Json Stored Agent");
            Directory.EnumerateFiles(path, "agent_*.json").Should().ContainSingle();
        }
        finally
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task BuildAsync_WithStoragePath_DoesNotCreateTheCodeAgent()
    {
        var path = Path.Combine(Path.GetTempPath(), $"hpd-agent-store-{Guid.NewGuid():N}");
        var agentId = $"json-no-save-{Guid.NewGuid():N}";

        try
        {
            await using var runtime = await CreateRuntime(agentId, CreateConfig("Json Transient Agent"))
                .WithAgentStore(path)
                .BuildAsync();
            await runtime.GetAgentAsync(agentId);

            File.Exists(Path.Combine(path, agentId, "agent.json")).Should().BeFalse();
            (Directory.Exists(path) ? Directory.EnumerateFiles(path, "agent_*.json") : []).Should().BeEmpty();
        }
        finally
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public void AddAgent_Throws_WhenAgentIdIsNullOrWhitespace()
    {
        var builder = new AgentRuntimeBuilder();

        var nullAct = () => builder.AddAgent(null!, CreateConfig());
        var emptyAct = () => builder.AddAgent(" ", CreateConfig());

        nullAct.Should().Throw<ArgumentException>();
        emptyAct.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void WithAgentStore_Throws_WhenStoreIsNull()
    {
        var builder = new AgentRuntimeBuilder();

        var plainAct = () => builder.WithAgentStore((IAgentStore)null!);

        plainAct.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void WithAgentStore_Throws_WhenStoragePathIsNullOrWhitespace()
    {
        var builder = new AgentRuntimeBuilder();

        var nullAct = () => builder.WithAgentStore((string)null!);
        var emptyAct = () => builder.WithAgentStore(" ");

        nullAct.Should().Throw<ArgumentException>();
        emptyAct.Should().Throw<ArgumentException>();
    }

    private static AgentRuntimeBuilder CreateRuntime(string agentId, AgentConfig? config = null)
        => new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(agentId, config ?? CreateConfig());

    private static AgentConfig CreateConfig(string name = "HPD-Agent")
        => new()
        {
            Name = name,
            SystemInstructions = name == "HPD-Agent"
                ? "You are a helpful assistant."
                : "Stored instructions",
            Clients = new ClientsSettings { Chat = new ChatClientSettings {
                Provider = TestAgentFactory.TestSelection(),
                ModelName = "test-model"
            } }
        };

    private sealed class RecordingAgentStore : IAgentStore
    {
        private readonly InMemoryAgentStore _inner = new();

        public int SaveCount { get; set; }

        public Task<StoredAgent?> LoadAsync(string agentId, CancellationToken ct = default)
            => _inner.LoadAsync(agentId, ct);

        public async Task SaveAsync(StoredAgent agent, CancellationToken ct = default)
        {
            SaveCount++;
            await _inner.SaveAsync(agent, ct);
        }

        public async Task<bool> CreateAsync(StoredAgent agent, CancellationToken ct = default)
        {
            SaveCount++;
            return await _inner.CreateAsync(agent, ct);
        }

        public Task<bool> SaveIfUnchangedAsync(
            StoredAgent agent,
            StoredAgent expected,
            CancellationToken ct = default) =>
            _inner.SaveIfUnchangedAsync(agent, expected, ct);

        public Task DeleteAsync(string agentId, CancellationToken ct = default)
            => _inner.DeleteAsync(agentId, ct);

        public Task<List<string>> ListIdsAsync(CancellationToken ct = default)
            => _inner.ListIdsAsync(ct);
    }
}
