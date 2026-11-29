namespace HPD.Agent;

/// <summary>
/// Optional package-owned agent features that participate in every agent build. A package registers an activator
/// once (from a module initializer); the runtime runs every activator for each agent it builds, so the feature is
/// derived from each definition.
/// </summary>
internal static class AgentFeatureActivatorRegistry
{
    private static readonly object s_lock = new();
    private static readonly Dictionary<string, Action<AgentInstanceBuilder>> s_activators =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Registers a named build activator. Later registrations with the same name replace earlier ones.
    /// </summary>
    internal static void Register(string name, Action<AgentInstanceBuilder> activate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(activate);

        lock (s_lock)
        {
            s_activators[name] = activate;
        }
    }

    internal static Action<AgentInstanceBuilder>[] Snapshot()
    {
        lock (s_lock)
        {
            return s_activators.Values.ToArray();
        }
    }

    internal static void ClearForTesting()
    {
        lock (s_lock)
        {
            s_activators.Clear();
        }
    }
}
