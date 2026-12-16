using Xunit;
using HPD.Agent;
using HPD.Agent.Serialization;

using HPD.Agent.Tests.Infrastructure;

namespace HPD.Agent.Tests.Session;

/// <summary>
/// Tests for the AgentRuntimeBuilder session store methods.
/// Verifies correct configuration of SessionStore and SessionStoreOptions.
/// </summary>
public class SessionBuilderExtensionTests : AgentTestBase
{
    //──────────────────────────────────────────────────────────────────
    // WithSessionStore(ISessionStore) - Manual Save Mode
    //──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task WithSessionStore_StoreOnly_SetsAutoSave()
    {
        // Arrange
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);

        // Act
        await using var runtime = await Runtime().WithSessionStore(store).BuildAsync();

        // Assert
        Assert.Same(store, runtime.SessionStore);
        Assert.NotNull(runtime.SessionStoreOptions);
        Assert.True(runtime.SessionStoreOptions.PersistAfterTurn);
    }

    //──────────────────────────────────────────────────────────────────
    // WithSessionStore(ISessionStore, bool persistAfterTurn)
    //──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task WithSessionStore_WithPersistAfterTurnTrue_SetsPersistAfterTurn()
    {
        // Arrange
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);

        // Act
        await using var runtime = await Runtime().WithSessionStore(store, persistAfterTurn: true).BuildAsync();

        // Assert
        Assert.Same(store, runtime.SessionStore);
        Assert.True(runtime.SessionStoreOptions.PersistAfterTurn);
    }

    [Fact]
    public async Task WithSessionStore_WithPersistAfterTurnFalse_SetsManualSave()
    {
        // Arrange
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);

        // Act
        await using var runtime = await Runtime().WithSessionStore(store, persistAfterTurn: false).BuildAsync();

        // Assert
        Assert.Same(store, runtime.SessionStore);
        Assert.False(runtime.SessionStoreOptions.PersistAfterTurn);
    }

    //──────────────────────────────────────────────────────────────────
    // WithSessionStore(ISessionStore, Action<SessionStoreOptions>)
    //──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task WithSessionStore_WithConfigureAction_AllowsFullConfiguration()
    {
        // Arrange
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);

        // Act
        await using var runtime = await Runtime().WithSessionStore(store, options =>
        {
            options.PersistAfterTurn = true;
        }).BuildAsync();

        // Assert
        var opts = runtime.SessionStoreOptions;
        Assert.NotNull(opts);
        Assert.True(opts.PersistAfterTurn);
    }

    //──────────────────────────────────────────────────────────────────
    // WithSessionStore(FileSessionStore, bool persistAfterTurn)
    //──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task WithSessionStore_WithPath_CreatesFileSessionStore()
    {
        // Arrange
        var tempPath = Path.Combine(Path.GetTempPath(), $"session-test-{Guid.NewGuid()}");

        try
        {
            // Act
            await using var runtime = await Runtime().WithSessionStore(
                new FileSessionStore(tempPath, HPD.Agent.Tests.TestEventApplication.Codec),
                persistAfterTurn: true).BuildAsync();

            // Assert
            Assert.NotNull(runtime.SessionStore);
            Assert.IsType<FileSessionStore>(runtime.SessionStore);
            Assert.True(runtime.SessionStoreOptions.PersistAfterTurn);
        }
        finally
        {
            // Cleanup
            if (Directory.Exists(tempPath))
                Directory.Delete(tempPath, recursive: true);
        }
    }

    [Fact]
    public async Task WithSessionStore_WithPathDefaultPersistAfterTurn_SetsAutoSave()
    {
        // Arrange
        var tempPath = Path.Combine(Path.GetTempPath(), $"session-test-{Guid.NewGuid()}");

        try
        {
            // Act
            await using var runtime = await Runtime().WithSessionStore(
                new FileSessionStore(tempPath, HPD.Agent.Tests.TestEventApplication.Codec)).BuildAsync();

            // Assert
            Assert.True(runtime.SessionStoreOptions.PersistAfterTurn);
        }
        finally
        {
            // Cleanup
            if (Directory.Exists(tempPath))
                Directory.Delete(tempPath, recursive: true);
        }
    }

    [Fact]
    public void WithInMemorySessionStore_DefersConstructionUntilCompositionResolution()
    {
        var builder = new AgentRuntimeBuilder().WithInMemorySessionStore();

        Assert.NotNull(builder._sessionStoreFactory);
        Assert.IsType<InMemorySessionStore>(builder._sessionStoreFactory!(CoreAgentEventComposition.Instance));
    }

    [Fact]
    public void WithFileSessionStore_SelectsDeferredRestartDurableContentDefault()
    {
        var path = Path.Combine(Path.GetTempPath(), $"session-test-{Guid.NewGuid()}");
        var builder = new AgentRuntimeBuilder().WithFileSessionStore(path);

        Assert.NotNull(builder._sessionStoreFactory);
        Assert.NotNull(builder._implicitContentStoreFactory);
        Assert.Equal(
            ContentStorePersistenceCapability.RestartDurable,
            builder._implicitContentStoreFactory!().PersistenceCapability);
    }

    [Fact]
    public void SessionStoreFactory_RejectsExplicitStoreInEitherOrder()
    {
        var store = new InMemorySessionStore(TestEventApplication.Codec);

        Assert.Throws<InvalidOperationException>(() =>
            new AgentRuntimeBuilder().WithInMemorySessionStore().WithSessionStore(store));
        Assert.Throws<InvalidOperationException>(() =>
            new AgentRuntimeBuilder().WithSessionStore(store).WithInMemorySessionStore());
    }

    [Fact]
    public async Task Builder_AppliesDurabilityPolicyBeforeCreatingSessionStore()
    {
        var builder = Runtime()
            .WithEventDurability<StateSnapshotEvent>(AgentEventDurability.Durable)
            .WithInMemorySessionStore()
            .AddAgent("default", DefaultConfig());

        await using var agent = await builder.BuildAsync();

        Assert.Same(agent.EventComposition.Codec, agent.SessionStore.EventCodec);
        Assert.True(agent.EventComposition.Codec.TryGetByType(
            typeof(StateSnapshotEvent), out var descriptor));
        Assert.Equal(AgentEventDurability.Durable, descriptor.Durability);
    }

    [Fact]
    public async Task Builder_RejectsExplicitStoreWithDifferentEffectiveCodec()
    {
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        var builder = Runtime()
            .WithEventDurability<StateSnapshotEvent>(AgentEventDurability.Durable)
            .WithSessionStore(store)
            .AddAgent("default", DefaultConfig());

        await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());
    }

    [Fact]
    public async Task BuildFailure_DisposesBuilderOwnedContentStore()
    {
        var contentStore = new TrackingContentStore();
        var builder = Runtime()
            .WithMiddleware(new FailingStartMiddleware())
            .AddAgent("default", DefaultConfig());
        builder._implicitContentStoreFactory = () => contentStore;

        await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());

        Assert.True(contentStore.Disposed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => builder.BuildAsync());
    }

    private static AgentRuntimeBuilder Runtime() => new AgentRuntimeBuilder()
        .WithProviderRegistry(new TestProviderRegistry(new FakeChatClient()))
        .WithEventComposition(TestEventApplication.Composition);

    private sealed class FailingStartMiddleware : HPD.Agent.Middleware.IAgentMiddleware
    {
        public Task BeforeStartAsync(HPD.Agent.Middleware.BeforeStartContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("start failed");
    }

    private sealed class TrackingContentStore : InMemoryContentStore, IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    //──────────────────────────────────────────────────────────────────
    // SESSION STORE OPTIONS DEFAULTS
    //──────────────────────────────────────────────────────────────────

    [Fact]
    public void SessionStoreOptions_DefaultValues_AreCorrect()
    {
        // Arrange & Act
        var options = new SessionStoreOptions();

        // Assert
        Assert.False(options.PersistAfterTurn);
    }

    //──────────────────────────────────────────────────────────────────
    // NULL ARGUMENT CHECKS
    //──────────────────────────────────────────────────────────────────

    [Fact]
    public void WithSessionStore_NullConfigure_Throws()
    {
        // Arrange
        var builder = new AgentRuntimeBuilder();
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => builder.WithSessionStore(store, (Action<SessionStoreOptions>)null!));
    }

    [Fact]
    public void WithSessionStore_NullStore_Throws()
    {
        // Arrange
        var builder = new AgentRuntimeBuilder();

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => builder.WithSessionStore((ISessionStore)null!));
    }

    //──────────────────────────────────────────────────────────────────
    // FLUENT API CHAINING
    //──────────────────────────────────────────────────────────────────

    [Fact]
    public void WithSessionStore_ReturnsBuilder_ForChaining()
    {
        // Arrange
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var builder = new AgentRuntimeBuilder();

        // Act
        var result = builder.WithSessionStore(store);

        // Assert
        Assert.Same(builder, result);
    }

    [Fact]
    public async Task WithSessionStore_CanChainMultipleCalls()
    {
        // Arrange
        var builder = Runtime();
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        var definition = new AgentConfig();

        // Act - Chain multiple builder methods
        var configured = definition
            .WithName("TestAgent")
            .WithMaxFunctionCallTurns(50);
        var result = builder
            .WithSessionStore(store, persistAfterTurn: true)
            .AddAgent("TestAgent", configured);

        // Assert
        Assert.Same(builder, result);
        Assert.Equal("TestAgent", configured.Name);
        Assert.Equal(50, configured.MaxAgenticIterations);
        Assert.NotEqual("TestAgent", definition.Name);
        await using var runtime = await builder.BuildAsync();
        Assert.Same(store, runtime.SessionStore);
    }
}
