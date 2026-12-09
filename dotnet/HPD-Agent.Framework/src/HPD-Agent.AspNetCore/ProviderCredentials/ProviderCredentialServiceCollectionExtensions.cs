using HPD.Agent.Providers;
using HPD.Agent.Secrets;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.ProviderCredentials;

/// <summary>Registers the durable provider credential store.</summary>
public static class ProviderCredentialServiceCollectionExtensions
{
    /// <summary>Stable identity of the store's OAuth registration, the <c>storeKey</c> an OAuth reference may name.</summary>
    public const string StoreIdentity = "provider-credentials";

    /// <summary>
    /// Keeps saved API keys, OAuth authorizations and sign-ins in progress in one encrypted store beneath
    /// <paramref name="directory"/>. Saved keys join every hosted runtime's secret chain after environment variables
    /// and before application configuration; the store is the default OAuth authorization store. It also keeps
    /// connection names and the default credential per provider backend, which every hosted runtime uses when an
    /// agent names a provider without naming a key or account.
    /// Encryption uses the host's ASP.NET Data Protection key ring: persist that ring (for example with
    /// <c>PersistKeysToFileSystem</c>) wherever the default location does not survive restarts.
    /// </summary>
    public static IServiceCollection AddProviderCredentialStore(this IServiceCollection services, string directory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        services.AddDataProtection();
        services.AddSingleton(sp => new ProviderCredentialStore(
            directory,
            sp.GetRequiredService<IDataProtectionProvider>(),
            sp.GetService<TimeProvider>()));
        services.AddSingleton(sp => new ProviderCredentialProtector(sp.GetRequiredService<IDataProtectionProvider>()));
        services.AddSingleton<ISecretStore>(sp => sp.GetRequiredService<ProviderCredentialStore>());
        services.AddSingleton<IProviderAuthorizationTransactionStore>(sp => sp.GetRequiredService<ProviderCredentialStore>());
        services.AddSingleton<IProviderConnectionCatalog>(sp => sp.GetRequiredService<ProviderCredentialStore>());
        services.AddSingleton<IProviderAuthenticationDefaults>(sp => sp.GetRequiredService<ProviderCredentialStore>());
        services.AddSingleton<IProviderAuthorizationTransactionProtector>(sp => sp.GetRequiredService<ProviderCredentialProtector>());
        services.AddSingleton(sp => new ProviderAuthorizationStoreRegistration
        {
            Identity = StoreIdentity,
            Store = sp.GetRequiredService<ProviderCredentialStore>(),
            Protector = sp.GetRequiredService<ProviderCredentialProtector>(),
            IsDefault = true
        });
        return services;
    }
}
