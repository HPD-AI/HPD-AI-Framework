using System.Security.Cryptography;
using System.Text;
using HPD.Base;

namespace HPD.Graph.Base;

/// <summary>What Graph's stores do with their records: find, list, and change one only as it was when it was read.</summary>
internal sealed class BaseGraphRecords<T>(BaseCollectionSession<T> session, string what)
{
    private const int PageSize = 250;
    private const int MaximumAttempts = 20;

    /// <summary>The record id for a name made of <paramref name="parts"/>, which may be of any length and content.</summary>
    internal static RecordId Key(params ReadOnlySpan<string> parts) => RecordId.Create("graph_" + Hash(parts));

    internal static string Hash(params ReadOnlySpan<string> parts)
    {
        // One part is hashed as it is; more are told apart by their lengths.
        var text = new StringBuilder(parts.Length == 1 ? parts[0] : null);
        if (parts.Length > 1)
        {
            foreach (var part in parts)
                text.Append(part.Length).Append(':').Append(part);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    internal async Task<BaseRecord<T>?> FindAsync(RecordId id, CancellationToken ct)
    {
        var result = await session.GetAsync(id, ct).ConfigureAwait(false);
        if (result is BaseFailure<BaseRecord<T>> failure && failure.Status == OperationStatus.NotFound)
            return null;
        var record = result.RequireValue();
        return record.Redacted
            ? throw new InvalidOperationException($"{what} was redacted by Base policy.")
            : record;
    }

    internal async Task<List<BaseRecord<T>>> ListAsync(Func<BaseQuery<T>, BaseQuery<T>> shape, CancellationToken ct)
    {
        var records = new List<BaseRecord<T>>();
        var query = shape(session.Query()).Take(PageSize);
        while (true)
        {
            var page = (await query.PageAsync(ct).ConfigureAwait(false)).RequireValue();
            records.AddRange(page.Items);
            if (!page.Page.HasMore || string.IsNullOrWhiteSpace(page.Page.NextCursor))
                return records;
            query = query.ContinueFrom(page.Page.NextCursor);
        }
    }

    /// <summary>Writes the record, whatever was there.</summary>
    internal async Task PutAsync(RecordId id, T value, CancellationToken ct) =>
        (await session.UpsertAsync(id, value, value, cancellationToken: ct).ConfigureAwait(false)).RequireValue();

    /// <summary>
    /// Deletes the record; false when it was gone, or changed since <paramref name="revision"/> was read.
    /// </summary>
    internal async Task<bool> DeleteAsync(RecordId id, RevisionToken? revision, CancellationToken ct)
    {
        var deleted = await session.DeleteAsync(id, revision, cancellationToken: ct).ConfigureAwait(false);
        if (deleted is BaseFailure<DeleteResult> failure && failure.Status is OperationStatus.NotFound or OperationStatus.Conflict)
            return false;
        deleted.RequireValue();
        return true;
    }

    /// <summary>
    /// Reads the record, changes it, and writes it only if nobody else has since; reads again when somebody has. A
    /// change that returns null writes nothing. It is given null when there is no record.
    /// </summary>
    internal async Task<bool> ChangeAsync(RecordId id, Func<T?, T?> change, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaximumAttempts; attempt++)
        {
            var existing = await FindAsync(id, ct).ConfigureAwait(false);
            if (change(existing is null ? default : existing.Value) is not { } next)
                return false;
            var saved = existing is null
                ? await session.UpsertAsync(id, next, next, RecordUpsertExistenceCondition.CreateOnly, cancellationToken: ct)
                    .ConfigureAwait(false)
                : await session.UpsertAsync(
                    id, next, next, RecordUpsertExistenceCondition.UpdateOnly,
                    existing.Revision ?? throw new InvalidOperationException($"{what} has no Base revision."), ct)
                    .ConfigureAwait(false);
            if (saved is BaseFailure<BaseUpsertResult<T>> failure &&
                failure.Status is OperationStatus.Conflict or OperationStatus.NotFound)
                continue;
            saved.RequireValue();
            return true;
        }

        throw new InvalidOperationException($"{what} kept changing while it was being written.");
    }
}

/// <summary>Who Graph's stores of results act as.</summary>
public static class BaseGraphResults
{
    /// <summary>The principal a store of cached results, artifacts or snapshots opened from a session factory acts as.</summary>
    public static PrincipalContext StorePrincipal { get; } = new()
    {
        AuthenticationState = PrincipalAuthenticationState.System,
        SubjectKind = AccessSubjectKind.System,
        SubjectId = "hpd-graph-results",
    };
}
