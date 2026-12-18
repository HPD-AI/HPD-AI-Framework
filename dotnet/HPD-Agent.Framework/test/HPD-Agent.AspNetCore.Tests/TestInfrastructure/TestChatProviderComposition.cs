using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.AspNetCore.Tests.TestInfrastructure;

/// <summary>
/// A generated-style provider composition whose "test" provider serves one chat client. Agents the
/// runtime builds (subagents, other definitions) resolve their model through it, as production
/// agents do through a real composition. Its "keyed" provider serves the same client but authenticates
/// with an API key, and records every endpoint a client was built for.
/// </summary>
internal static class TestChatProviderComposition
{
    /// <summary>The endpoints "keyed" clients were built for; null for the provider's default.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentQueue<Uri?> KeyedEndpoints = new();

    internal static ProviderComposition Create(IChatClient client) => ProviderComposition.Create([
        new ProviderManifestFragment(
            [new Descriptor("test", "Test", ProviderAuthenticationKind.Anonymous), new Descriptor("keyed", "Keyed", ProviderAuthenticationKind.ApiKey)],
            [
                new ProviderRuntimeFactoryRegistration("test", ["local"], [ProviderClientFamily.Chat],
                    () => new TestChatClientProvider(client)),
                new ProviderRuntimeFactoryRegistration("keyed", ["local"], [ProviderClientFamily.Chat],
                    () => new KeyedChatClientProvider(client))
            ],
            [],
            [])
    ]);

    /// <summary>A chat client selection for the composition's "test" provider.</summary>
    internal static ChatClientSettings Chat() => new()
    {
        Provider = new ProviderReference { Key = "test" },
        ModelName = "test-model"
    };

    private sealed class Descriptor(string providerKey, string displayName, ProviderAuthenticationKind authentication) : IProviderDescriptor
    {
        private static readonly ProviderFamilyDescriptor Family = new() { Family = ProviderClientFamily.Chat };
        public string ProviderKey => providerKey;
        public string DisplayName => displayName;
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
                    Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
                    {
                        [ProviderClientFamily.Chat] = Family
                    },
                    Authentication =
                    [
                        new ProviderAuthenticationDescriptor
                        {
                            Kind = authentication,
                            IsDefault = true,
                            DefaultSecretKey = authentication == ProviderAuthenticationKind.ApiKey ? $"{providerKey}:ApiKey" : null,
                            SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.Chat }
                        }
                    ]
                }
            };
        public IReadOnlyList<string> Aliases => [];
    }

    // The "test" provider's client, built for "keyed" selections and recording where each would send requests.
    private sealed class KeyedChatClientProvider(IChatClient client) : TestChatClientProvider(client), IProviderClientFactory<IChatClient>
    {
        ValueTask<ProviderClientConstruction<IChatClient>> IProviderClientFactory<IChatClient>.CreateAsync(
            ProviderClientConstructionContext context,
            CancellationToken cancellationToken)
        {
            KeyedEndpoints.Enqueue(context.EffectiveConfig.Endpoint);
            return CreateAsync(context, cancellationToken);
        }
    }
}
