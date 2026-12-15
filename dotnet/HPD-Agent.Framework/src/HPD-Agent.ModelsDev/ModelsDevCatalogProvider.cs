using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers;

namespace HPD.Agent.ModelsDev;

/// <summary>
/// The <c>modelsdev</c> provider: model details from models.dev, as the <see cref="ProviderClientFamily.ModelCatalog"/>
/// family. It needs no credentials and implements no other family.
/// </summary>
/// <remarks>
/// It reaches the network only when a run or host constructs it. Clients with the same settings share one
/// <see cref="ModelsDevStore"/> per process, so its network, fresh-cache, stale-cache, and embedded origins behave as
/// they do for a store used directly.
/// </remarks>
[HpdProvider(Key, "models.dev", DocumentationUrl = "https://models.dev/")]
[HpdProviderBackend(DefaultBackend, ProviderAuthenticationKind.Anonymous, IsDefaultBackend = true, IsDefaultAuthentication = true)]
[HpdProviderFamily(ProviderClientFamily.ModelCatalog, Lifetime = ProviderFamilyLifetime.ReusableClient, BindsModelToClient = false)]
[HpdProviderPayload(ProviderClientFamily.ModelCatalog, ProviderPayloadKind.Configuration,
    typeof(ModelsDevCatalogProviderConfig), typeof(ModelsDevCatalogProviderJsonContext))]
public sealed class ModelsDevCatalogProvider : IProvider, IProviderClientFactory<IModelCatalogClient>
{
    /// <summary>The provider key, <c>modelsdev</c>.</summary>
    public const string Key = "modelsdev";

    /// <summary>The only backend, <c>public</c>: the public models.dev catalog.</summary>
    public const string DefaultBackend = "public";

    private static readonly ConcurrentDictionary<StoreKey, Lazy<ModelsDevStore>> Stores = new();

    /// <inheritdoc />
    public string ProviderKey => Key;

    /// <inheritdoc />
    public string DisplayName => "models.dev";

