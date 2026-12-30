using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Shared;

/// <summary>A provider whose every chat client is the shared scripted client.</summary>
internal static class ScriptedProvider
{
    internal const string Key = "scripted";

    internal static ProviderComposition Composition(IChatClient client) =>
        ProviderComposition.Create([
            new ProviderManifestFragment(
                [new Descriptor()],
                [new ProviderRuntimeFactoryRegistration(Key, ["local"], [ProviderClientFamily.Chat],
                    () => new Factory(client))],
                [],
                [])
        ]);

    private sealed class Factory(IChatClient client) : IProvider, IProviderClientFactory<IChatClient>
    {
        public string ProviderKey => Key;
        public string DisplayName => "Scripted";

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
            ProviderClientCredentialBinding.ConstructionTime;

        public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
            {
                Client = client,
                Owner = ProviderClientConstructionUtilities.Own()
            });

        public IProviderErrorHandler CreateErrorHandler() => new GenericErrorHandler();

        public ProviderMetadata GetMetadata() => new()
        {
            ProviderKey = Key,
            DisplayName = DisplayName,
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

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
            ProviderValidationResult.Success();
    }

    private sealed class Descriptor : IProviderDescriptor
    {
        private static readonly ProviderFamilyDescriptor Family = new() { Family = ProviderClientFamily.Chat };
        public string ProviderKey => Key;
        public string DisplayName => "Scripted";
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
                            Kind = ProviderAuthenticationKind.ApiKey,
                            IsDefault = true,
                            DefaultSecretKey = "scripted:ApiKey",
                            SupportedFamilies = new HashSet<ProviderClientFamily> { ProviderClientFamily.Chat }
                        }
                    ]
                }
            };
        public IReadOnlyList<string> Aliases => [];
    }
}
