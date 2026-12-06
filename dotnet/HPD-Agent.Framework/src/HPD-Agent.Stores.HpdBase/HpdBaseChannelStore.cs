// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using HPD.Agent.Channels;
using HPD.Base;

namespace HPD.Agent.Stores.HpdBase;

/// <summary>
/// Restart-durable HPD Base implementation of <see cref="IChannelStore"/>. Every process over the same HPD Base store
/// sees the same keys, and a session or thread belongs to at most one key across all of them.
/// </summary>
/// <remarks>
/// Each key and each alias is one <see cref="HpdBaseChannelKey"/> record, under an ID derived from its name, so a name
/// is a key or an alias, never both. Each held scope is one <see cref="HpdBaseChannelScope"/> record, under an ID
/// derived from the scope. Each session in use is one <see cref="HpdBaseChannelSession"/> record. A key and its scope
/// record are created in one atomic batch that fails if either exists and that creates the session record, or
/// rewrites it at the revision read before checking the session's other holders; so two keys set in one session at
/// once cannot both pass the check that a session-scope key and thread-scope keys never share it. A key is removed in
/// one atomic batch with its aliases, its scope record and, when it was the session's last key, the session record.
/// Changes to an existing record are conditional on its revision, and a change that loses a race reads the store again
/// and retries.
/// </remarks>
public sealed class HpdBaseChannelStore : IChannelStore
{
    private const int PageSize = 250;
    private const int Attempts = 25;
    // Aliases removed in the key's own atomic batch; any beyond are removed first, one by one.
    private const int AliasesPerBatch = 90;

    private static readonly PrincipalContext StorePrincipal = new()
    {
        AuthenticationState = PrincipalAuthenticationState.System,
        SubjectKind = AccessSubjectKind.System,
        SubjectId = "hpd-agent-stores",
    };

    private readonly BaseSession _session;

    /// <summary>Creates an HPD Base-backed channel store.</summary>
    public HpdBaseChannelStore(IBaseSessionFactory sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        _session = sessions.For(StorePrincipal);
    }

