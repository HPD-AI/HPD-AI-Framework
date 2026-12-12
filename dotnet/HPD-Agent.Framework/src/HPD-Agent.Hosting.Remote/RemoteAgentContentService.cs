using System.Net.Http.Headers;
using HPD.Agent.Client;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Thread content over <c>/sessions/{sessionId}/threads/{threadId}/content</c>.</summary>
internal sealed class RemoteAgentContentService(RemoteContext context) : IAgentContentService
{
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
        try
        {
            var created = await context.Transport.SendMultipartJsonAsync(
                    ContentPath(sessionId, threadId),
                    query: null,
                    content,
                    fieldName: "file",
                    fileName,
                    contentType ?? "application/octet-stream",
                    context.Info<ContentDto>(),
                    cancellationToken)
                .ConfigureAwait(false);
            return AgentServiceResult<ContentDto>.Success(created);
        }
        catch (HpdAgentApiException exception) when (RemoteFailure.TryDecode(exception) is { } failure)
        {
            return failure.ToResult<ContentDto>();
        }
    }

    public async Task<AgentServiceResult<IReadOnlyList<ContentDto>>> ListContentAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        var result = await context.SendAsync<List<ContentDto>>(
                HttpMethod.Get, ContentPath(sessionId, threadId), null, null, cancellationToken)
            .ConfigureAwait(false);
        return RemoteAgentThreadService.Widen(result);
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

        // The transport's byte reader drops the content type and file name, which the download carries in headers.
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            context.BuildUri($"{ContentPath(sessionId, threadId)}/{RemoteContext.Segment(contentId)}"));
        foreach (var header in context.Headers)
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        using var response = await context.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var exception = new HpdAgentApiException(response.StatusCode, body, CopyHeaders(response));
            return RemoteFailure.TryDecode(exception)?.ToResult<AgentContentDownload>() ?? throw exception;
        }

        var data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var disposition = response.Content.Headers.ContentDisposition;
        var fileName = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
        return AgentServiceResult<AgentContentDownload>.Success(new AgentContentDownload(
            data,
            response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream",
            fileName));
    }

    public Task<AgentServiceResult> DeleteContentAsync(
        string sessionId,
        string threadId,
        string contentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        return context.SendAsync(
            HttpMethod.Delete,
            $"{ContentPath(sessionId, threadId)}/{RemoteContext.Segment(contentId)}",
            null,
            null,
            cancellationToken);
    }

    private static string ContentPath(string sessionId, string threadId) =>
        RemoteAgentThreadService.ThreadPath(sessionId, threadId) + "/content";

    private static Dictionary<string, string[]> CopyHeaders(HttpResponseMessage response)
    {
        var result = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers.Concat(response.Content.Headers))
            result[header.Key] = header.Value.ToArray();
        return result;
    }
}
