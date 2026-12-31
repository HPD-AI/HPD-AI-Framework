using System.Collections.Concurrent;

namespace HPD.Agent;

/// <summary>
/// The definitions one runtime runs and the agents it has built from them: code definitions (registered on the
/// runtime builder, declared by harness subagents, or carried by a subagent invocation) and definitions in the agent
/// store. Every agent is built from its own definition plus the runtime's shared parts on first use, cached, and
/// disposed with the runtime.
/// </summary>
internal sealed class AgentRuntimeCatalog : IAsyncDisposable
{
    /// <summary>The owner recorded for code agents registered on the runtime builder.</summary>
    internal const string RuntimeOwner = "runtime";

    private readonly Func<AgentConfig, string, string?, CancellationToken, Task<Agent>> _build;
    private readonly IAgentStore _store;
    private readonly ConcurrentDictionary<string, CodeDefinition> _code = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<Agent>>> _instances = new(StringComparer.Ordinal);
    private readonly List<Lazy<Task<Agent>>> _retired = [];
    private int _disposed;

    internal AgentRuntimeCatalog(
        IAgentStore store,
        Func<AgentConfig, string, string?, CancellationToken, Task<Agent>> build,
        Validation.AgentConfigValidationLimits? validationLimits,
        AgentRuntimeComposition composition)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _build = build ?? throw new ArgumentNullException(nameof(build));
        ValidationLimits = validationLimits;
        Composition = composition ?? throw new ArgumentNullException(nameof(composition));
        Resolver = new CatalogResolver(this);
    }

    /// <summary>The limits every definition the runtime builds or writes is validated against.</summary>
    internal Validation.AgentConfigValidationLimits? ValidationLimits { get; }

    /// <summary>The composition every definition the runtime builds or writes is checked against.</summary>
    internal AgentRuntimeComposition Composition { get; }

    /// <summary>The resolver published to function contexts so subagents acquire through this runtime.</summary>
    internal IAgentRuntimeResolver Resolver { get; }

    /// <summary>The runtime that owns this catalog.</summary>
    internal AgentRuntime? Runtime { get; set; }

    /// <summary>The code agent that runs inputs naming no agent, or null when the runtime has none.</summary>
    internal string? DefaultAgentId { get; set; }

    /// <summary>
    /// Records a code definition, copied with <see cref="AgentConfig.Clone"/> so its process-local parts are kept.
    /// The first declaration of an id wins; later declarations of the same id (for example a child declaring the
    /// harness subagents its parent already declared) are ignored.
    /// </summary>
    internal void RegisterCode(string agentId, AgentConfig config, string owner, string? sourceDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(config);
        _code.TryAdd(agentId, new CodeDefinition(config.Clone(), owner, sourceDirectory));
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

    internal async Task SetFeatureDefinitionAsync(
        string agentId,
        AgentConfig config,
        string owner,
        string? sourceDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(config);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ThrowIfOwnedByOther(agentId, owner);
        AgentInstanceBuilder.ResolveMcpDeclarations(config, agentId, sourceDirectory);
        Validation.AgentConfigValidator.ValidateAndThrow(config, ValidationLimits, Composition, agentId);
        if (await _store.LoadAsync(agentId, cancellationToken).ConfigureAwait(false) is not null)
            throw new AgentDefinitionExistsException(agentId);

        var definition = new CodeDefinition(config.Clone(), owner, sourceDirectory) { Hidden = true };
        _code.AddOrUpdate(agentId, definition, (_, existing) =>
        {
            ThrowIfOwnedByOther(agentId, owner);
            return definition;
        });
        Retire(agentId);
    }

    internal async ValueTask<bool> RemoveFeatureDefinitionAsync(string agentId, string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        if (!_code.TryGetValue(agentId, out var definition) || !definition.Hidden || definition.Owner != owner ||
            !_code.TryRemove(KeyValuePair.Create(agentId, definition)))
            return false;
        Retire(agentId);
        // A transferred chat client that no agent installed has no other owner left to dispose it.
        if (definition.Config.Clients.Chat?.Override is
                Providers.ClientOverride<Microsoft.Extensions.AI.IChatClient>.Transferred transfer && transfer.TryConsume())
            await transfer.Owner.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    private void ThrowIfOwnedByOther(string agentId, string owner)
    {
        if (_code.TryGetValue(agentId, out var existing) && (!existing.Hidden || existing.Owner != owner))
            throw new AgentDefinitionExistsException(agentId);
    }

    internal bool IsHidden(string agentId) => _code.TryGetValue(agentId, out var definition) && definition.Hidden;

    internal IReadOnlyList<(string Id, AgentConfig Config, string Owner)> CodeDefinitions =>
        _code.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => (entry.Key, entry.Value.Config, entry.Value.Owner))
            .ToList();

    internal IAgentStore Store => _store;

    /// <summary>An agent's definition as it is built, code and hidden ones included; null when unknown.</summary>
    internal async ValueTask<AgentConfig?> FindConfigAsync(string agentId, CancellationToken cancellationToken) =>
        _code.TryGetValue(agentId, out var code)
            ? code.Config
            : (await _store.LoadAsync(agentId, cancellationToken).ConfigureAwait(false))?.Config;

    /// <summary>Every agent built so far, including retired ones still finishing work.</summary>
    internal IEnumerable<Agent> LiveAgents
    {
        get
        {
            List<Lazy<Task<Agent>>> built;
            lock (_retired) built = [.. _instances.Values, .. _retired];
            foreach (var lazy in built)
            {
                if (lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully)
                    yield return lazy.Value.Result;
            }
        }
    }

    /// <summary>Whether an agent has been built for <paramref name="agentId"/> and is cached.</summary>
    internal bool IsBuilt(string agentId) =>
        _instances.TryGetValue(agentId, out var lazy) && lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully;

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
    /// <exception cref="KeyNotFoundException">The runtime does not know the agent.</exception>
    internal async Task<Agent> GetOrBuildAsync(string agentId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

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
        string? sourceDirectory = null;
        if (_code.TryGetValue(agentId, out var code))
        {
            config = code.Config.Clone();
            sourceDirectory = code.SourceDirectory;
        }
        else
        {
            var stored = await _store.LoadAsync(agentId, CancellationToken.None).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Agent definition '{agentId}' was not found.");
            config = stored.Config.Clone();
        }
        return await _build(config, agentId, sourceDirectory, CancellationToken.None).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        List<Lazy<Task<Agent>>> all;
        lock (_retired) all = [.. _instances.Values, .. _retired];
        var failures = new List<Exception>();
        foreach (var lazy in all)
        {
            if (!lazy.IsValueCreated)
                continue;
            Agent agent;
            try
            {
                agent = await lazy.Value.ConfigureAwait(false);
            }
            catch
            {
                // A failed build left nothing to dispose; other instances still dispose.
                continue;
            }
            try
            {
                await agent.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }
        _instances.Clear();
        lock (_retired) _retired.Clear();
        if (failures.Count > 0)
            throw new AggregateException("One or more agents failed to shut down.", failures);
    }

    private sealed record CodeDefinition(AgentConfig Config, string Owner, string? SourceDirectory)
    {
        // A feature's own definition: it runs like any other but is not listed.
        public bool Hidden { get; init; }
    }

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
