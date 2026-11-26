using System.Collections.Concurrent;
using HPD.Agent;
using HPD.Events;
using HPD.Events.Core;

namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>
/// Abstract base class for managing <see cref="StoredAgent"/> definitions and
/// cached <see cref="Agent"/> instances.
/// </summary>
/// <remarks>
/// Responsibilities:
/// <list type="bullet">
///   <item>Agent definition CRUD (delegated to <see cref="IAgentStore"/>)</item>
///   <item><see cref="Agent"/> instance build, cache, and idle eviction (keyed by runtime scope)</item>
/// </list>
///
/// Unscoped agent instances are cached by <c>agentId</c>. Hosted runtime instances are cached
/// by <c>agentId/sessionId/threadId</c>, giving every selected agent/thread pair its own runtime queue.
/// Eviction is purely last-access based; <c>IsStreaming</c> is no longer tracked here.
/// </remarks>
public abstract class AgentManager : IAsyncDisposable
{
    private readonly IAgentStore _store;
    private readonly ConcurrentDictionary<string, AgentEntry> _agents = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _buildLocks = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _definitionLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _definitionVersions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, EventCoordinator> _runtimeEventHubs = new();
    private readonly ConcurrentDictionary<string, IDisposable> _runtimeGlobalEventBridges = new(StringComparer.Ordinal);
    private readonly EventCoordinator _globalEventHub = new();
    private readonly Timer _evictionTimer;
    private bool _disposed;

    protected AgentManager(IAgentStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _evictionTimer = new Timer(EvictIdleAgents, null,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// Store used for persisted agent definitions.
    /// </summary>
    protected IAgentStore AgentStore => _store;

    // ─── Definition CRUD ────────────────────────────────────────────────

    /// <summary>Create and persist a new agent definition.</summary>
    public async Task<StoredAgent> CreateDefinitionAsync(
        AgentConfig config,
        Dictionary<string, object>? metadata = null,
        string? agentId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var id = string.IsNullOrWhiteSpace(agentId)
            ? Guid.NewGuid().ToString()
            : agentId;
        if (await _store.LoadAsync(id, ct).ConfigureAwait(false) is not null)
            throw new InvalidOperationException($"Agent definition '{id}' already exists.");

        var stored = new StoredAgent
        {
            Id = id,
            Config = config,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Metadata = metadata
        };

        await _store.SaveAsync(stored, ct);
        return stored;
    }

    /// <summary>Load a stored agent definition by ID. Returns null if not found.</summary>
    public Task<StoredAgent?> GetDefinitionAsync(string agentId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return _store.LoadAsync(agentId, ct);
    }

    /// <summary>
    /// Determines whether this manager can resolve an agent with the supplied identity.
    /// Hosted default managers resolve only explicit stored definitions.
    /// </summary>
    public virtual async Task<bool> CanResolveAgentAsync(
        string agentId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return await _store.LoadAsync(agentId, ct).ConfigureAwait(false) is not null;
    }

    /// <summary>List all stored agent definitions.</summary>
    public async Task<IReadOnlyList<StoredAgent>> ListDefinitionsAsync(CancellationToken ct = default)
    {
        var ids = await _store.ListIdsAsync(ct);
        var result = new List<StoredAgent>(ids.Count);
        foreach (var id in ids)
        {
            var agent = await _store.LoadAsync(id, ct);
            if (agent != null)
                result.Add(agent);
        }
        return result;
    }

    /// <summary>
    /// Update an agent definition. Evicts the cached <see cref="Agent"/> instance immediately —
    /// the next stream request on any session builds a fresh instance from the updated definition.
    /// Active streams finish with their existing instance (they hold a reference).
    /// </summary>
    public async Task<StoredAgent> UpdateDefinitionAsync(
        string agentId,
        AgentConfig config,
        Dictionary<string, object>? metadata = null,
        bool replaceMetadata = false,
        CancellationToken ct = default) =>
        await UpdateDefinitionIfUnchangedAsync(agentId, null, config, metadata, replaceMetadata, ct)
            .ConfigureAwait(false);

    /// <summary>
    /// Replaces a definition only if the store still contains the exact expected definition.
    /// </summary>
    public async Task<StoredAgent> UpdateDefinitionIfUnchangedAsync(
        string agentId,
        StoredAgent? expected,
        AgentConfig config,
        Dictionary<string, object>? metadata = null,
        bool replaceMetadata = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(config);
        SemaphoreSlim definitionLock = _definitionLocks.GetOrAdd(
            agentId, static _ => new SemaphoreSlim(1, 1));
        await definitionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            StoredAgent current = await _store.LoadAsync(agentId, ct).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Agent '{agentId}' not found.");
            var proposal = new StoredAgent
            {
                Id = current.Id,
                Config = config,
                CreatedAt = current.CreatedAt,
                UpdatedAt = DateTime.UtcNow,
                Metadata = replaceMetadata ? metadata : current.Metadata,
            };
            StoredAgent compare = expected ?? current;
            if (!await _store.SaveIfUnchangedAsync(proposal, compare, ct).ConfigureAwait(false))
                throw new AgentStoreConcurrencyException(agentId);

            _definitionVersions.AddOrUpdate(agentId, 1, static (_, current) => current + 1);
            EvictAgent(agentId);
            return proposal;
        }
        finally
        {
            definitionLock.Release();
        }
    }

    /// <summary>
    /// Delete an agent definition and evict the cached instance.
    /// </summary>
    public async Task DeleteDefinitionAsync(string agentId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        await _store.DeleteAsync(agentId, ct);
        _definitionVersions.AddOrUpdate(agentId, 1, static (_, current) => current + 1);
        EvictAgent(agentId);
    }

    // ─── Instance access ─────────────────────────────────────────────────

    /// <summary>
    /// Get or build an <see cref="Agent"/> instance for the given agent ID.
    /// Uses async-safe per-agent locking to prevent duplicate builds.
    /// </summary>
    public virtual async Task<Agent> GetOrBuildAgentAsync(string agentId, CancellationToken ct = default)
        => await GetOrBuildAgentCoreAsync(agentId, agentId, ct).ConfigureAwait(false);

    /// <summary>
    /// Get or build a runtime instance for the selected agent and thread scope.
    /// </summary>
    public virtual async Task<Agent> GetOrBuildAgentRuntimeAsync(
        string agentId,
        string sessionId,
        string threadId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);

        return await GetOrBuildAgentCoreAsync(
            agentId,
            RuntimeCacheKey(agentId, sessionId, threadId),
            ct).ConfigureAwait(false);
    }

