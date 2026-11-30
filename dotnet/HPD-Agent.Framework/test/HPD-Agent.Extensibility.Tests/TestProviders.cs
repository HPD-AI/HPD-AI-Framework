using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Extensibility.Tests;

internal static class TestProviders
{
    // A composition as a provider package generates it, serving one chat client as the provider "test".
    public static ProviderComposition Serving(IChatClient client) => ProviderComposition.Create(
    [
        new ProviderManifestFragment(
            [new Descriptor()],
            [new ProviderRuntimeFactoryRegistration(
                "test", ["local"], [ProviderClientFamily.Chat], () => new Provider(client))],
            [],
            [])
    ]);

    private sealed class Descriptor : IProviderDescriptor
    {
        private static readonly Dictionary<ProviderClientFamily, ProviderFamilyDescriptor> Chat =
            new() { [ProviderClientFamily.Chat] = new() { Family = ProviderClientFamily.Chat } };

        public string ProviderKey => "test";

        public string DisplayName => "Test";

        public Uri? DocumentationUri => null;

        public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families => Chat;

        public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends { get; } =
            new Dictionary<string, ProviderBackendDescriptor>
            {
                ["local"] = new()
                {
                    BackendKey = "local",
                    IsDefault = true,
                    Families = Chat,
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

    private sealed class Provider(IChatClient client) : IProvider, IProviderClientFactory<IChatClient>
    {
        public string ProviderKey => "test";

        public string DisplayName => "Test";

        public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor) =>
            ProviderClientCredentialBinding.RequestTime;

        public ValueTask<ProviderClientConstruction<IChatClient>> CreateAsync(
            ProviderClientConstructionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ProviderClientConstruction<IChatClient>
                { Client = client, Owner = ProviderClientConstructionUtilities.Own() });

        public IProviderErrorHandler CreateErrorHandler() => new GenericErrorHandler();

        public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config) =>
            ProviderValidationResult.Success();

        public ProviderMetadata GetMetadata() => new()
        {
            ProviderKey = ProviderKey,
            DisplayName = DisplayName,
            Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
            {
                [ProviderClientFamily.Chat] = new() { Family = ProviderClientFamily.Chat }
            }
        };
    }
}
