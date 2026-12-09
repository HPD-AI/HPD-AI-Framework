using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Providers;
using Microsoft.AspNetCore.DataProtection;

namespace HPD.Agent.AspNetCore.ProviderCredentials;

/// <summary>
/// Protects OAuth sessions and sign-ins in progress with ASP.NET Data Protection, each under its own purpose.
/// A protected payload carries its identity, so an envelope moved to another identity or scope fails to open.
/// </summary>
public sealed class ProviderCredentialProtector :
    IProviderAuthorizationProtector,
    IProviderAuthorizationTransactionProtector
{
    private const string SessionSchema = "hpd.provider-credentials.session.v1";
    private readonly IDataProtector _sessions;
    private readonly IDataProtector _transactions;

    /// <summary>Creates purpose-isolated protectors from <paramref name="dataProtection"/>.</summary>
    public ProviderCredentialProtector(IDataProtectionProvider dataProtection)
    {
        ArgumentNullException.ThrowIfNull(dataProtection);
        _sessions = dataProtection.CreateProtector("HPD.Agent.ProviderCredentials.Session.v1");
        _transactions = dataProtection.CreateProtector("HPD.Agent.ProviderCredentials.Transaction.v1");
    }

    /// <inheritdoc />
    public ValueTask<ProviderAuthorizationEnvelope> ProtectAsync(
        ProviderAuthorizationIdentity identity,
        ProviderAuthorizationSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new SessionPayload
        {
            Identity = IdentityPayload.From(identity),
            SchemaVersion = session.SchemaVersion,
            AccessToken = Encode(session.Secrets.AccessToken.Value.Span),
            RefreshToken = session.Secrets.RefreshToken is { } refresh ? Encode(refresh.Value.Span) : null,
            ClientSecret = session.Secrets.ClientSecret is { } client ? Encode(client.Value.Span) : null,
            TokenType = session.TokenType,
            ExpiresAt = session.ExpiresAt,
            GrantedScopes = session.GrantedScopes?.ToArray(),
            ClientId = session.ClientId,
            TokenEndpointAuthenticationMethod = session.TokenEndpointAuthenticationMethod,
            AuthorizationServer = session.AuthorizationServer,
            Subject = session.Subject,
            ProviderState = session.ProviderState is null
                ? null
                : new Dictionary<string, string>(session.ProviderState, StringComparer.Ordinal)
        };
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(payload, ProviderCredentialJsonContext.Default.SessionPayload);
        try
        {
            return ValueTask.FromResult(new ProviderAuthorizationEnvelope
            {
                SchemaVersion = SessionSchema,
                ProtectedPayload = new ProtectedBuffer(_sessions.Protect(plaintext))
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            payload.ClearSecrets();
        }
    }

    /// <inheritdoc />
    public ValueTask<ProviderAuthorizationSession> UnprotectAsync(
        ProviderAuthorizationIdentity identity,
        ProviderAuthorizationEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(envelope);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(envelope.SchemaVersion, SessionSchema, StringComparison.Ordinal))
            throw new CryptographicException("The provider authorization envelope has an unknown schema.");
        var plaintext = _sessions.Unprotect(envelope.ProtectedPayload.Value.ToArray());
        SessionPayload? payload = null;
        try
        {
            payload = JsonSerializer.Deserialize(plaintext, ProviderCredentialJsonContext.Default.SessionPayload)
                ?? throw new CryptographicException("The provider authorization session is empty.");
            if (!payload.Identity.Matches(identity))
                throw new CryptographicException("The provider authorization session belongs to another identity.");
            return ValueTask.FromResult(new ProviderAuthorizationSession
            {
                SchemaVersion = payload.SchemaVersion,
                Secrets = new SecretSet(
                    Decode(payload.AccessToken),
                    payload.RefreshToken is null ? null : Decode(payload.RefreshToken),
                    payload.ClientSecret is null ? null : Decode(payload.ClientSecret)),
                TokenType = payload.TokenType,
                ExpiresAt = payload.ExpiresAt,
                GrantedScopes = payload.GrantedScopes,
                ClientId = payload.ClientId,
                TokenEndpointAuthenticationMethod = payload.TokenEndpointAuthenticationMethod,
                AuthorizationServer = payload.AuthorizationServer,
                Subject = payload.Subject,
                ProviderState = payload.ProviderState
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            payload?.ClearSecrets();
        }
    }

    /// <inheritdoc />
    public ValueTask<ProviderAuthorizationTransactionEnvelope> ProtectAsync(
        ProviderAuthorizationTransactionState transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        cancellationToken.ThrowIfCancellationRequested();
        var payload = new TransactionPayload
        {
            TransactionId = transaction.TransactionId,
            Identity = IdentityPayload.From(transaction.Identity),
            StrategyId = transaction.StrategyId.Value,
            Flow = transaction.Flow,
            ExpiresAt = transaction.ExpiresAt,
            NextPollAt = transaction.NextPollAt,
            ProviderState = transaction.ProviderState.Value.ToArray(),
            ExpectedAuthorizationRevision = transaction.PendingCommit?.ExpectedAuthorizationRevision,
            PendingSchemaVersion = transaction.PendingCommit?.Envelope.SchemaVersion,
            PendingProtectedPayload = transaction.PendingCommit?.Envelope.ProtectedPayload.Value.ToArray()
        };
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(payload, ProviderCredentialJsonContext.Default.TransactionPayload);
        try
        {
            return ValueTask.FromResult(new ProviderAuthorizationTransactionEnvelope
            {
                TransactionId = transaction.TransactionId,
                AuthorizationScopeIdentity = ScopeIdentity(
                    transaction.Identity.TrustDomainId, transaction.Identity.TenantId, transaction.Identity.PrincipalId),
                ExpiresAt = transaction.ExpiresAt,
                ProtectedPayload = new ProtectedBuffer(_transactions.Protect(plaintext))
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            payload.ClearSecrets();
        }
    }

    /// <inheritdoc />
    public ValueTask<ProviderAuthorizationTransactionState> UnprotectAsync(
        ProviderAuthorizationTransactionEnvelope envelope,
        ProviderAuthorizationScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(ScopeIdentity(scope.TrustDomainId, scope.TenantId, scope.PrincipalId),
                envelope.AuthorizationScopeIdentity, StringComparison.Ordinal))
            throw new CryptographicException("The authorization transaction belongs to another scope.");
        var plaintext = _transactions.Unprotect(envelope.ProtectedPayload.Value.ToArray());
        TransactionPayload? payload = null;
        try
        {
            payload = JsonSerializer.Deserialize(plaintext, ProviderCredentialJsonContext.Default.TransactionPayload)
                ?? throw new CryptographicException("The authorization transaction is empty.");
            if (!string.Equals(payload.TransactionId, envelope.TransactionId, StringComparison.Ordinal) ||
                !payload.Identity.InScope(scope))
                throw new CryptographicException("The authorization transaction does not match its envelope.");
            return ValueTask.FromResult(new ProviderAuthorizationTransactionState
            {
                TransactionId = payload.TransactionId,
                Identity = payload.Identity.ToIdentity(),
                StrategyId = new(payload.StrategyId),
                Flow = payload.Flow,
                ExpiresAt = payload.ExpiresAt,
                NextPollAt = payload.NextPollAt,
                ProviderState = new SensitiveBuffer(payload.ProviderState),
                PendingCommit = PendingCommit(payload)
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            payload?.ClearSecrets();
        }
    }

    private static ProviderPendingAuthorizationCommit? PendingCommit(TransactionPayload payload)
    {
        if (payload.PendingProtectedPayload is not { Length: > 0 })
        {
            if (payload.PendingSchemaVersion is not null || payload.ExpectedAuthorizationRevision is not null)
                throw new CryptographicException("The pending authorization commit is incomplete.");
            return null;
        }
        return new ProviderPendingAuthorizationCommit
        {
            ExpectedAuthorizationRevision = payload.ExpectedAuthorizationRevision,
            Envelope = new ProviderAuthorizationEnvelope
            {
                SchemaVersion = payload.PendingSchemaVersion
                    ?? throw new CryptographicException("A pending commit has no schema version."),
                ProtectedPayload = new ProtectedBuffer(payload.PendingProtectedPayload)
            }
        };
    }

    // Matches the coordinator's AuthorizationScopeIdentity.
    private static string ScopeIdentity(string trustDomainId, string? tenantId, string? principalId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{trustDomainId}|{tenantId}|{principalId}")));

    private static byte[] Encode(ReadOnlySpan<char> value)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(value)];
        Encoding.UTF8.GetBytes(value, bytes);
        return bytes;
    }

    private static char[] Decode(byte[] value) => Encoding.UTF8.GetChars(value);
}

internal sealed class IdentityPayload
{
    public string ProviderKey { get; set; } = "";
    public string BackendKey { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string AuthorizationServer { get; set; } = "";
    public string ClientIdentity { get; set; } = "";
    public string TrustDomainId { get; set; } = "";
    public string? Resource { get; set; }
    public string? Audience { get; set; }
    public string? TenantId { get; set; }
    public string? PrincipalId { get; set; }

    public static IdentityPayload From(ProviderAuthorizationIdentity value) => new()
    {
        ProviderKey = value.ProviderKey, BackendKey = value.BackendKey, AccountId = value.AccountId,
        AuthorizationServer = value.AuthorizationServer, ClientIdentity = value.ClientIdentity,
        TrustDomainId = value.TrustDomainId, Resource = value.Resource, Audience = value.Audience,
        TenantId = value.TenantId, PrincipalId = value.PrincipalId
    };

    public ProviderAuthorizationIdentity ToIdentity() => new()
    {
        ProviderKey = ProviderKey, BackendKey = BackendKey, AccountId = AccountId,
        AuthorizationServer = AuthorizationServer, ClientIdentity = ClientIdentity, TrustDomainId = TrustDomainId,
        Resource = Resource, Audience = Audience, TenantId = TenantId, PrincipalId = PrincipalId
    };

    public bool Matches(ProviderAuthorizationIdentity value) => ToIdentity() == value;

    public bool InScope(ProviderAuthorizationScope scope) =>
        string.Equals(TrustDomainId, scope.TrustDomainId, StringComparison.Ordinal) &&
        string.Equals(TenantId, scope.TenantId, StringComparison.Ordinal) &&
        string.Equals(PrincipalId, scope.PrincipalId, StringComparison.Ordinal);
}

internal sealed class SessionPayload
{
    public IdentityPayload Identity { get; set; } = new();
    public string SchemaVersion { get; set; } = "";
    public byte[] AccessToken { get; set; } = [];
    public byte[]? RefreshToken { get; set; }
    public byte[]? ClientSecret { get; set; }
    public string TokenType { get; set; } = "";
    public DateTimeOffset? ExpiresAt { get; set; }
    public string[]? GrantedScopes { get; set; }
    public string? ClientId { get; set; }
    public string? TokenEndpointAuthenticationMethod { get; set; }
    public string AuthorizationServer { get; set; } = "";
    public string? Subject { get; set; }
    public Dictionary<string, string>? ProviderState { get; set; }

    public void ClearSecrets()
    {
        CryptographicOperations.ZeroMemory(AccessToken);
        if (RefreshToken is not null) CryptographicOperations.ZeroMemory(RefreshToken);
        if (ClientSecret is not null) CryptographicOperations.ZeroMemory(ClientSecret);
    }
}

internal sealed class TransactionPayload
{
    public string TransactionId { get; set; } = "";
    public IdentityPayload Identity { get; set; } = new();
    public string StrategyId { get; set; } = "";
    public ProviderAuthorizationFlow Flow { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? NextPollAt { get; set; }
    public byte[] ProviderState { get; set; } = [];
    public string? ExpectedAuthorizationRevision { get; set; }
    public string? PendingSchemaVersion { get; set; }
    public byte[]? PendingProtectedPayload { get; set; }

    public void ClearSecrets()
    {
        CryptographicOperations.ZeroMemory(ProviderState);
        if (PendingProtectedPayload is not null) CryptographicOperations.ZeroMemory(PendingProtectedPayload);
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProviderCredentialFileRecord))]
[JsonSerializable(typeof(ProviderConnectionCatalogDocument))]
[JsonSerializable(typeof(SessionPayload))]
[JsonSerializable(typeof(TransactionPayload))]
internal sealed partial class ProviderCredentialJsonContext : JsonSerializerContext;

internal sealed class ProtectedBuffer(ReadOnlySpan<byte> value) : IProviderProtectedBuffer
{
    private byte[]? _value = value.ToArray();

    public ReadOnlyMemory<byte> Value => _value ?? throw new ObjectDisposedException(nameof(ProtectedBuffer));

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _value, null) is { } value) CryptographicOperations.ZeroMemory(value);
        return ValueTask.CompletedTask;
    }
}

internal sealed class SensitiveBuffer(ReadOnlySpan<byte> value) : IProviderSensitiveBuffer
{
    private byte[]? _value = value.ToArray();

    public ReadOnlyMemory<byte> Value => _value ?? throw new ObjectDisposedException(nameof(SensitiveBuffer));

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _value, null) is { } value) CryptographicOperations.ZeroMemory(value);
        return ValueTask.CompletedTask;
    }
}

