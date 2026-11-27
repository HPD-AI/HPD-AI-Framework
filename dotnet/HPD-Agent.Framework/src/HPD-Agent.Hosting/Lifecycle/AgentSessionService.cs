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
        var agent = _host.Agent;
        if (request?.AgentId is { Length: > 0 } agentId &&
            await agent.Definitions.GetAsync(agentId, cancellationToken).ConfigureAwait(false) is null)
            throw new KeyNotFoundException($"Agent definition '{agentId}' was not found.");

        var sessionId = string.IsNullOrWhiteSpace(request?.SessionId) ? Guid.NewGuid().ToString() : request!.SessionId!;
        var created = new Session(sessionId) { Store = Store };
        var main = created.CreateThread(request?.AgentId is { Length: > 0 } requested ? requested : agent.AgentId, "main");
        main.Name = "main";
        if (request?.Metadata is { } metadata)
        {
            foreach (var (key, value) in metadata)
                created.AddMetadata(key, value);
        }
        await Store.SaveSessionAsync(created, cancellationToken).ConfigureAwait(false);
        await Store.SaveInitialThreadAsync(sessionId, main, cancellationToken).ConfigureAwait(false);
        return ToDto(created);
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

        var session = await Store.UpdateSessionAsync(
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
        if (await Store.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is null)
            return false;
        await _host.Agent.DeleteSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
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