    private async Task<Agent> GetOrBuildAgentCoreAsync(
        string agentId,
        string cacheKey,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);

        while (true)
        {
            // Fast path
            if (_agents.TryGetValue(cacheKey, out var cached))
            {
                cached.LastAccessed = DateTime.UtcNow;
                return cached.Agent;
            }

            // Slow path: build with per-agent lock
            var buildLock = _buildLocks.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
            await buildLock.WaitAsync(ct);
            try
            {
                // Double-check after acquiring lock
                if (_agents.TryGetValue(cacheKey, out cached))
                {
                    cached.LastAccessed = DateTime.UtcNow;
                    return cached.Agent;
                }

                var definitionVersion = _definitionVersions.GetValueOrDefault(agentId);
                var agent = await BuildAgentAsync(agentId, ct);
                if (_definitionVersions.GetValueOrDefault(agentId) != definitionVersion)
                {
                    await agent.DisposeAsync().ConfigureAwait(false);
                    continue;
                }
                var liveEventHub = _runtimeEventHubs.GetOrAdd(cacheKey, static _ => new EventCoordinator());
                _runtimeGlobalEventBridges.GetOrAdd(cacheKey, _ => liveEventHub.ForwardTo(
                    _globalEventHub,
                    new EventForwardingOptions
                    {
                        Capacity = 4096,
                        FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait,
                        EventType = typeof(AgentEvent),
                        IncludeDerivedTypes = true
                    }));
                var liveEventBridge = agent.EventCoordinator.ForwardTo(
                    liveEventHub,
                    new EventForwardingOptions
                    {
                        Capacity = 4096,
                        FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait,
                        EventType = typeof(AgentEvent),
                        IncludeDerivedTypes = true
                    });
                _agents[cacheKey] = new AgentEntry(agent, liveEventBridge);
                return agent;
            }
            finally
            {
                buildLock.Release();
            }
        }
    }

    private static string RuntimeCacheKey(string agentId, string sessionId, string threadId) =>
        $"{agentId}::{sessionId}::{threadId}";

    /// <summary>
    /// Return the cached <see cref="Agent"/> instance for an agent ID without building.
    /// Returns null if not yet built or already evicted.
    /// </summary>
    public Agent? GetAgent(string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return _agents.TryGetValue(agentId, out var entry) ? entry.Agent : null;
    }

    /// <summary>
    /// Return the cached runtime <see cref="Agent"/> instance for an agent/thread scope without building.
    /// Hosted interactive responses must target this runtime cache because request waiters
    /// live on the thread runtime that emitted the request.
    /// </summary>
    public Agent? GetRuntimeAgent(string agentId, string sessionId, string threadId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        var cacheKey = RuntimeCacheKey(agentId, sessionId, threadId);
        return _agents.TryGetValue(cacheKey, out var entry) ? entry.Agent : null;
    }

    /// <summary>Pins a cached thread runtime against idle eviction for one hosted execution.</summary>
    public IDisposable PinRuntime(string agentId, string sessionId, string threadId)
    {
        var cacheKey = RuntimeCacheKey(agentId, sessionId, threadId);
        if (!_agents.TryGetValue(cacheKey, out var entry))
            throw new InvalidOperationException($"Runtime '{agentId}/{sessionId}/{threadId}' is not cached.");

        lock (entry.SyncRoot)
        {
            if (!_agents.TryGetValue(cacheKey, out var current) || !ReferenceEquals(current, entry))
                throw new InvalidOperationException($"Runtime '{agentId}/{sessionId}/{threadId}' was evicted before it could be pinned.");
            entry.PinCount++;
        }

        return new RuntimePin(entry);
    }

    /// <summary>
    /// Creates a live event inbox for an agent/thread runtime scope without constructing the
    /// runtime. Once that runtime exists, all of its agent events are forwarded into this hub;
    /// descendant events arrive through normal coordinator bubbling.
    /// </summary>
    /// <remarks>
    /// The session and thread identifiers form one complete key. Keyed delivery excludes threadless events and
    /// sibling branches; descendants require an explicit transitive hierarchy. Each origin retains its own route,
    /// delivery order, and journal cursor. <paramref name="options"/> controls mailbox capacity and backpressure.
    /// The caller owns and must asynchronously dispose the returned inbox; disposal stops observation only and
    /// does not stop the runtime or bubbling.
    /// </remarks>
    public DeliveryInbox<AgentEventDelivery> CreateRuntimeEventInbox(
        string agentId,
        string sessionId,
        string threadId,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread,
        EventInboxOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        if (hierarchy is < AgentEventHierarchy.ExactThread or > AgentEventHierarchy.ThreadAndDescendants)
            throw new ArgumentOutOfRangeException(nameof(hierarchy), hierarchy, "Unknown agent event hierarchy.");

        var cacheKey = RuntimeCacheKey(agentId, sessionId, threadId);
        var hub = _runtimeEventHubs.GetOrAdd(cacheKey, static _ => new EventCoordinator());
        return AgentEventRoutes.CreateDeliveryInbox(
            hub,
            new ThreadKey(sessionId, threadId),
            hierarchy,
            options);
    }

    /// <summary>
    /// Creates a bounded process-wide Agent event inbox. Runtimes constructed by this manager are
    /// bridged into the global hub without changing their scoped event routing or journal identity.
    /// </summary>
    public EventInbox<AgentEvent> CreateGlobalEventInbox(EventInboxOptions? options = null)
    {
        EventInboxOptions owned = (options ?? new EventInboxOptions
        {
            Capacity = 4096,
            FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait,
            IncludeDerivedTypes = true
        }) with { OwnerScope = EventOwnerScope.AllOwners };
        return _globalEventHub.CreateInbox<AgentEvent>(owned);
    }

    /// <summary>
    /// Seeds a definition with the exact <paramref name="agentId"/> into the store.
    /// Use this for synthesizing fallback definitions when no stored definition exists.
    /// </summary>
    protected async Task SeedDefinitionAsync(string agentId, AgentConfig config, CancellationToken ct = default)
    {
        var stored = new StoredAgent
        {
            Id = agentId,
            Config = config,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        await _store.SaveAsync(stored, ct);
    }

    // ─── Abstract ────────────────────────────────────────────────────────

    /// <summary>Platform-specific agent build logic.</summary>
    protected abstract Task<Agent> BuildAgentAsync(string agentId, CancellationToken ct);

    /// <summary>Idle eviction timeout from platform configuration.</summary>
    protected abstract TimeSpan GetIdleTimeout();

    // ─── Eviction ────────────────────────────────────────────────────────

    private void EvictAgent(string agentId)
    {
        if (_agents.TryRemove(agentId, out var exact))
            exact.Retire();

        var runtimePrefix = $"{agentId}::";
        foreach (var key in _agents.Keys.Where(k => k.StartsWith(runtimePrefix, StringComparison.Ordinal)).ToList())
            if (_agents.TryRemove(key, out var runtime))
                runtime.Retire();
    }

    private void EvictIdleAgents(object? state)
    {
        if (_disposed) return;
        var cutoff = DateTime.UtcNow - GetIdleTimeout();

        foreach (var kvp in _agents)
        {
            var entry = kvp.Value;
            lock (entry.SyncRoot)
            {
                if (entry.PinCount == 0 && entry.LastAccessed < cutoff &&
                    ((ICollection<KeyValuePair<string, AgentEntry>>)_agents)
                        .Remove(new KeyValuePair<string, AgentEntry>(kvp.Key, entry)))
                {
                    _ = entry.DisposeAsync().AsTask();
                }
            }
        }
    }

    /// <summary>Stops eviction and asynchronously disposes every cached agent and event hub.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _evictionTimer.Dispose();
        foreach (var entry in _agents.Values)
            await entry.DisposeAsync().ConfigureAwait(false);
        foreach (var hub in _runtimeEventHubs.Values)
            hub.Dispose();
        foreach (var bridge in _runtimeGlobalEventBridges.Values)
            bridge.Dispose();
        _globalEventHub.Dispose();
        foreach (var kvp in _buildLocks)
            kvp.Value.Dispose();
        _agents.Clear();
        _runtimeEventHubs.Clear();
        _runtimeGlobalEventBridges.Clear();
        _buildLocks.Clear();
    }

    private sealed class AgentEntry : IAsyncDisposable
    {
        public object SyncRoot { get; } = new();
        public Agent Agent { get; }
        public DateTime LastAccessed { get; set; }
        public int PinCount { get; set; }
        public bool Retired { get; private set; }
        private bool _disposeStarted;
        private readonly IDisposable? _liveEventBridge;

        public AgentEntry(Agent agent, IDisposable? liveEventBridge = null)
        {
            Agent = agent ?? throw new ArgumentNullException(nameof(agent));
            _liveEventBridge = liveEventBridge;
            LastAccessed = DateTime.UtcNow;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposeStarted) return;
            _disposeStarted = true;
            _liveEventBridge?.Dispose();
            await Agent.DisposeAsync().ConfigureAwait(false);
        }

        public void Retire()
        {
            lock (SyncRoot)
            {
                Retired = true;
                if (PinCount == 0)
                    _ = DisposeAsync();
            }
        }

        public void ReleasePin()
        {
            lock (SyncRoot)
            {
                if (PinCount <= 0)
                    throw new InvalidOperationException("Runtime pin count became unbalanced.");
                PinCount--;
                if (Retired && PinCount == 0)
                    _ = DisposeAsync();
            }
        }
    }

    private sealed class RuntimePin : IDisposable
    {
        private AgentEntry? _entry;

        public RuntimePin(AgentEntry entry) => _entry = entry;

        public void Dispose()
        {
            var entry = Interlocked.Exchange(ref _entry, null);
            if (entry is null)
                return;
            lock (entry.SyncRoot)
            {
                entry.ReleasePin();
            }
        }
    }
}