internal sealed class SecretBuffer : IProviderSecretBuffer
{
    private char[]? _value;

    public SecretBuffer(char[] value)
    {
        _value = value.ToArray();
        value.AsSpan().Clear();
    }

    public ReadOnlyMemory<char> Value => _value ?? throw new ObjectDisposedException(nameof(SecretBuffer));

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _value, null)?.AsSpan().Clear();
        return ValueTask.CompletedTask;
    }
}

internal sealed class SecretSet(char[] access, char[]? refresh, char[]? client) : IProviderAuthorizationSecretSet
{
    private IProviderSecretBuffer? _access = new SecretBuffer(access);
    private IProviderSecretBuffer? _refresh = refresh is null ? null : new SecretBuffer(refresh);
    private IProviderSecretBuffer? _client = client is null ? null : new SecretBuffer(client);

    public IProviderSecretBuffer AccessToken => _access ?? throw new ObjectDisposedException(nameof(SecretSet));
    public IProviderSecretBuffer? RefreshToken => _refresh;
    public IProviderSecretBuffer? ClientSecret => _client;

    public async ValueTask DisposeAsync()
    {
        foreach (var buffer in new[] { Interlocked.Exchange(ref _access, null), Interlocked.Exchange(ref _refresh, null), Interlocked.Exchange(ref _client, null) })
            if (buffer is not null) await buffer.DisposeAsync().ConfigureAwait(false);
    }
}
