using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.AspNetCore.Tests.TestInfrastructure;

/// <summary>
/// A generated-style provider composition whose "test" provider serves one chat client. Agents the
/// runtime builds (subagents, other definitions) resolve their model through it, as production
/// agents do through a real composition.
/// </summary>
internal static class TestChatProviderComposition
{
    internal static ProviderComposition Create(IChatClient client) => ProviderComposition.Create([
        new ProviderManifestFragment(
            [new Descriptor()],
            [new ProviderRuntimeFactoryRegistration("test", ["local"], [ProviderClientFamily.Chat],
                () => new TestChatClientProvider(client))],
            [],
            [])
    ]);

    /// <summary>A chat client selection for the composition's "test" provider.</summary>
    internal static ChatClientConfig Chat() => new()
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
                    Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
                    {
                        [ProviderClientFamily.Chat] = Family
                    },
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
