using Microsoft.Extensions.AI;
using HPD.Agent.Providers;
using HPD.Agent;
using HPD.Agent.Middleware;

namespace HPD.Agent.Tests.Infrastructure;

/// <summary>
/// Factory for creating agent runtimes in tests with minimal setup: one default agent built from the test definition,
/// with a test-friendly provider registry.
/// </summary>
public static class TestAgentFactory
{
    /// <summary>
    /// Creates an agent with minimal configuration for testing.
    /// </summary>
    /// <param name="config">Optional agent configuration (uses defaults if not provided)</param>
    /// <param name="chatClient">Optional chat client (uses FakeChatClient if not provided)</param>
    /// <param name="circuitBreakerThreshold">Circuit breaker threshold (null = disabled, default = 5)</param>
    /// <param name="tools">Optional tools to register</param>
    /// <returns>Configured Agent instance ready for testing</returns>
    internal static AgentRuntime Create(
        AgentConfig? config = null,
        IChatClient? chatClient = null,
        int? circuitBreakerThreshold = 5,
        params AIFunction[] tools)
        => CreateCore(config, chatClient, middlewares: null, circuitBreakerThreshold, sessionStore: null, tools);

    internal static AgentRuntime CreateWithSessionStore(
        AgentConfig? config,
        ISessionStore sessionStore,
        IChatClient? chatClient = null,
        int? circuitBreakerThreshold = 5,
        params AIFunction[] tools)
        => CreateCore(config, chatClient, middlewares: null, circuitBreakerThreshold, sessionStore, tools);

    internal static AgentRuntime CreateWithMiddlewares(
        AgentConfig? config = null,
        IChatClient? chatClient = null,
        IEnumerable<IAgentMiddleware>? middlewares = null,
        int? circuitBreakerThreshold = 5,
        params AIFunction[] tools)
        => CreateCore(config, chatClient, middlewares, circuitBreakerThreshold, sessionStore: null, tools);

    internal static AgentRuntime CreateWithMiddlewaresAndSessionStore(
        AgentConfig? config,
        ISessionStore sessionStore,
        IChatClient? chatClient = null,
        IEnumerable<IAgentMiddleware>? middlewares = null,
        int? circuitBreakerThreshold = 5,
        params AIFunction[] tools)
        => CreateCore(config, chatClient, middlewares, circuitBreakerThreshold, sessionStore, tools);

    /// <summary>
    /// The test definition: <paramref name="config"/> (or the default test configuration) with
    /// <paramref name="chatClient"/> as its borrowed chat client. Use it where an <see cref="AgentConfig"/> is
    /// registered elsewhere, such as a multi-agent workflow node.
    /// </summary>
    internal static AgentConfig CreateDefinition(AgentConfig? config = null, IChatClient? chatClient = null)
    {
        config ??= CreateDefaultConfig();
        config.Clients.Chat ??= new ChatClientConfig();
        config.Clients.Chat.Override = ClientOverride<IChatClient>.Borrow(
            chatClient ?? new FakeChatClient(), "test", "local", "test.chat");
        return config;
    }

    private static AgentRuntime CreateCore(
        AgentConfig? config,
        IChatClient? chatClient,
        IEnumerable<IAgentMiddleware>? middlewares,
        int? circuitBreakerThreshold,
        ISessionStore? sessionStore,
        params AIFunction[] tools)
    {
        // Use defaults if not provided
        config ??= CreateDefaultConfig();
        chatClient ??= new FakeChatClient();
        config.Clients.Chat ??= new ChatClientConfig();
        config.Clients.Chat.Override = ClientOverride<IChatClient>.Borrow(chatClient, "test", "local", "test.chat");

        var configuredTools = config.Functions;
        for (var index = 0; index < configuredTools.Count; index++)
            configuredTools[index] = (AIFunction)NormalizeTool(configuredTools[index]);
        foreach (var tool in tools)
            configuredTools.Add((AIFunction)NormalizeTool(tool));

        // Standard iteration middleware for loop protection, which tests rely on to prevent infinite loops.
        if (circuitBreakerThreshold.HasValue && circuitBreakerThreshold.Value > 0)
            config.WithCircuitBreaker(circuitBreakerThreshold.Value);
        config.WithErrorTracking(maxConsecutiveErrors: 3);

        // A runtime with a test provider registry that knows about our chat client.
        var builder = new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(chatClient))
            .WithEventComposition(HPD.Agent.Tests.TestEventApplication.Composition);
        if (sessionStore is not null)
            builder.WithSessionStore(sessionStore, persistAfterTurn: false);
        if (middlewares is not null)
        {
            foreach (var middleware in middlewares)
                builder.WithMiddleware(middleware);
        }

