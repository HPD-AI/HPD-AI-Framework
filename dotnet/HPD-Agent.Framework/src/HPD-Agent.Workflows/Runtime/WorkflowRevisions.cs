using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Storage;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Workflows;

/// <summary>A compiled workflow held for one run, so that the agents it defines stay while the run needs them.</summary>
internal sealed class WorkflowLease(CompiledWorkflow workflow, Func<ValueTask>? release = null) : IAsyncDisposable
{
    private Func<ValueTask>? _release = release;

    public CompiledWorkflow Workflow => workflow;

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _release, null)?.Invoke() ?? default;
}

// The stored workflows of a runtime: compiled once per revision, and kept while a run uses the revision.
internal sealed partial class WorkflowFeature
{
    private sealed class LoadedRevision(CompiledWorkflow workflow)
    {
        public CompiledWorkflow Workflow { get; } = workflow;

        public int Users { get; set; }

        /// <summary>No new run takes this revision, so it goes when its last run ends.</summary>
        public bool Superseded { get; set; }
    }

    private readonly Dictionary<(string Id, string Revision), LoadedRevision> _revisions = new();
    private readonly SemaphoreSlim _revising = new(1, 1);
    private IGraphDefinitionStore? _store;

    public IGraphDefinitionStore Store =>
        _store ?? throw new InvalidOperationException("The runtime is not built.");

    /// <summary>Where runs are journaled: the workflow store, with each run's session id as its owner key.</summary>
    public IGraphJournalStore Journal => Store as IGraphJournalStore
        ?? throw new InvalidOperationException("The runtime is not built.");

    public void UseStore(IGraphDefinitionStore store)
    {
        if (_store is not null)
            throw new InvalidOperationException("The runtime already has a workflow store.");
        _store = store is IGraphJournalStore ? store : throw NotJournal(store);
    }

    private static ArgumentException NotJournal(IGraphDefinitionStore store) => new(
        $"A workflow store keeps the journals of runs, so it must implement {nameof(IGraphJournalStore)}; " +
        $"{store.GetType().Name} does not.", nameof(store));

    // The builder's store, then one registered with the application's services, then one in memory.
    private void ChooseStore(AgentRuntimeFeatureContext context)
    {
        _store ??= context.Services.GetService(typeof(IGraphDefinitionStore)) as IGraphDefinitionStore
            ?? new InMemoryGraphDefinitionStore();
        if (_store is not IGraphJournalStore)
            throw NotJournal(_store);
        if (context.SessionStore.PersistenceCapability == StorePersistenceCapability.RestartDurable &&
            (_store.PersistenceCapability != GraphStorePersistenceCapability.RestartDurable ||
             Journal.PersistenceCapability != GraphJournalPersistence.Durable))
        {
            context.LoggerFactory?.CreateLogger<WorkflowFeature>().LogWarning(
                "Sessions survive a restart but stored workflows do not. Give the runtime a durable workflow store.");
        }
    }