    /// <inheritdoc />
    public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return ProviderClientCredentialBinding.ConstructionTime;
    }

    /// <inheritdoc />
    public ValueTask<ProviderClientConstruction<IModelCatalogClient>> CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var validation = ValidateConfiguration(context.EffectiveConfig);
        if (!validation.IsValid)
            throw new ArgumentException(string.Join(" ", validation.Errors.Select(static issue => issue.Message)), nameof(context));

        var config = ReadConfig(context.EffectiveConfig);
        var options = new ModelsDevOptions
        {
            ApiUri = config.ApiUri ?? new ModelsDevOptions().ApiUri,
            CachePath = config.CachePath,
            UseDiskCache = config.UseDiskCache ?? true,
            RefreshInterval = config.RefreshInterval ?? new ModelsDevOptions().RefreshInterval
        };
        var factory = context.Services.HttpClientFactory;
        var store = Stores.GetOrAdd(
            new StoreKey(options.ApiUri, options.CachePath, options.UseDiskCache, options.RefreshInterval),
            _ => new Lazy<ModelsDevStore>(() => new ModelsDevStore(factory.CreateClient(Key), options))).Value;

        // The store is shared by every client with these settings and lives for the process.
        return ValueTask.FromResult(new ProviderClientConstruction<IModelCatalogClient>
        {
            Client = new ModelsDevModelCatalogClient(
                store, refreshMode: config.CacheOnly == true ? ModelsDevRefreshMode.CacheOnly : ModelsDevRefreshMode.IfStale),
            Owner = ProviderClientConstructionUtilities.Own()
        });
    }

    /// <inheritdoc />
    public ProviderMetadata GetMetadata() => new()
    {
        ProviderKey = Key,
        DisplayName = DisplayName,
        DocumentationUri = new Uri("https://models.dev/"),
        Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
        {
            [ProviderClientFamily.ModelCatalog] = new()
            {
                Family = ProviderClientFamily.ModelCatalog,
                Lifetime = ProviderFamilyLifetime.ReusableClient,
                BindsModelToClient = false
            }
        }
    };

    /// <inheritdoc />
    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var errors = new List<ProviderValidationIssue>();
        if (config.Family != ProviderClientFamily.ModelCatalog)
            errors.Add(new ProviderValidationIssue("provider.family_unsupported", "family",
                $"models.dev does not support provider family '{config.Family}'."));
        ModelsDevCatalogProviderConfig? options = null;
        try
        {
            options = ReadConfig(config);
        }
        catch (JsonException)
        {
            errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig",
                "The models.dev provider configuration is not valid ModelsDevCatalogProviderConfig."));
        }
        if (options is not null)
        {
            if (options.ApiUri is { } uri && (!uri.IsAbsoluteUri || uri.Scheme is not ("https" or "http")))
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig.apiUri",
                    "ApiUri must be an absolute HTTP or HTTPS address."));
            if (options.RefreshInterval is { } interval && interval <= TimeSpan.Zero)
                errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig.refreshInterval",
                    "RefreshInterval must be positive."));
        }
        return errors.Count == 0 ? ProviderValidationResult.Success() : ProviderValidationResult.Failure(errors.ToArray());
    }

    /// <inheritdoc />
    public IProviderErrorHandler CreateErrorHandler() => ModelsDevErrorHandler.Instance;

    private static ModelsDevCatalogProviderConfig ReadConfig(EffectiveProviderClientConfig configuration) =>
        configuration.ProviderConfiguration.CanonicalPayload.IsDefaultOrEmpty
            ? new ModelsDevCatalogProviderConfig()
            : JsonSerializer.Deserialize(
                configuration.ProviderConfiguration.CanonicalPayload.AsSpan(),
                ModelsDevCatalogProviderJsonContext.Default.ModelsDevCatalogProviderConfig) ?? new ModelsDevCatalogProviderConfig();

    private readonly record struct StoreKey(Uri ApiUri, string? CachePath, bool UseDiskCache, TimeSpan RefreshInterval);
}

/// <summary>The <c>modelsdev</c> provider's settings. Every member is optional; null keeps the store default.</summary>
public sealed class ModelsDevCatalogProviderConfig : IProviderConfig
{
    /// <summary>Gets or sets the catalog address; <c>https://models.dev/api.json</c> when null.</summary>
    public Uri? ApiUri { get; set; }

    /// <summary>Gets or sets the disk cache path, or null for the store's default location.</summary>
    public string? CachePath { get; set; }

    /// <summary>Gets or sets whether the catalog is cached on disk; true when null.</summary>
    public bool? UseDiskCache { get; set; }

    /// <summary>Gets or sets how long a fetched catalog stays fresh; 24 hours when null.</summary>
    public TimeSpan? RefreshInterval { get; set; }

    /// <summary>Gets or sets whether lookups use only the disk cache and never the network.</summary>
    public bool? CacheOnly { get; set; }
}

/// <summary>JSON metadata for <see cref="ModelsDevCatalogProviderConfig"/>.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(ModelsDevCatalogProviderConfig))]
public partial class ModelsDevCatalogProviderJsonContext : JsonSerializerContext;

internal sealed class ModelsDevErrorHandler : IProviderErrorHandler
{
    internal static ModelsDevErrorHandler Instance { get; } = new();
    private ModelsDevErrorHandler() { }

    public ProviderErrorDetails? ParseError(Exception exception) => exception is HttpRequestException http
        ? new ProviderErrorDetails
        {
            Category = ErrorCategory.ServerError,
            Message = http.Message,
            ErrorType = "modelsdev"
        }
        : null;

    public TimeSpan? GetRetryDelay(ProviderErrorDetails details, int attempt, TimeSpan initialDelay,
        double multiplier, TimeSpan maxDelay) => null;

    public bool RequiresSpecialHandling(ProviderErrorDetails details) => false;
}
