namespace HPD.Agent.Providers;

/// <summary>
/// A host's default authentication per provider backend: the credential an agent uses when its configuration names
/// a provider without naming an API key or account. The runtime asks it before falling back to the backend's
/// declared default (for an API key, the provider's declared secret name).
/// </summary>
/// <remarks>
/// Order of precedence for one client: the agent's or run's explicit authentication, then this default, then the
/// backend's declared default. A default whose kind the backend does not support for the family being built is
/// ignored. The runtime asks once per client it builds, so a changed default applies to the next client; clients
/// already built keep their credential. Register one in the host's services; the runtime finds it there.
/// </remarks>
public interface IProviderAuthenticationDefaults
{
    /// <summary>
    /// The default authentication for <paramref name="providerKey"/>/<paramref name="backendKey"/>, or null when the
    /// host has none. Must not block: implementations answer from memory.
    /// </summary>
    /// <param name="providerKey">The canonical provider key.</param>
    /// <param name="backendKey">The canonical backend key.</param>
    ProviderAuthentication? GetDefault(string providerKey, string backendKey);
}

/// <summary>
/// Non-secret facts a host keeps about its provider connections: display names, when each was created, and the
/// default authentication per provider backend. Never a key or token.
/// </summary>
/// <remarks>
/// A connection ID names the credential it describes, so it means the same thing wherever the agent runs:
/// <c>key:{secretName}</c> for an API key and <c>account:{providerKey}/{backendKey}/{accountId}</c> for a signed-in
/// account. Metadata for a connection whose credential is gone is ignored by readers and removed by
/// <see cref="ForgetAsync"/>.
/// </remarks>
public interface IProviderConnectionCatalog : IProviderAuthenticationDefaults
{
    /// <summary>Reads every connection's metadata and every default.</summary>
    ValueTask<ProviderConnectionCatalogSnapshot> ReadAsync(CancellationToken cancellationToken = default);

    /// <summary>Records a connection, or renames it; a null or blank name clears the display name.</summary>
    ValueTask SetDisplayNameAsync(string connectionId, string? displayName, CancellationToken cancellationToken = default);

    /// <summary>Sets or, with null, clears the default authentication for one provider backend.</summary>
    ValueTask SetDefaultAsync(
        string providerKey,
        string backendKey,
        ProviderAuthentication? authentication,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a connection's metadata and clears any default that names its credential. Call it after deleting the
    /// credential itself.
    /// </summary>
    ValueTask ForgetAsync(string connectionId, CancellationToken cancellationToken = default);
}

/// <summary>A point-in-time copy of a <see cref="IProviderConnectionCatalog"/>.</summary>
/// <param name="Connections">Metadata keyed by connection ID.</param>
/// <param name="Defaults">Default authentication keyed by <c>{providerKey}/{backendKey}</c>.</param>
public sealed record ProviderConnectionCatalogSnapshot(
    IReadOnlyDictionary<string, ProviderConnectionMetadata> Connections,
    IReadOnlyDictionary<string, ProviderAuthentication> Defaults);

/// <summary>Non-secret facts about one connection.</summary>
/// <param name="DisplayName">The name people chose, or null to show a generated one.</param>
/// <param name="CreatedAt">When the host first recorded the connection.</param>
public sealed record ProviderConnectionMetadata(string? DisplayName, DateTimeOffset CreatedAt);

/// <summary>Builds and reads provider connection IDs.</summary>
public static class ProviderConnectionIds
{
    /// <summary>The connection ID of an API key stored under <paramref name="secretName"/>.</summary>
    public static string ForApiKey(string secretName) => "key:" + secretName;

    /// <summary>The connection ID of a signed-in account.</summary>
    public static string ForAccount(string providerKey, string backendKey, string accountId) =>
        $"account:{providerKey}/{backendKey}/{accountId}";

    /// <summary>The connection ID an authentication reference names, or null for kinds without one.</summary>
    public static string? For(string providerKey, string backendKey, ProviderAuthentication authentication) =>
        authentication switch
        {
            ApiKeyProviderAuthentication key => ForApiKey(key.SecretKey),
            OAuthProviderAuthentication account => ForAccount(providerKey, backendKey, account.AccountId),
            _ => null,
        };

    /// <summary>The key a default is stored under.</summary>
    public static string DefaultKey(string providerKey, string backendKey) => providerKey + "/" + backendKey;
}
