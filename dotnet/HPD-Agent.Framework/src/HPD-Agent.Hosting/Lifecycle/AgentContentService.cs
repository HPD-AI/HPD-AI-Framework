using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

public sealed class AgentContentService : IAgentContentService
{
    private readonly HPDAgentHost _host;

    public AgentContentService(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<AgentServiceResult<ContentDto>> UploadContentAsync(
        string sessionId,
        string threadId,
        Stream content,
        string fileName,
        string? contentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentNullException.ThrowIfNull(content);

        var thread = new ThreadKey(sessionId, threadId);
        if (await _host.Store.GetThreadAsync(thread, cancellationToken) == null)
            return AgentServiceResult<ContentDto>.NotFoundWith(ThreadServiceErrorCodes.ThreadNotFound, $"Thread '{threadId}' was not found in session '{sessionId}'.");

        var stored = await _host.Runtime.Content.UploadAsync(thread, content, fileName, contentType, cancellationToken)
            .ConfigureAwait(false);
        return AgentServiceResult<ContentDto>.Success(ToDto(stored));
    }

    public async Task<AgentServiceResult<IReadOnlyList<ContentDto>>> ListContentAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);

        var thread = new ThreadKey(sessionId, threadId);
        if (await _host.Store.GetThreadAsync(thread, cancellationToken) == null)
            return AgentServiceResult<IReadOnlyList<ContentDto>>.NotFoundWith(ThreadServiceErrorCodes.ThreadNotFound, $"Thread '{threadId}' was not found in session '{sessionId}'.");

        var content = await _host.Runtime.Content.ListAsync(thread, cancellationToken).ConfigureAwait(false);
        return AgentServiceResult<IReadOnlyList<ContentDto>>.Success(content.Select(ToDto).ToList());
    }

    public async Task<AgentServiceResult<AgentContentDownload>> DownloadContentAsync(
        string sessionId,
        string threadId,
        string contentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);

        var thread = new ThreadKey(sessionId, threadId);
        if (await _host.Store.GetThreadAsync(thread, cancellationToken) == null)
            return AgentServiceResult<AgentContentDownload>.NotFoundWith(ThreadServiceErrorCodes.ThreadNotFound, $"Thread '{threadId}' was not found in session '{sessionId}'.");

        var file = await _host.Runtime.Content.DownloadAsync(thread, contentId, cancellationToken).ConfigureAwait(false);
        return file is null
            ? AgentServiceResult<AgentContentDownload>.NotFoundWith(ThreadServiceErrorCodes.ContentNotFound, $"Content '{contentId}' was not found in thread '{threadId}'.")
            : AgentServiceResult<AgentContentDownload>.Success(
                new AgentContentDownload(file.Data, file.Info.ContentType, file.Info.Name));
    }

    public async Task<AgentServiceResult> DeleteContentAsync(
        string sessionId,
        string threadId,
        string contentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);

        var thread = new ThreadKey(sessionId, threadId);
        if (await _host.Store.GetThreadAsync(thread, cancellationToken) == null)
            return AgentServiceResult.NotFoundWith(ThreadServiceErrorCodes.ThreadNotFound, $"Thread '{threadId}' was not found in session '{sessionId}'.");

        return await _host.Runtime.Content.DeleteAsync(thread, contentId, cancellationToken).ConfigureAwait(false)
            ? AgentServiceResult.Success
            : AgentServiceResult.NotFoundWith(ThreadServiceErrorCodes.ContentNotFound, $"Content '{contentId}' was not found in thread '{threadId}'.");
    }

    private static ContentDto ToDto(ContentInfo content) => new(
        content.Address.ContentId,
        content.Address.Version!,
        content.ContentType,
        content.SizeBytes,
        content.CreatedAt.ToString("O"));
}