    public async Task<CompiledWorkflow> CheckStoredAsync(
        string id,
        GraphConfig config,
        CancellationToken cancellationToken,
        string? revision = null)
    {
        var context = _context ?? throw new InvalidOperationException("The runtime is not built.");
        HPD.Graph.Abstractions.Graph.Graph graph;
        try
        {
            graph = Compile(config);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new WorkflowInvalidException(id, [exception.Message]);
        }

        return await WorkflowCompiler.CheckAsync(
                id, graph, new Dictionary<string, AgentConfig>(), directories: null,
                revision ?? WorkflowDefinitions.RevisionOf(config), HandlerNames(), context, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The workflow a run uses: the one registered in code, or the store's current revision.</summary>
    public async Task<WorkflowLease> AcquireAsync(string id, CancellationToken cancellationToken)
    {
        if (_workflows.TryGetValue(id, out var registered))
            return new WorkflowLease(registered);

        await _revising.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stored = AgentNodes.IsName(id)
                ? await Store.LoadAsync(id, cancellationToken).ConfigureAwait(false)
                : null;
            if (stored is null)
            {
                await SupersedeAsync(id, current: null).ConfigureAwait(false);
                throw new WorkflowNotFoundException(id);
            }

            var revision = WorkflowDefinitions.RevisionOf(stored.Config);
            var loaded = await LoadAsync(id, revision, stored.Config, current: true, cancellationToken)
                .ConfigureAwait(false);
            await SupersedeAsync(id, revision).ConfigureAwait(false);
            loaded.Users++;
            return new WorkflowLease(loaded.Workflow, () => ReleaseAsync(id, revision));
        }
        finally
        {
            _revising.Release();
        }
    }

    // Called while holding _revising. A revision that is not the store's current one goes when its last run ends.
    private async Task<LoadedRevision> LoadAsync(
        string id,
        string revision,
        GraphConfig config,
        bool current,
        CancellationToken cancellationToken)
    {
        if (!_revisions.TryGetValue((id, revision), out var loaded))
        {
            var workflow = await CheckStoredAsync(id, config, cancellationToken, revision).ConfigureAwait(false);
            await WorkflowCompiler.RegisterAsync(workflow, _context!, cancellationToken).ConfigureAwait(false);
            _revisions[(id, revision)] = loaded = new LoadedRevision(workflow with
            {
                Stored = (revision, GraphConfigSerializer.SerializeConfig(config))
            }) { Superseded = !current };
        }
        else if (current)
        {
            loaded.Superseded = false;
        }

        return loaded;
    }

    /// <summary>Lets go of every revision of a workflow that no run is using.</summary>
    public async Task RetireAsync(string id, CancellationToken cancellationToken)
    {
        await _revising.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SupersedeAsync(id, current: null).ConfigureAwait(false);
        }
        finally
        {
            _revising.Release();
        }
    }

    private async Task SupersedeAsync(string id, string? current)
    {
        foreach (var (key, loaded) in _revisions.Where(entry => entry.Key.Id == id && entry.Key.Revision != current)
                     .ToList())
        {
            loaded.Superseded = true;
            if (loaded.Users == 0)
                await RemoveAsync(key, loaded).ConfigureAwait(false);
        }
    }

    private async ValueTask ReleaseAsync(string id, string revision)
    {
        await _revising.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_revisions.TryGetValue((id, revision), out var loaded) && --loaded.Users == 0 && loaded.Superseded)
                await RemoveAsync((id, revision), loaded).ConfigureAwait(false);
        }
        finally
        {
            _revising.Release();
        }
    }

    private async Task RemoveAsync((string Id, string Revision) key, LoadedRevision loaded)
    {
        _revisions.Remove(key);
        // A disposing runtime lets go of its agents itself.
        if (_disposed)
            return;
        foreach (var (agentId, _, _) in loaded.Workflow.Owned)
            await _context!.RemoveAgentAsync(agentId).ConfigureAwait(false);
    }

    public IEnumerable<WorkflowDefinition> CodeDefinitions()
    {
        var exporter = new GraphConfigExporter();
        return _workflows.Values
            .OrderBy(workflow => workflow.Id, StringComparer.Ordinal)
            .Select(workflow => new WorkflowDefinition(
                workflow.Id, WorkflowDefinitionSource.Code, "code", exporter.Export(workflow.Graph)));
    }

    /// <summary>The ids a run config may name: those the runtime has registered, and any stored one it does name.</summary>
    public async Task<IReadOnlySet<string>> KnownIdsAsync(
        string running,
        IReadOnlyList<IAgentFeatureRunConfig>? runConfigs,
        CancellationToken cancellationToken)
    {
        var known = _workflows.Keys.Where(AgentNodes.IsName).ToHashSet(StringComparer.Ordinal);
        known.Add(running);
        foreach (var id in (runConfigs ?? []).OfType<WorkflowRunConfig>().Select(config => config.Workflow.Id))
        {
            if (id is not null && !known.Contains(id) && AgentNodes.IsName(id) &&
                await Store.LoadAsync(id, cancellationToken).ConfigureAwait(false) is not null)
                known.Add(id);
        }

        return known;
    }
}
