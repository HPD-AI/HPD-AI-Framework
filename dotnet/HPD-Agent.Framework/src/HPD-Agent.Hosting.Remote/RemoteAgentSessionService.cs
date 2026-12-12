using System.Net;
using HPD.Agent.Client;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>
/// Sessions over <c>/sessions</c>. Like the in-process service, a missing session is <c>null</c> or <c>false</c>, and a
/// session the server refuses to create or change throws: a 400 surfaces as <see cref="HpdAgentApiException"/>.
/// </summary>
internal sealed class RemoteAgentSessionService(RemoteContext context) : IAgentSessionService
{
    public async Task<SessionDto> CreateSessionAsync(
        CreateSessionRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await context.Transport.SendJsonAsync(
                    HttpMethod.Post,
                    "/sessions",
                    query: null,
                    request is null ? null : context.Body(request),
                    replaySafe: false,
                    context.Info<SessionDto>(),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HpdAgentApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            throw new KeyNotFoundException(exception.ProblemMessage ?? "The session could not be created.", exception);
        }
    }

    public async Task<IReadOnlyList<SessionDto>> SearchSessionsAsync(
        SearchSessionsRequest? request = null,
        CancellationToken cancellationToken = default) =>
        request is null
            ? await context.Transport.SendJsonAsync(
                    HttpMethod.Get, "/sessions", query: null, body: null, replaySafe: false,
                    context.Info<List<SessionDto>>(), cancellationToken)
                .ConfigureAwait(false)
            : await context.Transport.SendJsonAsync(
                    HttpMethod.Post, "/sessions/search", query: null, context.Body(request), replaySafe: true,
                    context.Info<List<SessionDto>>(), cancellationToken)
                .ConfigureAwait(false);

    public Task<SessionDto?> GetSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return context.Transport.SendJsonOrDefaultAsync(
            HttpMethod.Get,
            $"/sessions/{RemoteContext.Segment(sessionId)}",
            query: null,
            context.Info<SessionDto>(),
            cancellationToken);
    }

    public async Task<SessionDto?> UpdateSessionAsync(
        string sessionId,
        UpdateSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return await context.Transport.SendJsonAsync(
                    HttpMethod.Patch,
                    $"/sessions/{RemoteContext.Segment(sessionId)}",
                    query: null,
                    context.Body(request),
                    replaySafe: false,
                    context.Info<SessionDto>(),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HpdAgentApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<bool> DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        try
        {
            await context.Transport.SendAsync(
                    HttpMethod.Delete,
                    $"/sessions/{RemoteContext.Segment(sessionId)}",
                    query: null,
                    body: null,
                    replaySafe: false,
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (HpdAgentApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }
}
