using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.TUI.Tests.Infrastructure;

/// <summary>A provider composition whose "test" provider serves one chat client (copied from the hosting tests).</summary>
internal static class TestProviders
{
    internal static ProviderComposition Create(IChatClient client) => ProviderComposition.Create([
        new ProviderManifestFragment(
            [new Descriptor()],
            [new ProviderRuntimeFactoryRegistration("test", ["local"], [ProviderClientFamily.Chat],
                () => new ChatProvider(client))],
            [],
            [])
    ]);

    internal static ChatClientSettings Chat() => new()
    {
        Provider = new ProviderReference { Key = "test" },
        ModelName = "test-model"
    };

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
                ["local"] = new()
                {
                    BackendKey = "local",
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

    private sealed class ChatProvider(IChatClient client) : IProvider, IProviderClientFactory<IChatClient>
    {
        public string ProviderKey => "test";
        public string DisplayName => "Test Provider";

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor)
            => ProviderClientCredentialBinding.RequestTime;

        public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(
            ProviderClientConstructionContext context,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
            {
                Client = client,
                Owner = ProviderClientConstructionUtilities.Own()
            });

        public HPD.Agent.ErrorHandling.IProviderErrorHandler CreateErrorHandler() => new ErrorHandler();

        public ProviderMetadata GetMetadata() => new()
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

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
            => ProviderValidationResult.Success();
    }

    private sealed class ErrorHandler : HPD.Agent.ErrorHandling.IProviderErrorHandler
    {
        public HPD.Agent.ErrorHandling.ProviderErrorDetails? ParseError(Exception exception) => null;

        public TimeSpan? GetRetryDelay(
            HPD.Agent.ErrorHandling.ProviderErrorDetails details,
            int attempt,
            TimeSpan initialDelay,
            double multiplier,
            TimeSpan maxDelay) => null;

        public bool RequiresSpecialHandling(HPD.Agent.ErrorHandling.ProviderErrorDetails details) => false;
    }
}
