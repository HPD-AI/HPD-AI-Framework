namespace HPD.Environment.Runtime;

using HPD.Environment.Contracts;

/// <summary>Associates one session folder with its provider attachment.</summary>
internal sealed record WorkspaceFileStoreRegistration(
    EnvironmentFolderId RootId,
    EnvironmentFileStoreAttachment Attachment);

/// <summary>Routes logical file operations to the attachment for their root.</summary>
internal sealed class CompositeFileStore(
    IReadOnlyList<WorkspaceFileStoreRegistration> registrations)
    : IEnvironmentFileStore
{
    private readonly IReadOnlyDictionary<
        EnvironmentFolderId,
        WorkspaceFileStoreRegistration> _byRoot =
        registrations.ToDictionary(
            registration => registration.RootId);

    public ValueTask<EnvironmentFileInfo?> GetInfoAsync(
        EnvironmentPath path,
        CancellationToken cancellationToken = default) =>
        Resolve(path).GetInfoAsync(path, cancellationToken);

    public ValueTask<EnvironmentTextSnapshot?> ReadTextAsync(
        EnvironmentPath path,
        EnvironmentTextReadOptions options,
        CancellationToken cancellationToken = default) =>
        Resolve(path).ReadTextAsync(
            path,
            options,
            cancellationToken);

    public ValueTask<EnvironmentBinarySnapshot?> ReadBytesAsync(
        EnvironmentPath path,
        EnvironmentByteReadOptions options,
        CancellationToken cancellationToken = default) =>
        Resolve(path).ReadBytesAsync(
            path,
            options,
            cancellationToken);

    public ValueTask<EnvironmentMutationResult> WriteTextAsync(
        EnvironmentPath path,
        string content,
        EnvironmentWriteCondition condition,
        CancellationToken cancellationToken = default) =>
        Resolve(path).WriteTextAsync(
            path,
            content,
            condition,
            cancellationToken);

    public ValueTask<EnvironmentMutationResult> WriteBytesAsync(
        EnvironmentPath path,
        ReadOnlyMemory<byte> content,
        EnvironmentWriteCondition condition,
        CancellationToken cancellationToken = default) =>
        Resolve(path).WriteBytesAsync(
            path,
            content,
            condition,
            cancellationToken);

    public ValueTask<EnvironmentMutationResult> DeleteAsync(
        EnvironmentPath path,
        EnvironmentWriteCondition condition,
        CancellationToken cancellationToken = default) =>
        Resolve(path).DeleteAsync(
            path,
            condition,
            cancellationToken);

    public ValueTask CreateDirectoryAsync(
        EnvironmentPath path,
        CancellationToken cancellationToken = default) =>
        Resolve(path).CreateDirectoryAsync(
            path,
            cancellationToken);

    public ValueTask<EnvironmentListResultSet> ListAsync(
        EnvironmentPath directory,
        EnvironmentListOptions options,
        CancellationToken cancellationToken = default) =>
        Resolve(directory).ListAsync(
            directory,
            options,
            cancellationToken);

    public ValueTask<EnvironmentSearchResultSet> SearchTextAsync(
        EnvironmentSearchRequest request,
        CancellationToken cancellationToken = default) =>
        Resolve(request.Root).SearchTextAsync(
            request,
            cancellationToken);

    private IEnvironmentFileStore Resolve(EnvironmentPath path) =>
        (_byRoot.TryGetValue(path.RootId, out var registration)
            ? registration
            : throw new UnauthorizedAccessException(
                $"Folder '{path.RootId.Value}' is not available in this session."))
        .Attachment.Files;
}

/// <summary>Routes trusted execution-path mapping across all session roots.</summary>
internal sealed class CompositePathMapper(
    IReadOnlyList<WorkspaceFileStoreRegistration> registrations)
    : IEnvironmentPathMapper
{
    private readonly IReadOnlyDictionary<
        EnvironmentFolderId,
        WorkspaceFileStoreRegistration> _byRoot =
        registrations.ToDictionary(
            registration => registration.RootId);
    private readonly IReadOnlyList<WorkspaceFileStoreRegistration>
        _registrations = registrations;

    public EnvironmentExecutionPath ToExecutionPath(
        EnvironmentPath path) =>
        (_byRoot.TryGetValue(path.RootId, out var registration)
            ? registration
            : throw new UnauthorizedAccessException(
                $"Folder '{path.RootId.Value}' is not available in this session."))
        .Attachment.Paths.ToExecutionPath(path);

    public EnvironmentPath? TryFromExecutionPath(
        EnvironmentExecutionPath path)
    {
        foreach (WorkspaceFileStoreRegistration registration in
                 _registrations)
        {
            if (registration.Attachment.Paths
                    .TryFromExecutionPath(path) is { } logical)
            {
                return logical;
            }
        }
        return null;
    }

    public Uri ToExecutionFileUri(EnvironmentPath path) =>
        (_byRoot.TryGetValue(path.RootId, out var registration)
            ? registration
            : throw new UnauthorizedAccessException(
                $"Folder '{path.RootId.Value}' is not available in this session."))
        .Attachment.Paths.ToExecutionFileUri(path);

    public EnvironmentPath? TryFromExecutionFileUri(Uri uri)
    {
        foreach (WorkspaceFileStoreRegistration registration in
                 _registrations)
        {
            if (registration.Attachment.Paths
                    .TryFromExecutionFileUri(uri) is { } logical)
            {
                return logical;
            }
        }
        return null;
    }
}

/// <summary>Projection ownership retained by a composed sandbox session.</summary>
internal sealed record SandboxWorkspaceProjection(
    ResourceRef<ContentProjection> Projection,
    FinalizationPolicy FinalizationPolicy);