    /// <inheritdoc />
    public async ValueTask<ChannelScope?> GetAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        var record = await ResolveAsync(key, cancellationToken).ConfigureAwait(false);
        return record is null ? null : ToScope(record.Value);
    }

    /// <inheritdoc />
    public async ValueTask<ChannelKey?> GetKeyAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        var record = await ResolveAsync(key, cancellationToken).ConfigureAwait(false);
        return record is null ? null : new ChannelKey(record.Value.Kind, record.Value.Value);
    }

    /// <inheritdoc />
    public async ValueTask SetAsync(ChannelKey key, ChannelScope scope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var (sessionId, threadId) = Split(scope);
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var stored = await GetRecordAsync(HpdBaseChannelKey.Collection, KeyRecordId(key), cancellationToken)
                .ConfigureAwait(false);
            if (stored is not null)
            {
                if (IsAlias(stored.Value))
                    throw new InvalidOperationException(
                        $"Channel key '{key}' is an alias of '{AliasTarget(stored.Value)}'. Set the scope on " +
                        $"'{AliasTarget(stored.Value)}', or remove the alias with RemoveAsync first.");
                if (ToScope(stored.Value) == scope)
                    return;
                throw new InvalidOperationException(
                    $"Channel key '{key}' already uses another scope. Remove the key with RemoveAsync to choose again.");
            }

            // The session record first: a key set in the session after this read fails the batch below.
            var session = await GetRecordAsync(HpdBaseChannelSession.Collection, SessionRecordId(sessionId), cancellationToken)
                .ConfigureAwait(false);
            if (await FindHolderAsync(scope, cancellationToken).ConfigureAwait(false) is { } holder)
                throw new ChannelScopeInUseException(key, scope, HolderKey(holder.Value), ToScope(holder.Value));

            BaseBatchBuilder batch = _session.Atomic();
            batch.Create(HpdBaseChannelKey.Collection, KeyRecordId(key), new HpdBaseChannelKey
            {
                Kind = key.Kind,
                Value = key.Value,
                SessionId = sessionId,
                ThreadId = threadId,
            });
            batch.Create(HpdBaseChannelScope.Collection, ScopeRecordId(scope), new HpdBaseChannelScope
            {
                SessionId = sessionId,
                ThreadId = threadId,
                HolderKind = key.Kind,
                HolderValue = key.Value,
            });
            if (session is null)
                batch.Create(HpdBaseChannelSession.Collection, SessionRecordId(sessionId), new HpdBaseChannelSession { SessionId = sessionId });
            else
                batch.Replace(HpdBaseChannelSession.Collection, session.Id, session.Value, session.Revision);
            var failure = await CommitAsync(batch, cancellationToken).ConfigureAwait(false);
            if (failure is null)
                return;
            // Lost a race: the next attempt reads the key, holder or session change that won. Anything else is not a race.
            if (await GetRecordAsync(HpdBaseChannelKey.Collection, KeyRecordId(key), cancellationToken).ConfigureAwait(false) is null &&
                await GetRecordAsync(HpdBaseChannelScope.Collection, ScopeRecordId(scope), cancellationToken).ConfigureAwait(false) is null &&
                !await SessionChangedAsync(sessionId, session, cancellationToken).ConfigureAwait(false))
                failure.Throw();
        }
        throw Contended(key);
    }

    /// <inheritdoc />
    public async ValueTask AddAliasAsync(ChannelKey alias, ChannelKey key, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var target = await ResolveAsync(key, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"Channel key '{key}' is not stored. Open it with AgentRuntime.Channels.GetOrOpenAsync or " +
                    "AttachAsync before adding an alias.");
            var targetKey = new ChannelKey(target.Value.Kind, target.Value.Value);

            var existing = await GetRecordAsync(HpdBaseChannelKey.Collection, KeyRecordId(alias), cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                if (!IsAlias(existing.Value))
                    throw new InvalidOperationException(
                        $"Channel key '{alias}' is a key of its own and cannot be an alias. Use another alias key, " +
                        $"or remove '{alias}' with RemoveAsync first.");
                var existingTarget = AliasTarget(existing.Value);
                if (existingTarget == targetKey)
                    return;
                throw new InvalidOperationException(
                    $"Channel key '{alias}' already aliases '{existingTarget}'. Remove the alias with RemoveAsync " +
                    $"first to point it at '{targetKey}'.");
            }

            // Rewriting the key at its revision makes the alias fail if the key is removed or changed meanwhile.
            BaseBatchBuilder batch = _session.Atomic();
            batch.Create(HpdBaseChannelKey.Collection, KeyRecordId(alias), new HpdBaseChannelKey
            {
                Kind = alias.Kind,
                Value = alias.Value,
                AliasOfKind = targetKey.Kind,
                AliasOfValue = targetKey.Value,
            });
            batch.Replace(HpdBaseChannelKey.Collection, target.Id, target.Value, target.Revision);
            var failure = await CommitAsync(batch, cancellationToken).ConfigureAwait(false);
            if (failure is null)
                return;
            if (!await ChangedAsync(target, cancellationToken).ConfigureAwait(false) &&
                await GetRecordAsync(HpdBaseChannelKey.Collection, KeyRecordId(alias), cancellationToken).ConfigureAwait(false) is null)
                failure.Throw();
        }
        throw Contended(alias);
    }

    /// <inheritdoc />
    public async ValueTask RemoveAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var stored = await GetRecordAsync(HpdBaseChannelKey.Collection, KeyRecordId(key), cancellationToken)
                .ConfigureAwait(false);
            if (stored is null)
                return;

            // Every change to a key's aliases rewrites the key at its revision, so a batch conditional on that
            // revision fails if an alias was added or removed meanwhile.
            BaseBatchBuilder batch = _session.Atomic();
            BaseRecord<HpdBaseChannelKey> guarded;
            string? sessionId = null;
            BaseRecord<HpdBaseChannelSession>? session = null;
            if (IsAlias(stored.Value))
            {
                batch.Delete(HpdBaseChannelKey.Collection, stored.Id, stored.Revision);
                var target = await GetRecordAsync(HpdBaseChannelKey.Collection, KeyRecordId(AliasTarget(stored.Value)), cancellationToken)
                    .ConfigureAwait(false);
                if (target is not null)
                    batch.Replace(HpdBaseChannelKey.Collection, target.Id, target.Value, target.Revision);
                guarded = target ?? stored;
            }
            else
            {
                var aliases = new List<BaseRecord<HpdBaseChannelKey>>();
                await foreach (var alias in QueryAliasesAsync(key, cancellationToken).ConfigureAwait(false))
                    aliases.Add(alias);
                if (aliases.Count > AliasesPerBatch)
                {
                    foreach (var extra in aliases.Skip(AliasesPerBatch))
                        await _session.Collection(HpdBaseChannelKey.Collection)
                            .DeleteAsync(extra.Id, extra.Revision, cancellationToken: cancellationToken).ConfigureAwait(false);
                    continue;
                }

                foreach (var alias in aliases)
                    batch.Delete(HpdBaseChannelKey.Collection, alias.Id, alias.Revision);
                batch.Delete(HpdBaseChannelKey.Collection, stored.Id, stored.Revision);
                var scope = ToScope(stored.Value);
                var holder = await GetRecordAsync(HpdBaseChannelScope.Collection, ScopeRecordId(scope), cancellationToken)
                    .ConfigureAwait(false);
                if (holder is not null && HolderKey(holder.Value) == key)
                    batch.Delete(HpdBaseChannelScope.Collection, holder.Id, holder.Revision);
                // The session record before its holders: a key set in the session after this read fails the batch.
                sessionId = scope.SessionId;
                session = await GetRecordAsync(HpdBaseChannelSession.Collection, SessionRecordId(sessionId), cancellationToken)
                    .ConfigureAwait(false);
                if (session is not null && !await HasOtherHolderAsync(sessionId, key, cancellationToken).ConfigureAwait(false))
                    batch.Delete(HpdBaseChannelSession.Collection, session.Id, session.Revision);
                guarded = stored;
            }

            var failure = await CommitAsync(batch, cancellationToken).ConfigureAwait(false);
            if (failure is null)
                return;
            if (!await ChangedAsync(stored, cancellationToken).ConfigureAwait(false) &&
                !await ChangedAsync(guarded, cancellationToken).ConfigureAwait(false) &&
                (sessionId is null || !await SessionChangedAsync(sessionId, session, cancellationToken).ConfigureAwait(false)))
                failure.Throw();
        }
        throw Contended(key);
    }

    /// <inheritdoc />
    public async ValueTask<ChannelCheckpoint?> GetCheckpointAsync(ChannelKey key, CancellationToken cancellationToken = default)
    {
        var record = await ResolveAsync(key, cancellationToken).ConfigureAwait(false);
        return record is null ? null : ToCheckpoint(record.Value);
    }

    /// <inheritdoc />
    public async ValueTask SetCheckpointAsync(ChannelKey key, ChannelCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var target = await ResolveAsync(key, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"Channel key '{key}' is not stored. Open it with AgentRuntime.Channels.GetOrOpenAsync or " +
                    "AttachAsync before saving a checkpoint.");
            var updated = target.Value with
            {
                Cursor = checkpoint.Cursor.ToString(),
                AdapterState = checkpoint.AdapterState,
            };
            var replaced = await _session.Collection(HpdBaseChannelKey.Collection)
                .ReplaceAsync(target.Id, updated, target.Revision, cancellationToken).ConfigureAwait(false);
            if (replaced.TryGetValue(out _))
                return;
            if (replaced is not BaseFailure<BaseRecord<HpdBaseChannelKey>> { Status: OperationStatus.Conflict or OperationStatus.NotFound })
                replaced.RequireValue();
        }
        throw Contended(key);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<(ChannelKey Key, ChannelCheckpoint Checkpoint)> ListCheckpointsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        BaseQuery<HpdBaseChannelKey> query = _session.Collection(HpdBaseChannelKey.Collection).Query()
            .OrderBy(HpdBaseChannelKey.Fields.Kind)
            .ThenBy(HpdBaseChannelKey.Fields.Value)
            .Take(PageSize);
        while (true)
        {
            BasePage<BaseRecord<HpdBaseChannelKey>> page = (await query.PageAsync(cancellationToken).ConfigureAwait(false))
                .RequireValue();
            foreach (var record in page.Items)
            {
                if (!IsAlias(record.Value) && ToCheckpoint(record.Value) is { } checkpoint)
                    yield return (new ChannelKey(record.Value.Kind, record.Value.Value), checkpoint);
            }
            if (!page.Page.HasMore || string.IsNullOrWhiteSpace(page.Page.NextCursor))
                yield break;
            query = query.ContinueFrom(page.Page.NextCursor);
        }
    }

    // The key record for a key, or for the key an alias finds; null when neither is stored.
    private async ValueTask<BaseRecord<HpdBaseChannelKey>?> ResolveAsync(ChannelKey key, CancellationToken cancellationToken)
    {
        var record = await GetRecordAsync(HpdBaseChannelKey.Collection, KeyRecordId(key), cancellationToken)
            .ConfigureAwait(false);
        if (record is null || !IsAlias(record.Value))
            return record;
        var target = await GetRecordAsync(HpdBaseChannelKey.Collection, KeyRecordId(AliasTarget(record.Value)), cancellationToken)
            .ConfigureAwait(false);
        return target is null || IsAlias(target.Value) ? null : target;
    }

    // The holder of the scope, or of a scope of the other kind in its session; null when the scope is free.
    private async ValueTask<BaseRecord<HpdBaseChannelScope>?> FindHolderAsync(ChannelScope scope, CancellationToken cancellationToken)
    {
        var holder = await GetRecordAsync(HpdBaseChannelScope.Collection, ScopeRecordId(scope), cancellationToken)
            .ConfigureAwait(false);
        if (holder is not null)
            return holder;
        if (scope is ChannelScope.Thread)
            return await GetRecordAsync(
                HpdBaseChannelScope.Collection, ScopeRecordId(new ChannelScope.Session(scope.SessionId)), cancellationToken)
                .ConfigureAwait(false);
        // The session has no session holder, so any holder in it holds a thread of it.
        return (await _session.Collection(HpdBaseChannelScope.Collection).Query()
                .Where(HpdBaseChannelScope.Fields.SessionId, scope.SessionId)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false))
            .RequireValue();
    }

    // True when a key other than key holds a scope in the session.
    private async ValueTask<bool> HasOtherHolderAsync(string sessionId, ChannelKey key, CancellationToken cancellationToken)
    {
        BasePage<BaseRecord<HpdBaseChannelScope>> page = (await _session.Collection(HpdBaseChannelScope.Collection).Query()
                .Where(HpdBaseChannelScope.Fields.SessionId, sessionId)
                .Take(2)
                .PageAsync(cancellationToken).ConfigureAwait(false))
            .RequireValue();
        return page.Items.Any(record => HolderKey(record.Value) != key);
    }

    // True when the session record is no longer as seen: a key was set in the session, or its last key removed.
    private async ValueTask<bool> SessionChangedAsync(
        string sessionId,
        BaseRecord<HpdBaseChannelSession>? seen,
        CancellationToken cancellationToken)
    {
        var current = await GetRecordAsync(HpdBaseChannelSession.Collection, SessionRecordId(sessionId), cancellationToken)
            .ConfigureAwait(false);
        return seen is null ? current is not null : current is null || current.Revision != seen.Revision;
    }

    private async IAsyncEnumerable<BaseRecord<HpdBaseChannelKey>> QueryAliasesAsync(
        ChannelKey key,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        BaseQuery<HpdBaseChannelKey> query = _session.Collection(HpdBaseChannelKey.Collection).Query()
            .Where(HpdBaseChannelKey.Fields.AliasOfKind, key.Kind)
            .Where(HpdBaseChannelKey.Fields.AliasOfValue, key.Value)
            .OrderBy(HpdBaseChannelKey.Fields.Kind)
            .ThenBy(HpdBaseChannelKey.Fields.Value)
            .Take(PageSize);
        while (true)
        {
            BasePage<BaseRecord<HpdBaseChannelKey>> page = (await query.PageAsync(cancellationToken).ConfigureAwait(false))
                .RequireValue();
            foreach (var record in page.Items)
                yield return record;
            if (!page.Page.HasMore || string.IsNullOrWhiteSpace(page.Page.NextCursor))
                yield break;
            query = query.ContinueFrom(page.Page.NextCursor);
        }
    }

    private async ValueTask<BaseRecord<T>?> GetRecordAsync<T>(
        BaseCollection<T> collection,
        RecordId id,
        CancellationToken cancellationToken)
    {
        BaseResult<BaseRecord<T>> result = await _session.Collection(collection)
            .GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (result is BaseFailure<BaseRecord<T>> { Status: OperationStatus.NotFound })
            return null;
        return result.RequireValue();
    }

    // True when the record is gone or has another revision: a concurrent writer changed it.
    private async ValueTask<bool> ChangedAsync(BaseRecord<HpdBaseChannelKey> record, CancellationToken cancellationToken)
    {
        var current = await GetRecordAsync(HpdBaseChannelKey.Collection, record.Id, cancellationToken).ConfigureAwait(false);
        return current is null || current.Revision != record.Revision;
    }

    // Null when the batch committed; otherwise why it did not, for the caller to read the store again.
    private static async ValueTask<ExceptionDispatchInfo?> CommitAsync(BaseBatchBuilder batch, CancellationToken cancellationToken)
    {
        try
        {
            (await batch.CommitAsync(cancellationToken).ConfigureAwait(false))
                .RequireValue()
                .RequireCommitted();
            return null;
        }
        catch (Exception exception) when (exception is BaseOperationException or BaseBatchOutcomeException)
        {
            return ExceptionDispatchInfo.Capture(exception);
        }
    }

    private static bool IsAlias(HpdBaseChannelKey record) => record.AliasOfKind is not null;

    private static ChannelKey HolderKey(HpdBaseChannelScope record) => new(record.HolderKind, record.HolderValue);

    private static ChannelScope ToScope(HpdBaseChannelScope record) => record.ThreadId is null
        ? new ChannelScope.Session(record.SessionId)
        : new ChannelScope.Thread(new ThreadKey(record.SessionId, record.ThreadId));

    private static ChannelKey AliasTarget(HpdBaseChannelKey record) =>
        new(record.AliasOfKind!, record.AliasOfValue!);

    private static (string SessionId, string? ThreadId) Split(ChannelScope scope) => scope switch
    {
        ChannelScope.Session session => (session.SessionId, null),
        ChannelScope.Thread thread => (thread.Key.SessionId, thread.Key.ThreadId),
        _ => throw new ArgumentException(
            $"Channel scope '{scope.GetType().Name}' cannot be stored. Use ChannelScope.Session or " +
            "ChannelScope.Thread.", nameof(scope))
    };

    private static ChannelScope ToScope(HpdBaseChannelKey record)
    {
        var sessionId = record.SessionId
            ?? throw new InvalidDataException(
                $"Channel key '{record.Kind}:{record.Value}' is stored without a session. Remove the key with " +
                "RemoveAsync; its next open stores it again.");
        return record.ThreadId is null
            ? new ChannelScope.Session(sessionId)
            : new ChannelScope.Thread(new ThreadKey(sessionId, record.ThreadId));
    }

    private static ChannelCheckpoint? ToCheckpoint(HpdBaseChannelKey record)
    {
        if (record.Cursor is null)
            return null;
        return ThreadSetCursor.TryParse(record.Cursor, out var cursor)
            ? new ChannelCheckpoint(cursor, record.AdapterState)
            : throw new InvalidDataException(
                $"Channel key '{record.Kind}:{record.Value}' has a checkpoint cursor that is not a thread set cursor. " +
                "Save a new checkpoint for the key, or remove the key.");
    }

    private static InvalidOperationException Contended(ChannelKey key) =>
        new($"Channel key '{key}' kept changing under concurrent writers after {Attempts} attempts; retry the operation.");

    private static RecordId KeyRecordId(ChannelKey key) =>
        RecordId.Create(HashKey("channel-key", Prefixed(key.Kind) + key.Value));

    private static RecordId ScopeRecordId(ChannelScope scope) => scope switch
    {
        ChannelScope.Session session => RecordId.Create(HashKey("channel-scope", "session:" + Prefixed(session.SessionId))),
        ChannelScope.Thread thread => RecordId.Create(HashKey(
            "channel-scope", "thread:" + Prefixed(thread.Key.SessionId) + thread.Key.ThreadId)),
        _ => throw new ArgumentException(
            $"Channel scope '{scope.GetType().Name}' cannot be stored. Use ChannelScope.Session or " +
            "ChannelScope.Thread.", nameof(scope))
    };

    private static RecordId SessionRecordId(string sessionId) =>
        RecordId.Create(HashKey("channel-session", sessionId));

    // Length-prefixed, so no two pairs of values give the same identity.
    private static string Prefixed(string value) => $"{value.Length}:{value}";

    private static string HashKey(string kind, string value) =>
        kind + "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
