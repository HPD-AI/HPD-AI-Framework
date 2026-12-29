using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

public sealed class AgentSessionService : IAgentSessionService
{
    private readonly HPDAgentHost _host;

    public AgentSessionService(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    private ISessionStore Store => _host.Store;

    public async Task<SessionDto> CreateSessionAsync(
        CreateSessionRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var metadata = request?.Metadata;
        if (!string.IsNullOrEmpty(request?.Title))
        {
            if (metadata?.ContainsKey(SessionDto.TitleMetadataKey) == true)
                throw new ArgumentException(TitleTwiceMessage, nameof(request));
            metadata = new Dictionary<string, object>(metadata ?? new Dictionary<string, object>(), StringComparer.Ordinal)
            {
                [SessionDto.TitleMetadataKey] = request.Title
            };
        }
        var sessionId = (await _host.Runtime.CreateSessionAsync(request?.SessionId, metadata, cancellationToken: cancellationToken)
            .ConfigureAwait(false)).SessionId;
        var session = await Store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Session '{sessionId}' not found after creation.");
        return ToDto(session);
    }

    public async Task<IReadOnlyList<SessionDto>> SearchSessionsAsync(
        SearchSessionsRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var sessions = await Store.SearchSessionsAsync(new SessionSearch
        {
            Metadata = request?.Metadata is null
                ? new(StringComparer.Ordinal)
                : new(request.Metadata, StringComparer.Ordinal),
            Skip = request?.Offset ?? 0,
            Take = request?.Limit ?? 50
        }, cancellationToken).ConfigureAwait(false);
        return sessions.Select(ToDto).ToList();
    }

    public async Task<SessionDto?> GetSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var session = await Store.LoadSessionAsync(sessionId, cancellationToken);
        return session == null ? null : ToDto(session);
    }

    public async Task<SessionDto?> UpdateSessionAsync(
        string sessionId,
        UpdateSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(request);

        IReadOnlyDictionary<string, object?> changes = request.Metadata ?? new Dictionary<string, object?>();
        if (request.Title is { } title)
        {
            if (changes.ContainsKey(SessionDto.TitleMetadataKey))
                throw new ArgumentException(TitleTwiceMessage, nameof(request));
            changes = new Dictionary<string, object?>(changes, StringComparer.Ordinal)
            {
                // An empty title removes it.
                [SessionDto.TitleMetadataKey] = title.Length == 0 ? null : title
            };
        }

        // One merge under the store's session lock: a concurrent update of other keys is kept.
        var session = await Store.UpdateSessionAsync(sessionId, changes, cancellationToken).ConfigureAwait(false);
        return session is null ? null : ToDto(session);
    }

    private const string TitleTwiceMessage =
        "Set the title with Title or the 'title' metadata key, not both.";

    public async Task<bool> DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (await Store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is null)
            return false;
        await _host.Runtime.DeleteSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static SessionDto ToDto(Session session)
    {
        var cleanedMetadata = session.Metadata
            .Where(kvp => kvp.Value != null)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

        return new SessionDto(
            session.Id,
            session.CreatedAt,
            session.LastActivity,
            cleanedMetadata,
            session.FirstThreadId);
    }
}