        return builder
            .AddAgent(config.Name, config)
            .BuildAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    private static Microsoft.Extensions.AI.AITool NormalizeTool(Microsoft.Extensions.AI.AITool tool) =>
        tool switch
        {
            HPDAIFunctionFactory.HPDAIFunction => tool,
            Microsoft.Extensions.AI.AIFunction function =>
                HPDAIFunctionFactory.Import(function, explicitlyUngoverned: true),
            _ => tool
        };

    /// <summary>
    /// Creates a default test configuration.
    /// </summary>
    private static AgentConfig CreateDefaultConfig()
    {
        return new AgentConfig
        {
            Name = "TestAgent",
            MaxAgenticIterations = 50,
            SystemInstructions = "You are a helpful test agent.",
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference
                    {
                        Key = "test",
                        Backend = "local",
                        Authentication = new AnonymousProviderAuthentication()
                    },
                    ModelName = "test-model"
                }
            },
            AgenticLoop = new AgenticLoopConfig
            {
                MaxTurnDuration = TimeSpan.FromMinutes(1)
            },
            ErrorHandling = new ErrorHandlingConfig
            {
                NormalizeErrors = true
            }
        };
    }
}

/// <summary>
/// Test implementation of IProviderRegistry that returns a test provider.
/// </summary>
internal class TestProviderRegistry : IProviderRegistry
{
    private readonly IChatClient? _chatClient;

    public TestProviderRegistry(IChatClient? chatClient = null)
    {
        _chatClient = chatClient;
    }

    public IProvider? GetProvider(string providerKey)
    {
        if (providerKey == "test")
        {
            return new TestChatClientProvider(_chatClient ?? new FakeChatClient());
        }
        return null;
    }

    public IReadOnlyCollection<string> GetRegisteredProviders()
    {
        return new[] { "test" };
    }

    public TProvider? GetProvider<TProvider>(string providerKey)
        where TProvider : class
    {
        return GetProvider(providerKey) as TProvider;
    }

    public void Register(IProvider provider)
    {
        // No-op for tests
    }

    public bool IsRegistered(string providerKey)
    {
        return providerKey == "test";
    }

    public void Clear()
    {
        // No-op for tests
    }
}

/// <summary>
/// Test implementation of the uniform Chat factory that returns the provided chat client.
/// </summary>
internal class TestChatClientProvider : IProvider, IProviderClientFactory<IChatClient>
{
    private readonly IChatClient _chatClient;

    public TestChatClientProvider(IChatClient chatClient)
    {
        _chatClient = chatClient;
    }

    public string ProviderKey => "test";
    public string DisplayName => "Test Provider";

    public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
        ProviderClientCredentialBinding.ConstructionTime;

    public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
        {
            Client = _chatClient,
            Owner = ProviderClientConstructionUtilities.Own()
        });

    public HPD.Agent.ErrorHandling.IProviderErrorHandler CreateErrorHandler()
    {
        return new TestErrorHandler();
    }

    public ProviderMetadata GetMetadata()
    {
        return new ProviderMetadata
        {
            ProviderKey = "test",
            DisplayName = "Test Provider",
            Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
            {
                [ProviderClientFamily.Chat] = new()
                {
                    Family = ProviderClientFamily.Chat,
                    Capabilities = new Dictionary<string, object?>
                    {
                        ["SupportsStreaming"] = true,
                        ["SupportsFunctionCalling"] = true
                    }
                }
            }
        };
    }

    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
        ProviderValidationResult.Success();
}

/// <summary>
/// Test error handler that does nothing.
/// </summary>
internal class TestErrorHandler : HPD.Agent.ErrorHandling.IProviderErrorHandler
{
    public HPD.Agent.ErrorHandling.ProviderErrorDetails? ParseError(Exception exception)
    {
        return null; // No special error parsing for tests
    }

    public TimeSpan? GetRetryDelay(
        HPD.Agent.ErrorHandling.ProviderErrorDetails details,
        int attempt,
        TimeSpan initialDelay,
        double multiplier,
        TimeSpan maxDelay)
    {
        return null; // No retries in tests by default
    }

    public bool RequiresSpecialHandling(HPD.Agent.ErrorHandling.ProviderErrorDetails details)
    {
        return false; // No special handling needed for tests
    }
}
