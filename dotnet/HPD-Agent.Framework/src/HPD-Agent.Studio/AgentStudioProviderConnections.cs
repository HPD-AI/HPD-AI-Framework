// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Providers;

namespace HPD.Agent.Studio;

/// <summary>
/// How the Providers page names credentials. A connection is an API key, named by its secret name, or a signed-in
/// account. Besides a provider's declared secret name (<c>openai:ApiKey</c>), Studio saves further keys as
/// <c>{declared}_{slug}</c> (<c>openai:ApiKey_team_billing</c>), a name any secret resolver can supply in production.
/// </summary>
internal static class AgentStudioProviderConnections
{
    private const int MaximumSlugLength = 40;

    internal abstract record Connection;

    internal sealed record KeyConnection(string SecretName) : Connection;

    internal sealed record AccountConnection(string ProviderKey, string BackendKey, string AccountId) : Connection;

    /// <summary>Reads a connection ID; null when it is not one Studio issues.</summary>
    internal static Connection? Parse(string? connectionId)
    {
        if (connectionId is null or { Length: 0 or > 300 }) return null;
        if (connectionId.StartsWith("key:", StringComparison.Ordinal))
            return connectionId.Length > 4 ? new KeyConnection(connectionId[4..]) : null;
        if (!connectionId.StartsWith("account:", StringComparison.Ordinal)) return null;
        string[] parts = connectionId[8..].Split('/');
        return parts is [{ Length: > 0 } provider, { Length: > 0 } backend, var account] && ValidAccountId(account)
            ? new AccountConnection(provider, backend, account)
            : null;
    }

    /// <summary>The ID of a connection.</summary>
    internal static string Id(Connection connection) => connection switch
    {
        KeyConnection key => ProviderConnectionIds.ForApiKey(key.SecretName),
        AccountConnection account => ProviderConnectionIds.ForAccount(account.ProviderKey, account.BackendKey, account.AccountId),
        _ => throw new ArgumentOutOfRangeException(nameof(connection)),
    };

    /// <summary>
    /// The provider and declared secret name a key belongs to, in the provider's spelling: the declared name itself
    /// or <c>{declared}_{slug}</c>. Null when no composed provider reads it.
    /// </summary>
    internal static (string ProviderKey, string DeclaredName, string SecretName)? KeyOwner(
        IEnumerable<(string Key, IReadOnlyList<string> SecretNames)> providers, string secretName)
    {
        foreach ((string key, IReadOnlyList<string> names) in providers)
        foreach (string declared in names)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(secretName, declared))
                return (key, declared, declared);
            if (secretName.Length > declared.Length + 1 &&
                secretName.StartsWith(declared + "_", StringComparison.OrdinalIgnoreCase) &&
                ValidSlug(secretName[(declared.Length + 1)..]))
                return (key, declared, declared + secretName[declared.Length..]);
        }
        return null;
    }

    /// <inheritdoc cref="KeyOwner(IEnumerable{ValueTuple{string, IReadOnlyList{string}}}, string)"/>
    internal static (string ProviderKey, string DeclaredName, string SecretName)? KeyOwner(
        IEnumerable<ProviderDescriptor> providers, string secretName) =>
        KeyOwner(providers.Select(static provider => (provider.Key, provider.SecretNames)), secretName);

    /// <summary>The authentication reference a run uses for a connection on one backend.</summary>
    internal static ProviderAuthentication Authentication(Connection connection) => connection switch
    {
        KeyConnection key => new ApiKeyProviderAuthentication { SecretKey = key.SecretName },
        AccountConnection account => new OAuthProviderAuthentication { AccountId = account.AccountId },
        _ => throw new ArgumentOutOfRangeException(nameof(connection)),
    };

    /// <summary>
    /// Whether <paramref name="connection"/> can authenticate <paramref name="providerKey"/>/<paramref name="backendKey"/>:
    /// a key the backend's API-key authentication reads by default (or a further key of that name), or an account
    /// signed in on that backend.
    /// </summary>
    internal static bool Fits(
        IEnumerable<ProviderDescriptor> providers, string providerKey, string backendKey, Connection connection)
    {
        ProviderDescriptor[] composed = providers.ToArray();
        ProviderBackendSummary? backend = composed
            .FirstOrDefault(value => StringComparer.Ordinal.Equals(value.Key, providerKey))?
            .Backends.FirstOrDefault(value => StringComparer.Ordinal.Equals(value.Key, backendKey));
        if (backend is null) return false;
        switch (connection)
        {
            case KeyConnection key:
                var owner = KeyOwner(composed.Select(static value => (value.Key, value.SecretNames)), key.SecretName);
                return owner is { } found &&
                    StringComparer.Ordinal.Equals(found.ProviderKey, providerKey) &&
                    backend.Authentication.Any(value => value.Kind == ProviderAuthenticationKind.ApiKey &&
                        StringComparer.OrdinalIgnoreCase.Equals(value.DefaultSecretKey, found.DeclaredName));
            case AccountConnection account:
                return StringComparer.Ordinal.Equals(account.ProviderKey, providerKey) &&
                    StringComparer.Ordinal.Equals(account.BackendKey, backendKey) &&
                    backend.Authentication.Any(static value => value.Kind == ProviderAuthenticationKind.OAuth);
            default:
                return false;
        }
    }

    /// <summary>An account label an agent definition can name: letters, digits, dot, dash and underscore.</summary>
    internal static bool ValidAccountId(string value) =>
        value is { Length: >= 1 and <= 64 } &&
        value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    /// <summary>Lowercase letters and digits in words joined by underscores, as environment and vault names allow.</summary>
    private static bool ValidSlug(string value) =>
        value is { Length: >= 1 and <= MaximumSlugLength } &&
        value[0] != '_' && value[^1] != '_' && !value.Contains("__", StringComparison.Ordinal) &&
        value.All(static character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
}
