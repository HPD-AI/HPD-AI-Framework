using Microsoft.Extensions.AI;
using HPD.Agent.Providers;
using HPD.Agent;
using HPD.Agent.Hosting.Tests;

namespace HPD.Agent.Hosting.Tests.Infrastructure;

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
    {
        // Use defaults if not provided
        config ??= CreateDefaultConfig();
        chatClient ??= new FakeChatClient();

        if (tools.Length > 0)
            config = config with { Functions = config.Functions.AddRange(tools) };

        // Standard iteration middleware for loop protection, which tests rely on to prevent infinite loops.
        if (circuitBreakerThreshold.HasValue && circuitBreakerThreshold.Value > 0)
            config = config.WithCircuitBreaker(circuitBreakerThreshold.Value);
        config = config.WithErrorTracking(maxConsecutiveErrors: 3);

        return new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(chatClient))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent(config.Name, config)
            .BuildAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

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
            Clients = new AgentClientsConfig { Chat = new ChatClientConfig {
                Provider = TestSelection(),
                ModelName = "test-model"
            } },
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

    internal static ProviderReference TestSelection() => new()
    {
        Key = "test",
        Backend = "platform",
        Authentication = new AnonymousProviderAuthentication()
    };
}

/// <summary>
/// A provider registry over a composition with the "test" provider (backend "platform", anonymous authentication),
/// whose chat client is the one supplied, so definitions that select it are part of the runtime's composition.
/// </summary>
internal sealed class TestProviderRegistry : ProviderRegistry
{
    public TestProviderRegistry(IChatClient? chatClient = null)
        : this(new[] { chatClient ?? new FakeChatClient() })
    {
    }

    private TestProviderRegistry(IChatClient[] chatClient)
        : base(ProviderComposition.Create([
            new ProviderManifestFragment(
                [new Descriptor()],
                [new ProviderRuntimeFactoryRegistration("test", ["platform"], [ProviderClientFamily.Chat],
                    () => new TestChatClientProvider(chatClient[0]))],
                [],
                [])
        ]))
    {
        Register(new TestChatClientProvider(chatClient[0]));
    }

    private sealed class Descriptor : IProviderDescriptor
    {
        private static readonly ProviderFamilyDescriptor Family = new() { Family = ProviderClientFamily.Chat };
        public string ProviderKey => "test";
        public string DisplayName => "Test";
        public Uri? DocumentationUri => null;
        public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families { get; } =
            new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor> { [ProviderClientFamily.Chat] = Family };
        public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
            new Dictionary<string, ProviderBackendDescriptor>
            {
                ["platform"] = new()
                {
                    BackendKey = "platform",
                    IsDefault = true,
                    Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor> { [ProviderClientFamily.Chat] = Family },
                    Authentication =
                    [
                        new ProviderAuthenticationDescriptor
                        {
                            Kind = ProviderAuthenticationKind.Anonymous,
                            IsDefault = true,
                            SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.Chat }
                        }
                    ]
                }
            };
        public IReadOnlyList<string> Aliases => [];
    }
}

/// <summary>
/// Test implementation of the uniform asynchronous chat factory contract.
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

    public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) => ProviderClientCredentialBinding.RequestTime;
    public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(ProviderClientConstructionContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new ProviderClientConstruction<IChatClient> { Client = _chatClient, Owner = ProviderClientConstructionUtilities.Own() });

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

    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
    {
        return ProviderValidationResult.Success();
    }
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
