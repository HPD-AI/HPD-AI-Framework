using System.Text.Json;
using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>Where one run works. Runs it causes work there too, unless their agent or their session names a place.</summary>
/// <param name="SessionId">The session of the run.</param>
/// <param name="Follows">
/// Whether it is the session's place. If so, a run it causes in the same session takes the place the session has by then: background work that
/// is reported after the session moved must not bring its agent back.
/// </param>
internal sealed record RunPlace(string Environment, string? Sandbox, string? SessionId, bool Follows)
{
    // Not a middleware's state, but kept, forked and restored in the same way.
    private const string StateKey = "HPD.Agent.RunPlace";

    private static readonly SessionPlace s_default = new(EnvironmentPartNames.Default, EnvironmentPartNames.Default);

    /// <param name="agent">What the agent's definition says.</param>
    /// <param name="caller">Where the run works that caused this one.</param>
    internal static RunPlace Of(EnvironmentSettings? agent, RunPlace? caller, Session? session)
    {
        if (agent?.Name is not null || agent?.Sandbox is not null)
            return new(agent.Name ?? EnvironmentPartNames.Default, agent.Sandbox, session?.Id, Follows: false);
        if (caller is not null && (caller.SessionId == session?.Id ? !caller.Follows : session?.Place is null))
            return caller with { SessionId = session?.Id, Follows = false };
        return new(session?.Place?.Environment ?? EnvironmentPartNames.Default, session?.Place?.Sandbox, session?.Id, Follows: true);
    }

    /// <summary>Notes on the thread that it works here.</summary>
    /// <returns>Whether its agent worked in another place before, and has to be told.</returns>
    internal bool Enter(Thread thread)
    {
        var here = new SessionPlace(Environment, Sandbox ?? EnvironmentPartNames.Default);
        var last = thread.GetMiddlewareState(StateKey) is { } json
            ? JsonSerializer.Deserialize(json, SessionJsonContext.Combined.SessionPlace)
            : null;
        if (here == (last ?? s_default))
            return false;
        thread.SetMiddlewareState(StateKey, JsonSerializer.Serialize(here, SessionJsonContext.Combined.SessionPlace));
        return last is not null || thread.Messages.Any(static message => message.Role == Microsoft.Extensions.AI.ChatRole.Assistant);
    }
}
