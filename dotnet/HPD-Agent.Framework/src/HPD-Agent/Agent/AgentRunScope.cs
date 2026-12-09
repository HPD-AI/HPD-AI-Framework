using HPD.Agent.Channels;

namespace HPD.Agent;

/// <summary>
/// Where one run's events also belong, the labels they carry, and the channel the run answers. It belongs to an
/// execution, not to a thread, so a thread reused by later runs can sit beneath a different root each time. Child
/// agents inherit it.
/// </summary>
internal sealed record AgentRunScope(
    ThreadKey? EventRoot,
    IReadOnlyDictionary<string, string>? Labels,
    AgentRunChannel? Channel)
{
    internal static AgentRunScope? From(AgentRunOptions? options)
    {
        if (options is null)
            return null;
        if (options.EventRoot is { } root &&
            (string.IsNullOrWhiteSpace(root.SessionId) || string.IsNullOrWhiteSpace(root.ThreadId)))
            throw new ArgumentException("An event root names both a session and a thread.", nameof(options));
        var labels = options.Labels is { Count: > 0 } supplied
            ? supplied.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            : null;
        return options.EventRoot is null && labels is null && options.Channel is null
            ? null
            : new AgentRunScope(options.EventRoot, labels, options.Channel);
    }
}
