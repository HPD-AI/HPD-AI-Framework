using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.Agent.Providers;
using HPD.Agent.Secrets;
using Microsoft.AspNetCore.DataProtection;

namespace HPD.Agent.AspNetCore.ProviderCredentials;

/// <summary>
/// One durable store for a host's provider credentials: saved API keys, OAuth authorizations and the sign-ins in
/// progress. Each record is a file beneath one directory, written atomically with owner-only permissions. Saved keys
/// are encrypted here with ASP.NET Data Protection; OAuth envelopes arrive already protected by
/// <see cref="ProviderCredentialProtector"/>. Register it with
/// <see cref="ProviderCredentialServiceCollectionExtensions.AddProviderCredentialStore"/>.
/// </summary>
public sealed partial class ProviderCredentialStore :
    ISecretStore,
    IProviderConnectionCatalog,
    IProviderAuthorizationStore,
    IProviderAuthorizationTransactionStore
{
    private const long MaximumRecordBytes = 1024 * 1024;
    private const string SecretPurpose = "HPD.Agent.ProviderCredentials.Secret.v1";
    private readonly string _secrets;
    private readonly string _authorizations;
    private readonly string _transactions;
    private readonly IDataProtectionProvider _dataProtection;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates a store beneath <paramref name="directory"/>.</summary>
    public ProviderCredentialStore(string directory, IDataProtectionProvider dataProtection, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _dataProtection = dataProtection ?? throw new ArgumentNullException(nameof(dataProtection));
        _secrets = Path.Combine(directory, "secrets");
        _authorizations = Path.Combine(directory, "authorizations");
        _transactions = Path.Combine(directory, "transactions");
        _catalogPath = Path.Combine(directory, "connections.json");
        _time = time ?? TimeProvider.System;
    }

    // ── Saved secrets ───────────────────────────────────────────────────────

    /// <inheritdoc />
    public async ValueTask<ResolvedSecret?> ResolveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await ReadAsync(SecretPath(key), cancellationToken).ConfigureAwait(false);
            if (record?.Name is null) return null;
            byte[] plaintext;
            try { plaintext = SecretProtector(record.Name).Unprotect(record.ProtectedPayload); }
            catch (CryptographicException) { return null; } // The key ring that wrote it is gone; the next resolver decides.
            try
            {
                return new ResolvedSecret { Value = Encoding.UTF8.GetString(plaintext), Source = $"secret-store:{record.Name}" };
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(string key, ReadOnlyMemory<char> value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (value.Span.IsWhiteSpace()) throw new ArgumentException("A secret cannot be empty.", nameof(value));
        var plaintext = Encoding.UTF8.GetBytes(value.ToArray());
        try
        {
            var record = new ProviderCredentialFileRecord
            {
                Revision = RandomRevision(),
                Name = key.Trim(),
                ProtectedPayload = SecretProtector(key.Trim()).Protect(plaintext)
            };
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await WriteAsync(_secrets, SecretPath(key), record, cancellationToken).ConfigureAwait(false); }
            finally { _gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = SecretPath(key);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_secrets)) return [];
            var names = new List<string>();
            foreach (var path in Directory.EnumerateFiles(_secrets, "*.json"))
                if ((await ReadAsync(path, cancellationToken).ConfigureAwait(false))?.Name is { } name)
                    names.Add(name);
            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }
        finally { _gate.Release(); }
    }

    // ── OAuth authorizations ────────────────────────────────────────────────

    /// <inheritdoc />
    public async ValueTask<ProviderAuthorizationRecord?> LoadAsync(
        ProviderAuthorizationIdentity identity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await ReadAsync(AuthorizationPath(identity), cancellationToken).ConfigureAwait(false);
            return record is null ? null : ToAuthorization(record);
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async ValueTask<ProviderAuthorizationWriteResult> TrySaveAsync(
        ProviderAuthorizationIdentity identity,
        string? expectedRevision,
        ProviderAuthorizationEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(envelope);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = AuthorizationPath(identity);
            var current = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(current?.Revision, expectedRevision, StringComparison.Ordinal))
                return new ProviderAuthorizationWriteResult.Conflict(current is null ? null : ToAuthorization(current));
            var revision = RandomRevision();
            await WriteAsync(_authorizations, path, new ProviderCredentialFileRecord
            {
                Revision = revision,
                Identity = identity,
                SchemaVersion = envelope.SchemaVersion,
                ProtectedPayload = envelope.ProtectedPayload.Value.ToArray()
            }, cancellationToken).ConfigureAwait(false);
            return new ProviderAuthorizationWriteResult.Written(revision);
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryDeleteAsync(
        ProviderAuthorizationIdentity identity,
        string expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRevision);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = AuthorizationPath(identity);
            var current = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(current?.Revision, expectedRevision, StringComparison.Ordinal)) return false;
            File.Delete(path);
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ProviderAuthorizationIdentity>> ListAsync(
        ProviderAuthorizationScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_authorizations)) return [];
            var identities = new List<ProviderAuthorizationIdentity>();
            foreach (var path in Directory.EnumerateFiles(_authorizations, "*.json"))
                if ((await ReadAsync(path, cancellationToken).ConfigureAwait(false))?.Identity is { } identity &&
                    scope.Contains(identity))
                    identities.Add(identity);
            return [.. identities
                .OrderBy(static identity => identity.ProviderKey, StringComparer.Ordinal)
                .ThenBy(static identity => identity.BackendKey, StringComparer.Ordinal)
                .ThenBy(static identity => identity.AccountId, StringComparer.Ordinal)];
        }
        finally { _gate.Release(); }
    }

    // ── Sign-ins in progress ────────────────────────────────────────────────

    /// <inheritdoc />
    public async ValueTask<string> CreateAsync(
        ProviderAuthorizationTransactionEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = TransactionPath(envelope.TransactionId);
            if (File.Exists(path)) throw new InvalidOperationException("The authorization transaction already exists.");
            var revision = RandomRevision();
            await WriteAsync(_transactions, path, FromTransaction(envelope, revision), cancellationToken).ConfigureAwait(false);
            return revision;
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async ValueTask<ProviderAuthorizationTransactionRecord?> LoadAsync(
        string transactionId,
        string authorizationScopeIdentity,
        CancellationToken cancellationToken = default)
    {
        ValidateTransaction(transactionId, authorizationScopeIdentity);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = await ReadLiveTransactionAsync(transactionId, cancellationToken).ConfigureAwait(false);
            return record is null || !SameScope(record, authorizationScopeIdentity) ? null : ToTransaction(record);
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async ValueTask<bool> TrySaveAsync(
        ProviderAuthorizationTransactionEnvelope envelope,
        string expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRevision);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await ReadLiveTransactionAsync(envelope.TransactionId, cancellationToken).ConfigureAwait(false);
            if (current is null || !string.Equals(current.Revision, expectedRevision, StringComparison.Ordinal) ||
                !SameScope(current, envelope.AuthorizationScopeIdentity))
                return false;
            await WriteAsync(_transactions, TransactionPath(envelope.TransactionId),
                FromTransaction(envelope, RandomRevision()), cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryConsumeAsync(
        string transactionId,
        string authorizationScopeIdentity,
        string expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ValidateTransaction(transactionId, authorizationScopeIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRevision);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await ReadLiveTransactionAsync(transactionId, cancellationToken).ConfigureAwait(false);
            if (current is null || !string.Equals(current.Revision, expectedRevision, StringComparison.Ordinal) ||
                !SameScope(current, authorizationScopeIdentity))
                return false;
            File.Delete(TransactionPath(transactionId));
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async ValueTask CancelAsync(
        string transactionId,
        string authorizationScopeIdentity,
        CancellationToken cancellationToken = default)
    {
        ValidateTransaction(transactionId, authorizationScopeIdentity);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = TransactionPath(transactionId);
            var current = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            if (current is not null && SameScope(current, authorizationScopeIdentity)) File.Delete(path);
        }
        finally { _gate.Release(); }
    }

    // ── Files ───────────────────────────────────────────────────────────────

    private IDataProtector SecretProtector(string key) =>
        _dataProtection.CreateProtector(SecretPurpose, key.Trim().ToUpperInvariant());

    private string SecretPath(string key) => Path.Combine(_secrets, $"{Hash(key.Trim().ToUpperInvariant())}.json");

    private string AuthorizationPath(ProviderAuthorizationIdentity identity) => Path.Combine(_authorizations,
        $"{Hash(string.Join("\n", identity.ProviderKey, identity.BackendKey, identity.AccountId,
            identity.AuthorizationServer, identity.ClientIdentity, identity.TrustDomainId, identity.Resource,
            identity.Audience, identity.TenantId, identity.PrincipalId))}.json");

    private string TransactionPath(string transactionId) => Path.Combine(_transactions, $"{Hash(transactionId)}.json");

    private async Task<ProviderCredentialFileRecord?> ReadLiveTransactionAsync(string transactionId, CancellationToken cancellationToken)
    {
        var path = TransactionPath(transactionId);
        var record = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
        if (record is null || record.ExpiresAt > _time.GetUtcNow()) return record;
        File.Delete(path);
        return null;
    }

    private static async Task<ProviderCredentialFileRecord?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > MaximumRecordBytes)
        {
            File.Delete(path);
            throw new InvalidDataException("A provider credential record exceeds the size limit.");
        }
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync(stream,
                ProviderCredentialJsonContext.Default.ProviderCredentialFileRecord, cancellationToken).ConfigureAwait(false)
                ?? throw new JsonException("A provider credential record is empty.");
        }
        catch (JsonException exception)
        {
            File.Delete(path);
            throw new InvalidDataException("A provider credential record is malformed.", exception);
        }
    }

    private static async Task WriteAsync(
        string directory,
        string path,
        ProviderCredentialFileRecord record,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, record,
                    ProviderCredentialJsonContext.Default.ProviderCredentialFileRecord, cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static ProviderAuthorizationRecord ToAuthorization(ProviderCredentialFileRecord record) => new()
    {
        Revision = record.Revision,
        Envelope = new ProviderAuthorizationEnvelope
        {
            SchemaVersion = record.SchemaVersion ?? throw new InvalidDataException("An authorization record has no schema version."),
            ProtectedPayload = new ProtectedBuffer(record.ProtectedPayload)
        }
    };

    private static ProviderCredentialFileRecord FromTransaction(ProviderAuthorizationTransactionEnvelope envelope, string revision) => new()
    {
        Revision = revision,
        TransactionId = envelope.TransactionId,
        AuthorizationScopeIdentity = envelope.AuthorizationScopeIdentity,
        ExpiresAt = envelope.ExpiresAt,
        ProtectedPayload = envelope.ProtectedPayload.Value.ToArray()
    };

    private static ProviderAuthorizationTransactionRecord ToTransaction(ProviderCredentialFileRecord record) => new()
    {
        Revision = record.Revision,
        Envelope = new ProviderAuthorizationTransactionEnvelope
        {
            TransactionId = record.TransactionId ?? throw new InvalidDataException("A transaction record has no identity."),
            AuthorizationScopeIdentity = record.AuthorizationScopeIdentity!,
            ExpiresAt = record.ExpiresAt ?? DateTimeOffset.MinValue,
            ProtectedPayload = new ProtectedBuffer(record.ProtectedPayload)
        }
    };

    private static bool SameScope(ProviderCredentialFileRecord record, string scopeIdentity) =>
        string.Equals(record.AuthorizationScopeIdentity, scopeIdentity, StringComparison.Ordinal);

    private static void ValidateTransaction(string transactionId, string scopeIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeIdentity);
    }

    private static string RandomRevision() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

/// <summary>One file of a <see cref="ProviderCredentialStore"/>; which fields are set depends on the record's kind.</summary>
internal sealed class ProviderCredentialFileRecord
{
    public string Revision { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>An authorization's non-secret identity, kept so sign-ins can be listed.</summary>
    public ProviderAuthorizationIdentity? Identity { get; set; }
    public string? SchemaVersion { get; set; }
    public string? TransactionId { get; set; }
    public string? AuthorizationScopeIdentity { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public byte[] ProtectedPayload { get; set; } = [];
}
