namespace HPD.Agent;

/// <summary>One downloaded content item: its metadata and bytes.</summary>
/// <param name="Info">The stored content's metadata.</param>
/// <param name="Data">The stored content's bytes.</param>
public sealed record AgentContentFile(ContentInfo Info, byte[] Data);

/// <summary>
/// The files users upload to a thread, kept in the runtime's content store under the thread's scope.
/// Deleting a session removes its content.
/// </summary>
public sealed class AgentContent
{
    private const string UploadKind = "upload";
    private readonly Agent _agent;

    internal AgentContent(Agent agent) =>
        _agent = agent ?? throw new ArgumentNullException(nameof(agent));

    private IContentStore Store => _agent.ContentStore
        ?? throw new InvalidOperationException("The agent has no content store.");

    /// <summary>Stores a new upload in the thread's scope.</summary>
    /// <param name="thread">The thread the upload belongs to.</param>
    /// <param name="content">The readable content stream.</param>
    /// <param name="fileName">The upload's file name.</param>
    /// <param name="contentType">The upload's media type; null stores <c>application/octet-stream</c>.</param>
    /// <param name="cancellationToken">Cancels the upload.</param>
    /// <returns>The stored content's metadata.</returns>
    public async Task<ContentInfo> UploadAsync(
        ThreadKey thread,
        Stream content,
        string fileName,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return await Store.WriteAsync(
            scope: Scope(thread),
            data: content,
            metadata: new ContentMetadata
            {
                ContentType = contentType ?? "application/octet-stream",
                Name = fileName,
                Origin = ContentSource.User,
                Tags = new Dictionary<string, string> { ["kind"] = UploadKind }
            },
            options: new ContentWriteOptions { Mode = ContentWriteMode.Create },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the thread's uploads.</summary>
    /// <param name="thread">The thread whose uploads are listed.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<IReadOnlyList<ContentInfo>> ListAsync(
        ThreadKey thread,
        CancellationToken cancellationToken = default) =>
        await Store.QueryAsync(
            scope: Scope(thread),
            query: new ContentQuery { Tags = new Dictionary<string, string> { ["kind"] = UploadKind } },
            cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <summary>Reads one content item in the thread's scope, or null when it does not exist.</summary>
    /// <param name="thread">The thread that owns the content.</param>
    /// <param name="contentId">The content identifier.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public async Task<AgentContentFile?> DownloadAsync(
        ThreadKey thread,
        string contentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        var info = await Store.StatAsync(new ContentAddress(Scope(thread), contentId), cancellationToken)
            .ConfigureAwait(false);
        if (info is null)
            return null;
        var data = await Store.ReadBytesAsync(info.Address, cancellationToken).ConfigureAwait(false);
        return data is null ? null : new AgentContentFile(info, data);
    }

    /// <summary>Deletes one content item in the thread's scope. Returns false when it does not exist.</summary>
    /// <param name="thread">The thread that owns the content.</param>
    /// <param name="contentId">The content identifier.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    public async Task<bool> DeleteAsync(
        ThreadKey thread,
        string contentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        var info = await Store.StatAsync(new ContentAddress(Scope(thread), contentId), cancellationToken)
            .ConfigureAwait(false);
        if (info is null)
            return false;
        await Store.DeleteAsync(info.Address, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static ContentScope Scope(ThreadKey thread)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId);
        return ContentScope.Create(ContentStoreScopes.ForThread(thread.SessionId, thread.ThreadId));
    }
}
