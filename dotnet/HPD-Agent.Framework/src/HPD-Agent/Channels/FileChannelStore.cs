using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace HPD.Agent.Channels;

/// <summary>
/// An <see cref="IChannelStore"/> kept in a directory, so conversations continue in their sessions after a restart.
/// Several stores, in this process or others, may share one directory.
/// </summary>
/// <remarks>
/// <para>Layout:</para>
/// <code>
/// {directory}/
///   keys/{hash}.json      a key, its scope and its checkpoint
///   aliases/{hash}.json   an alias and the key it finds
///   scopes/{hash}.json    the key that holds a scope
///   .channel-store.lock
/// </code>
/// <para>
/// File names are hashes of the key or scope, so any key value is safe on disk; each file keeps the values it stands
/// for. Every file is written to a temporary file and moved into place, so a reader sees the old entry or the new
/// one, never part of one. Changes hold an exclusive lock on <c>.channel-store.lock</c>, which serializes them across
/// every store over the directory; reads take no lock. A change interrupted by a crash leaves at most a scope or
/// alias file whose key no longer stands behind it, and such a file is ignored and replaced.
/// </para>
/// </remarks>
public sealed class FileChannelStore : IChannelStore
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    private readonly string _keysPath;
    private readonly string _aliasesPath;
    private readonly string _scopesPath;
    private readonly string _lockPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Creates a store over <paramref name="directory"/>, creating it when it does not exist.</summary>
    /// <param name="directory">The directory that holds the store's files.</param>
    public FileChannelStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var root = Path.GetFullPath(directory);
        _keysPath = Path.Combine(root, "keys");
        _aliasesPath = Path.Combine(root, "aliases");
        _scopesPath = Path.Combine(root, "scopes");
        _lockPath = Path.Combine(root, ".channel-store.lock");
        Directory.CreateDirectory(_keysPath);
        Directory.CreateDirectory(_aliasesPath);
        Directory.CreateDirectory(_scopesPath);
    }

    /// <inheritdoc />
    public async ValueTask<ChannelScope?> GetAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        var record = await ReadKeyAsync(await ResolveAsync(key, cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);
        return record is null ? null : ToScope(record.Scope);
    }

    /// <inheritdoc />
    public async ValueTask SetAsync(ChannelKey key, ChannelScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var scopeRecord = ToRecord(scope);
        await using var storeLock = await LockAsync(cancellationToken).ConfigureAwait(false);

        var alias = await ReadAliasAsync(key, cancellationToken).ConfigureAwait(false);
        if (alias is not null)
        {
            if (await ReadKeyAsync(AliasTarget(alias), cancellationToken).ConfigureAwait(false) is not null)
                throw new InvalidOperationException($"Channel key '{key}' is an alias; set the key it aliases.");
            File.Delete(AliasPath(key));
        }

        var stored = await ReadKeyAsync(key, cancellationToken).ConfigureAwait(false);
        if (stored is not null)
        {
            if (stored.Scope == scopeRecord)
                return;
            throw new InvalidOperationException(
                $"Channel key '{key}' already uses another scope. Remove the key from the channel store to choose again.");
        }

        var holder = await ReadAsync(ScopePath(scopeRecord), FileChannelStoreJsonContext.Default.FileChannelStoreHolderRecord, cancellationToken)
            .ConfigureAwait(false);
        if (holder is not null)
        {
            var holderKey = new ChannelKey(holder.Kind, holder.Value);
            if (holderKey != key &&
                (await ReadKeyAsync(holderKey, cancellationToken).ConfigureAwait(false))?.Scope == scopeRecord)
                throw new ChannelScopeInUseException(key, scope, holderKey);
        }

        // The scope's holder first: a crash before the key is written leaves a holder no key stands behind.
        await WriteAsync(
            ScopePath(scopeRecord),
            new FileChannelStoreHolderRecord(key.Kind, key.Value, scopeRecord),
            FileChannelStoreJsonContext.Default.FileChannelStoreHolderRecord,
            cancellationToken).ConfigureAwait(false);
        await WriteAsync(
            KeyPath(key),
            new FileChannelStoreKeyRecord(key.Kind, key.Value, scopeRecord, null),
            FileChannelStoreJsonContext.Default.FileChannelStoreKeyRecord,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask AddAliasAsync(ChannelKey alias, ChannelKey key, CancellationToken cancellationToken = default)
    {
        await using var storeLock = await LockAsync(cancellationToken).ConfigureAwait(false);

        var target = await ResolveAsync(key, cancellationToken).ConfigureAwait(false);
        if (await ReadKeyAsync(target, cancellationToken).ConfigureAwait(false) is null)
            throw new InvalidOperationException($"Channel key '{key}' is not stored; open it before adding an alias.");
        if (await ReadKeyAsync(alias, cancellationToken).ConfigureAwait(false) is not null)
            throw new InvalidOperationException($"Channel key '{alias}' is a key of its own and cannot be an alias.");

        var existing = await ReadAliasAsync(alias, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            var existingTarget = AliasTarget(existing);
            if (existingTarget == target)
                return;
            if (await ReadKeyAsync(existingTarget, cancellationToken).ConfigureAwait(false) is not null)
                throw new InvalidOperationException($"Channel key '{alias}' already aliases '{existingTarget}'.");
        }

        await WriteAsync(
            AliasPath(alias),
            new FileChannelStoreAliasRecord(alias.Kind, alias.Value, target.Kind, target.Value),
            FileChannelStoreJsonContext.Default.FileChannelStoreAliasRecord,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask RemoveAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        await using var storeLock = await LockAsync(cancellationToken).ConfigureAwait(false);

        var aliasPath = AliasPath(key);
        if (File.Exists(aliasPath))
        {
            File.Delete(aliasPath);
            return;
        }

        var stored = await ReadKeyAsync(key, cancellationToken).ConfigureAwait(false);
        if (stored is null)
            return;

        // Aliases first, then the key, then its scope: a crash part way leaves the key with fewer aliases, or a
        // scope file no key stands behind, and never an alias that a later key of the same name would inherit.
        foreach (var path in Directory.EnumerateFiles(_aliasesPath, "*.json").ToList())
        {
            var alias = await ReadAsync(path, FileChannelStoreJsonContext.Default.FileChannelStoreAliasRecord, cancellationToken)
                .ConfigureAwait(false);
            if (alias is not null && AliasTarget(alias) == key)
                File.Delete(path);
        }
        File.Delete(KeyPath(key));

        var scopePath = ScopePath(stored.Scope);
        var holder = await ReadAsync(scopePath, FileChannelStoreJsonContext.Default.FileChannelStoreHolderRecord, cancellationToken)
            .ConfigureAwait(false);
        if (holder is not null && new ChannelKey(holder.Kind, holder.Value) == key)
            File.Delete(scopePath);
    }

    /// <inheritdoc />
    public async ValueTask<ChannelCheckpoint?> GetCheckpointAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        var target = await ResolveAsync(key, cancellationToken).ConfigureAwait(false);
        var record = await ReadKeyAsync(target, cancellationToken).ConfigureAwait(false);
        return record?.Checkpoint is { } checkpoint ? ToCheckpoint(checkpoint, KeyPath(target)) : null;
    }

    /// <inheritdoc />
    public async ValueTask SetCheckpointAsync(ChannelKey key, ChannelCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        await using var storeLock = await LockAsync(cancellationToken).ConfigureAwait(false);

        var target = await ResolveAsync(key, cancellationToken).ConfigureAwait(false);
        var stored = await ReadKeyAsync(target, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Channel key '{key}' is not stored; open it before saving a checkpoint.");
        await WriteAsync(
            KeyPath(target),
            stored with { Checkpoint = new FileChannelStoreCheckpointRecord(checkpoint.Cursor.ToString(), checkpoint.AdapterState) },
            FileChannelStoreJsonContext.Default.FileChannelStoreKeyRecord,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<(ChannelKey Key, ChannelCheckpoint Checkpoint)> ListCheckpointsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var path in Directory.EnumerateFiles(_keysPath, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = await ReadAsync(path, FileChannelStoreJsonContext.Default.FileChannelStoreKeyRecord, cancellationToken)
                .ConfigureAwait(false);
            if (record?.Checkpoint is { } checkpoint)
                yield return (new ChannelKey(record.Kind, record.Value), ToCheckpoint(checkpoint, path));
        }
    }

    // An alias whose key is gone was left by an interrupted change; it finds nothing, so the name stands for itself.
    private async ValueTask<ChannelKey> ResolveAsync(ChannelKey key, CancellationToken cancellationToken)
    {
        var alias = await ReadAliasAsync(key, cancellationToken).ConfigureAwait(false);
        if (alias is null)
            return key;
        var target = AliasTarget(alias);
        return File.Exists(KeyPath(target)) ? target : key;
    }

    private async ValueTask<FileChannelStoreKeyRecord?> ReadKeyAsync(ChannelKey key, CancellationToken cancellationToken)
    {
        var path = KeyPath(key);
        var record = await ReadAsync(path, FileChannelStoreJsonContext.Default.FileChannelStoreKeyRecord, cancellationToken)
            .ConfigureAwait(false);
        if (record is not null && new ChannelKey(record.Kind, record.Value) != key)
            throw Corrupt(path, $"it holds channel key '{record.Kind}:{record.Value}', not '{key}'");
        return record;
    }

    private async ValueTask<FileChannelStoreAliasRecord?> ReadAliasAsync(ChannelKey alias, CancellationToken cancellationToken)
    {
        var path = AliasPath(alias);
        var record = await ReadAsync(path, FileChannelStoreJsonContext.Default.FileChannelStoreAliasRecord, cancellationToken)
            .ConfigureAwait(false);
        if (record is not null && new ChannelKey(record.Kind, record.Value) != alias)
            throw Corrupt(path, $"it holds channel alias '{record.Kind}:{record.Value}', not '{alias}'");
        return record;
    }

    private static async ValueTask<T?> ReadAsync<T>(string path, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
        where T : class
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        await using (stream.ConfigureAwait(false))
        {
            try
            {
                return await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken).ConfigureAwait(false)
                    ?? throw Corrupt(path, "it contains JSON null");
            }
            catch (JsonException ex)
            {
                throw Corrupt(path, ex.Message, ex);
            }
        }
    }

    private static async ValueTask WriteAsync<T>(string path, T value, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(stream, value, typeInfo, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private async ValueTask<StoreLock> LockAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var deadline = DateTime.UtcNow + LockTimeout;
            while (true)
            {
                try
                {
                    var file = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                        FileShare.None, bufferSize: 1, useAsync: false);
                    return new StoreLock(_gate, file);
                }
                catch (IOException) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    throw new IOException(
                        $"The channel store lock '{_lockPath}' stayed held for {LockTimeout.TotalSeconds:0} seconds. " +
                        "Check that no stuck process holds it, then retry.", ex);
                }
            }
        }
        catch
        {
            _gate.Release();
            throw;
        }
    }

    private string KeyPath(ChannelKey key) => Path.Combine(_keysPath, FileName(KeyIdentity(key)));

    private string AliasPath(ChannelKey alias) => Path.Combine(_aliasesPath, FileName(KeyIdentity(alias)));

    private string ScopePath(FileChannelStoreScopeRecord scope) =>
        Path.Combine(_scopesPath, FileName(scope.ThreadId is null
            ? $"session:{Prefixed(scope.SessionId)}"
            : $"thread:{Prefixed(scope.SessionId)}{scope.ThreadId}"));

    private static string KeyIdentity(ChannelKey key) => Prefixed(key.Kind) + key.Value;

    // Length-prefixed, so no two pairs of values give the same identity.
    private static string Prefixed(string value) => $"{value.Length}:{value}";

    private static string FileName(string identity) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant() + ".json";

    private static ChannelKey AliasTarget(FileChannelStoreAliasRecord alias) => new(alias.KeyKind, alias.KeyValue);

    private static FileChannelStoreScopeRecord ToRecord(ChannelScope scope) => scope switch
    {
        ChannelScope.Session session => new FileChannelStoreScopeRecord(session.SessionId, null),
        ChannelScope.Thread thread => new FileChannelStoreScopeRecord(thread.Key.SessionId, thread.Key.ThreadId),
        _ => throw new ArgumentException($"Channel scope '{scope.GetType().Name}' cannot be stored.", nameof(scope))
    };

    private static ChannelScope ToScope(FileChannelStoreScopeRecord scope) => scope.ThreadId is null
        ? new ChannelScope.Session(scope.SessionId)
        : new ChannelScope.Thread(new ThreadKey(scope.SessionId, scope.ThreadId));

    private static ChannelCheckpoint ToCheckpoint(FileChannelStoreCheckpointRecord checkpoint, string path) =>
        ThreadSetCursor.TryParse(checkpoint.Cursor, out var cursor)
            ? new ChannelCheckpoint(cursor, checkpoint.AdapterState)
            : throw Corrupt(path, "its checkpoint cursor is not a thread set cursor");

    private static InvalidDataException Corrupt(string path, string reason, Exception? inner = null) =>
        new($"Channel store file '{path}' cannot be read: {reason}. Restore the file from a backup, or delete it to " +
            "forget that entry.", inner);

    private sealed class StoreLock(SemaphoreSlim gate, FileStream file) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await file.DisposeAsync().ConfigureAwait(false);
            gate.Release();
        }
    }
}
