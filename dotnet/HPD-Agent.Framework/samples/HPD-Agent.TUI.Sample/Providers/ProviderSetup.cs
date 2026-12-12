using System.Reflection;
using HPD.Agent.ModelsDev;
using HPD.Agent.Providers;
using HPD.Agent.Providers.Generated;
using HPD.Agent.Secrets;
using Microsoft.Extensions.Configuration;

namespace HPD.Agent.TUI.Sample.Providers;

/// <summary>
/// The providers this app can talk to, where their secrets come from, and the models.dev catalog used by /model.
/// Secrets are read from environment variables, user-secrets and appsettings.json, in that order.
/// </summary>
internal sealed class ProviderSetup
{
    private ProviderSetup(
        IConfiguration configuration,
        IModelsDevProviderState state,
        ModelCatalog catalog,
        IReadOnlyList<ProviderInfo> providers)
    {
        Configuration = configuration;
        State = state;
        Catalog = catalog;
        Providers = providers;
    }

    public IConfiguration Configuration { get; }

    /// <summary>Whether each provider is registered and has its secrets.</summary>
    public IModelsDevProviderState State { get; }

    public ModelCatalog Catalog { get; }

    /// <summary>Every chat provider compiled into the app.</summary>
    public IReadOnlyList<ProviderInfo> Providers { get; }

    /// <summary>The provider composition compiled into this app.</summary>
    public static ProviderComposition Composition => GeneratedProviderComposition.Composition;

    public static ProviderSetup Create()
    {
        var composition = Composition;
        var configuration = BuildConfiguration();
        var secrets = new ChainedSecretResolver(
            new EnvironmentSecretResolver(composition.SecretAliases),
            new ConfigurationSecretResolver(configuration));

        var registry = new AgentRuntimeBuilder(composition)
            .AddSecretResolver(new ConfigurationSecretResolver(configuration))
            .ProviderRegistry;
        var state = new HpdModelsDevProviderState(registry, secrets);
        var providers = ListProviders(composition);
        var catalog = new ModelCatalog(
            new ModelsDevStore(new HttpClient()),
            state,
            ModelsDevProviderMappings.Default,
            () => providers.Select(static provider => provider.Key).ToArray());

        return new ProviderSetup(configuration, state, catalog, providers);
    }

    /// <summary>A runtime builder that knows every provider and reads secrets from this app's configuration.</summary>
    public AgentRuntimeBuilder CreateRuntimeBuilder()
        => new AgentRuntimeBuilder(Composition)
            .AddSecretResolver(new ConfigurationSecretResolver(Configuration));

    public ProviderInfo? Find(string key)
        => Providers.FirstOrDefault(provider => string.Equals(provider.Key, key, StringComparison.OrdinalIgnoreCase));

    public static IConfiguration BuildConfiguration()
    {
        var builder = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile(Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"), optional: true);
        if (Assembly.GetEntryAssembly() is { } entry)
            builder.AddUserSecrets(entry, optional: true);
        return builder.AddEnvironmentVariables().Build();
    }

    private static IReadOnlyList<ProviderInfo> ListProviders(ProviderComposition composition)
    {
        var aliases = composition.Fragments
            .SelectMany(static fragment => fragment.SecretAliases)
            .ToArray();
        return composition.Descriptors.Providers
            .Where(static descriptor => descriptor.Families.ContainsKey(ProviderClientFamily.Chat))
            .Select(descriptor => new ProviderInfo(
                descriptor.ProviderKey,
                descriptor.DisplayName,
                aliases.Where(alias => alias.SecretKey.StartsWith(descriptor.ProviderKey + ":", StringComparison.Ordinal))
                    .Select(static alias => new ProviderSecret(alias.SecretKey, alias.EnvironmentVariables))
                    .ToArray()))
            .OrderBy(static provider => provider.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}

/// <summary>A chat provider and the secrets it reads.</summary>
internal sealed record ProviderInfo(string Key, string Name, IReadOnlyList<ProviderSecret> Secrets);

/// <summary>A secret key, such as <c>openrouter:ApiKey</c>, and the environment variables that can also hold it.</summary>
internal sealed record ProviderSecret(string Key, IReadOnlyList<string> EnvironmentVariables);
