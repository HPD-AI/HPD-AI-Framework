using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

public sealed class AgentSessionService : IAgentSessionService
{
    private readonly SessionManager _sessionManager;
    private readonly AgentManager _agentManager;
    private readonly string _defaultAgentId;

    /// <summary>Creates session lifecycle services with a stable default agent.</summary>
    public AgentSessionService(
        SessionManager sessionManager,
        AgentManager agentManager,
        string defaultAgentId = "default")
    {
        _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
        _agentManager = agentManager ?? throw new ArgumentNullException(nameof(agentManager));
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultAgentId);
        _defaultAgentId = defaultAgentId;
    }

    public async Task<SessionDto> CreateSessionAsync(
        CreateSessionRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var agentId = request?.AgentId ?? _defaultAgentId;
        if (!await _agentManager.CanResolveAgentAsync(agentId, cancellationToken).ConfigureAwait(false))
            throw new KeyNotFoundException($"Agent definition '{agentId}' was not found.");

        var (sessionId, _) = await _sessionManager.CreateSessionAsync(
            agentId,
            request?.SessionId,
            request?.Metadata,
            cancellationToken);

        var session = await _sessionManager.Store.LoadSessionAsync(sessionId, cancellationToken)
            ?? throw new InvalidOperationException($"Session '{sessionId}' not found after creation.");

        return ToDto(session);
    }

    public async Task<IReadOnlyList<SessionDto>> SearchSessionsAsync(
        SearchSessionsRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var sessions = await _sessionManager.Store.SearchSessionsAsync(new SessionSearch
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

        var session = await _sessionManager.Store.LoadSessionAsync(sessionId, cancellationToken);
        return session == null ? null : ToDto(session);
    }

    public async Task<SessionDto?> UpdateSessionAsync(
        string sessionId,
        UpdateSessionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(request);

        var session = await _sessionManager.Store.UpdateSessionAsync(
            sessionId,
            // JSON "metadata": null binds to null despite the non-nullable contract; treat it as no change.
            request.Metadata ?? new Dictionary<string, object?>(),
            cancellationToken).ConfigureAwait(false);
        return session is null ? null : ToDto(session);
    }

    public async Task<bool> DeleteSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        var session = await _sessionManager.Store.LoadSessionAsync(sessionId, cancellationToken);
        if (session == null)
            return false;

        await _sessionManager.Store.DeleteSessionAsync(sessionId, cancellationToken);
        _sessionManager.RemoveSession(sessionId);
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
            cleanedMetadata);
    }
}
