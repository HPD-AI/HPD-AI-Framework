using System.Collections.Concurrent;

namespace HPD.Agent;

/// <summary>
/// The agents one runtime can run: its default agent, code-owned definitions declared by harnesses,
/// and definitions in the agent store. Every agent other than the default is built from its own
/// definition plus the runtime's composition, cached, and disposed with the runtime.
/// </summary>
internal sealed class AgentRuntimeCatalog : IAsyncDisposable
{
    private readonly Func<AgentConfig, string, CancellationToken, Task<Agent>> _build;
    private readonly IAgentStore _store;
    private readonly ConcurrentDictionary<string, CodeDefinition> _code = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<Agent>>> _instances = new(StringComparer.Ordinal);
    private readonly List<Lazy<Task<Agent>>> _retired = [];
    private Agent? _defaultAgent;
    private int _disposed;

    internal AgentRuntimeCatalog(
        IAgentStore store,
        Func<AgentConfig, string, CancellationToken, Task<Agent>> build,
        Validation.AgentConfigValidationLimits? validationLimits)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _build = build ?? throw new ArgumentNullException(nameof(build));
        ValidationLimits = validationLimits;
        Resolver = new CatalogResolver(this);
    }

    /// <summary>The limits every definition the runtime builds or writes is validated against.</summary>
    internal Validation.AgentConfigValidationLimits? ValidationLimits { get; }

    /// <summary>The resolver published to function contexts so subagents acquire through this runtime.</summary>
    internal IAgentRuntimeResolver Resolver { get; }

    internal string? DefaultAgentId { get; private set; }

    internal Agent? DefaultAgent => _defaultAgent;

    internal void SetDefaultAgent(Agent agent, string? agentId)
    {
        _defaultAgent = agent;
        DefaultAgentId = agentId;
    }

    /// <summary>
    /// Records a code-owned definition. The first declaration of an id wins; later declarations of the
    /// same id (for example a child declaring the harness subagents its parent already declared) are ignored.
    /// </summary>
    internal void RegisterCode(string agentId, AgentConfig config, string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(config);
        _code.TryAdd(agentId, new CodeDefinition(AgentConfigSnapshot.Create(config), owner));
    }

    internal bool IsCodeOwned(string agentId, out string owner)
    {
        if (_code.TryGetValue(agentId, out var definition))
        {
            owner = definition.Owner;
            return true;
        }
        owner = string.Empty;
        return false;
    }

    internal IReadOnlyList<(string Id, AgentConfig Config, string Owner)> CodeDefinitions =>
        _code.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => (entry.Key, entry.Value.Config, entry.Value.Owner))
            .ToList();

    internal IAgentStore Store => _store;

    /// <summary>The default agent and every agent built so far, including retired ones still finishing work.</summary>
    internal IEnumerable<Agent> LiveAgents
    {
        get
        {
            if (_defaultAgent is { } root)
                yield return root;
            List<Lazy<Task<Agent>>> built;
            lock (_retired) built = [.. _instances.Values, .. _retired];
            foreach (var lazy in built)
            {
                if (lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully)
                    yield return lazy.Value.Result;
            }
        }
    }

    /// <summary>
    /// Drops the cached instance for <paramref name="agentId"/> so the next run builds from the current
    /// definition. Runs already admitted keep the retired instance; it is disposed with the runtime.
    /// </summary>
    internal void Retire(string agentId)
    {
        if (_instances.TryRemove(agentId, out var retired))
            lock (_retired) _retired.Add(retired);
    }

    /// <summary>Returns the agent instance for <paramref name="agentId"/>, building it on first use.</summary>
    internal async Task<Agent> GetOrBuildAsync(string agentId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_defaultAgent is not null && string.Equals(agentId, DefaultAgentId, StringComparison.Ordinal))
            return _defaultAgent;

        var lazy = _instances.GetOrAdd(agentId, id => new Lazy<Task<Agent>>(
            () => BuildInstanceAsync(id),
            LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (lazy.IsValueCreated && lazy.Value.IsFaulted)
        {
            // A failed build is not cached; the next caller builds again.
            _instances.TryRemove(KeyValuePair.Create(agentId, lazy));
            throw;
        }
    }

    private async Task<Agent> BuildInstanceAsync(string agentId)
    {
        AgentConfig config;
        if (_code.TryGetValue(agentId, out var code))
        {
            config = AgentConfigSnapshot.Create(code.Config);
        }
        else
        {
            var stored = await _store.LoadAsync(agentId, CancellationToken.None).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Agent definition '{agentId}' was not found.");
            config = AgentConfigSnapshot.Create(stored.Config);
        }
        var agent = await _build(config, agentId, CancellationToken.None).ConfigureAwait(false);
        if (_defaultAgent is { } root)
            AgentEventRoutes.AttachCoordinator(agent.EventCoordinator, root.EventCoordinator);
        return agent;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        List<Lazy<Task<Agent>>> all;
        lock (_retired) all = [.. _instances.Values, .. _retired];
        foreach (var lazy in all)
        {
            if (!lazy.IsValueCreated)
                continue;
            try
            {
                var agent = await lazy.Value.ConfigureAwait(false);
                await agent.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // A failed build left nothing to dispose; other instances still dispose.
            }
        }
        _instances.Clear();
        lock (_retired) _retired.Clear();
    }

    private sealed record CodeDefinition(AgentConfig Config, string Owner);

    internal sealed class CatalogResolver(AgentRuntimeCatalog catalog) : IAgentRuntimeResolver
    {
        internal AgentRuntimeCatalog Catalog => catalog;

        public async Task<IAgentRuntimeLease> GetOrBuildAsync(
            string agentId,
            string sessionId,
            string threadId,
            CancellationToken cancellationToken = default) =>
            new Lease(await catalog.GetOrBuildAsync(agentId, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The catalog owns instances, so releasing a lease never disposes the agent.</summary>
    private sealed class Lease(Agent agent) : IAgentRuntimeLease
    {
        public Agent Agent { get; } = agent;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
