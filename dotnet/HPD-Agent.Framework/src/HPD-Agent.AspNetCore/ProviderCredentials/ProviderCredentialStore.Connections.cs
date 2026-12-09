using System.Text.Json;
using HPD.Agent.Providers;

namespace HPD.Agent.AspNetCore.ProviderCredentials;

// Connection names and defaults: one small, non-secret document beside the encrypted records. It is held in memory
// so the runtime can read defaults without waiting, and replaced atomically on every change.
public sealed partial class ProviderCredentialStore
{
    private const int MaximumConnections = 1_024;
    private const int MaximumDisplayNameLength = 80;
    private readonly string _catalogPath;
    private readonly object _catalogLoad = new();
    private ProviderConnectionCatalogDocument? _catalog;

    /// <inheritdoc />
    public ProviderAuthentication? GetDefault(string providerKey, string backendKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendKey);
        return Catalog().Defaults.TryGetValue(ProviderConnectionIds.DefaultKey(providerKey, backendKey), out var value)
            ? value.ToAuthentication()
            : null;
    }

    /// <inheritdoc />
    public async ValueTask<ProviderConnectionCatalogSnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var catalog = Catalog();
            return new ProviderConnectionCatalogSnapshot(
                catalog.Connections.ToDictionary(
                    static item => item.Key,
                    static item => new ProviderConnectionMetadata(item.Value.DisplayName, item.Value.CreatedAt),
                    StringComparer.Ordinal),
                catalog.Defaults
                    .Select(static item => (item.Key, Value: item.Value.ToAuthentication()))
                    .Where(static item => item.Value is not null)
                    .ToDictionary(static item => item.Key, static item => item.Value!, StringComparer.Ordinal));
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public ValueTask SetDisplayNameAsync(
        string connectionId, string? displayName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        var name = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
        if (name is { Length: > MaximumDisplayNameLength })
            throw new ArgumentException($"A connection name has at most {MaximumDisplayNameLength} characters.", nameof(displayName));
        return UpdateCatalogAsync(catalog =>
        {
            if (catalog.Connections.TryGetValue(connectionId, out var existing))
                catalog.Connections[connectionId] = existing with { DisplayName = name };
            else
            {
                if (catalog.Connections.Count >= MaximumConnections)
                    throw new InvalidOperationException("The host has too many provider connections.");
                catalog.Connections[connectionId] = new ProviderConnectionCatalogEntry(name, _time.GetUtcNow());
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask SetDefaultAsync(
        string providerKey,
        string backendKey,
        ProviderAuthentication? authentication,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendKey);
        var key = ProviderConnectionIds.DefaultKey(providerKey, backendKey);
        var value = authentication is null ? null : ProviderConnectionDefault.From(authentication)
            ?? throw new ArgumentException("A default is an API key or an account.", nameof(authentication));
        return UpdateCatalogAsync(catalog =>
        {
            if (value is null) catalog.Defaults.Remove(key);
            else catalog.Defaults[key] = value;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask ForgetAsync(string connectionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        return UpdateCatalogAsync(catalog =>
        {
            catalog.Connections.Remove(connectionId);
            foreach (var (key, value) in catalog.Defaults.ToArray())
            {
                var separator = key.IndexOf('/');
                if (value.ToAuthentication() is { } authentication &&
                    ProviderConnectionIds.For(key[..separator], key[(separator + 1)..], authentication) == connectionId)
                    catalog.Defaults.Remove(key);
            }
        }, cancellationToken);
    }

    private ProviderConnectionCatalogDocument Catalog()
    {
        if (Volatile.Read(ref _catalog) is { } loaded) return loaded;
        lock (_catalogLoad)
        {
            if (_catalog is not null) return _catalog;
            ProviderConnectionCatalogDocument catalog;
            try
            {
                catalog = File.Exists(_catalogPath) && new FileInfo(_catalogPath).Length <= MaximumRecordBytes
                    ? JsonSerializer.Deserialize(File.ReadAllBytes(_catalogPath),
                          ProviderCredentialJsonContext.Default.ProviderConnectionCatalogDocument)
                      ?? new ProviderConnectionCatalogDocument()
                    : new ProviderConnectionCatalogDocument();
            }
            catch (JsonException)
            {
                // Names and defaults are conveniences; a damaged file falls back to the declared defaults.
                catalog = new ProviderConnectionCatalogDocument();
            }
            Volatile.Write(ref _catalog, catalog);
            return catalog;
        }
    }

    private async ValueTask UpdateCatalogAsync(
        Action<ProviderConnectionCatalogDocument> change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Catalog();
            var next = new ProviderConnectionCatalogDocument
            {
                Connections = new(current.Connections, StringComparer.Ordinal),
                Defaults = new(current.Defaults, StringComparer.Ordinal),
            };
            change(next);
            Directory.CreateDirectory(Path.GetDirectoryName(_catalogPath)!);
            var temporary = $"{_catalogPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var stream = File.Create(temporary))
                    await JsonSerializer.SerializeAsync(stream, next,
                        ProviderCredentialJsonContext.Default.ProviderConnectionCatalogDocument, cancellationToken)
                        .ConfigureAwait(false);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Move(temporary, _catalogPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            Volatile.Write(ref _catalog, next);
        }
        finally { _gate.Release(); }
    }
}

/// <summary>The stored connection catalog. Holds no key or token.</summary>
internal sealed class ProviderConnectionCatalogDocument
{
    public int Version { get; set; } = 1;
    public Dictionary<string, ProviderConnectionCatalogEntry> Connections { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ProviderConnectionDefault> Defaults { get; set; } = new(StringComparer.Ordinal);
}

internal sealed record ProviderConnectionCatalogEntry(string? DisplayName, DateTimeOffset CreatedAt);

/// <summary>A stored default: the reference to a credential, never the credential.</summary>
internal sealed record ProviderConnectionDefault(string Kind, string? SecretKey, string? AccountId, string? StoreKey)
{
    public static ProviderConnectionDefault? From(ProviderAuthentication authentication) => authentication switch
    {
        ApiKeyProviderAuthentication key => new("api-key", key.SecretKey, null, null),
        OAuthProviderAuthentication account => new("oauth", null, account.AccountId, account.StoreKey),
        _ => null,
    };

    public ProviderAuthentication? ToAuthentication() => Kind switch
    {
        "api-key" when !string.IsNullOrWhiteSpace(SecretKey) => new ApiKeyProviderAuthentication { SecretKey = SecretKey },
        "oauth" when !string.IsNullOrWhiteSpace(AccountId) => new OAuthProviderAuthentication { AccountId = AccountId, StoreKey = StoreKey },
        _ => null,
    };
}
