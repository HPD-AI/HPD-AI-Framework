namespace HPD.Agent;

/// <summary>Where an agent definition comes from.</summary>
public enum AgentDefinitionSource
{
    /// <summary>Declared in code: the builder's agent or a harness subagent. Read-only.</summary>
    Code,

    /// <summary>Saved in the agent store. Editable.</summary>
    Stored
}

/// <summary>One agent definition the runtime can run.</summary>
/// <param name="Id">The agent id passed to <c>RunAsync(agentId:)</c>.</param>
/// <param name="Source">Where the definition comes from.</param>
/// <param name="Config">A snapshot of the definition.</param>
/// <param name="Owner">For code definitions, what declares it: <c>default</c> or the harness capability.</param>
public sealed record AgentDefinitionInfo(
    string Id,
    AgentDefinitionSource Source,
    AgentConfig Config,
    string? Owner = null)
{
    /// <summary>Whether the definition can be updated or deleted through <see cref="AgentDefinitions"/>.</summary>
    public bool IsEditable => Source == AgentDefinitionSource.Stored;
}

/// <summary>
/// The agent definitions a runtime knows: code-owned definitions and the agent store.
/// Code ids are reserved; changing a stored definition retires its cached instance.
/// </summary>
public sealed class AgentDefinitions
{
    private readonly AgentRuntimeCatalog _catalog;

    internal AgentDefinitions(AgentRuntimeCatalog catalog) =>
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));

    /// <summary>Lists every definition, code-owned first.</summary>
    public async Task<IReadOnlyList<AgentDefinitionInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        var code = CodeDefinitions().ToList();
        var reserved = code.Select(definition => definition.Id).ToHashSet(StringComparer.Ordinal);
        var stored = new List<AgentDefinitionInfo>();
        foreach (var id in await _catalog.Store.ListIdsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reserved.Contains(id))
                continue;
            if (await _catalog.Store.LoadAsync(id, cancellationToken).ConfigureAwait(false) is { } agent)
                stored.Add(new AgentDefinitionInfo(id, AgentDefinitionSource.Stored, AgentConfigSnapshot.Create(agent.Config)));
        }
        return code.Concat(stored.OrderBy(definition => definition.Id, StringComparer.Ordinal)).ToList();
    }

    /// <summary>Gets one definition, or null when the runtime does not know the id.</summary>
    public async Task<AgentDefinitionInfo?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (CodeDefinitions().FirstOrDefault(definition => definition.Id == id) is { } code)
            return code;
        return await _catalog.Store.LoadAsync(id, cancellationToken).ConfigureAwait(false) is { } stored
            ? new AgentDefinitionInfo(id, AgentDefinitionSource.Stored, AgentConfigSnapshot.Create(stored.Config))
            : null;
    }

    /// <summary>Saves a new stored definition.</summary>
    /// <exception cref="InvalidOperationException">
    /// <c>definition_id_reserved</c> when code owns the id; <c>definition_exists</c> when the store already has it.
    /// </exception>
    public async Task<AgentDefinitionInfo> CreateAsync(
        string id,
        AgentConfig config,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(config);
        ThrowIfReserved(id);
        if (await _catalog.Store.LoadAsync(id, cancellationToken).ConfigureAwait(false) is not null)
            throw new InvalidOperationException($"definition_exists: agent definition '{id}' already exists.");

        var snapshot = AgentConfigSnapshot.Create(config);
        var now = DateTime.UtcNow;
        await _catalog.Store.SaveAsync(new StoredAgent
        {
            Id = id,
            Config = snapshot,
            CreatedAt = now,
            UpdatedAt = now
        }, cancellationToken).ConfigureAwait(false);
        _catalog.Retire(id);
        return new AgentDefinitionInfo(id, AgentDefinitionSource.Stored, AgentConfigSnapshot.Create(snapshot));
    }

    /// <summary>Replaces a stored definition. The next run of the id builds from the new definition.</summary>
    /// <exception cref="InvalidOperationException"><c>definition_id_reserved</c> for a code-owned id.</exception>
    /// <exception cref="KeyNotFoundException">The store has no definition with this id.</exception>
    public async Task<AgentDefinitionInfo> UpdateAsync(
        string id,
        AgentConfig config,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(config);
        ThrowIfReserved(id);
        var existing = await _catalog.Store.LoadAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Agent definition '{id}' was not found.");

        var snapshot = AgentConfigSnapshot.Create(config);
        await _catalog.Store.SaveAsync(new StoredAgent
        {
            Id = id,
            Config = snapshot,
            CreatedAt = existing.CreatedAt,
            UpdatedAt = DateTime.UtcNow,
            Metadata = existing.Metadata
        }, cancellationToken).ConfigureAwait(false);
        _catalog.Retire(id);
        return new AgentDefinitionInfo(id, AgentDefinitionSource.Stored, AgentConfigSnapshot.Create(snapshot));
    }

    /// <summary>Deletes a stored definition. Returns false when the store has no definition with this id.</summary>
    /// <exception cref="InvalidOperationException"><c>definition_id_reserved</c> for a code-owned id.</exception>
    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ThrowIfReserved(id);
        if (await _catalog.Store.LoadAsync(id, cancellationToken).ConfigureAwait(false) is null)
            return false;
        await _catalog.Store.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        _catalog.Retire(id);
        return true;
    }

    private IEnumerable<AgentDefinitionInfo> CodeDefinitions()
    {
        if (_catalog.DefaultAgent is { Config: { } defaultConfig } && _catalog.DefaultAgentId is { } defaultId)
            yield return new AgentDefinitionInfo(defaultId, AgentDefinitionSource.Code, AgentConfigSnapshot.Create(defaultConfig), "default");
        foreach (var (id, config, owner) in _catalog.CodeDefinitions)
        {
            if (id != _catalog.DefaultAgentId)
                yield return new AgentDefinitionInfo(id, AgentDefinitionSource.Code, AgentConfigSnapshot.Create(config), owner);
        }
    }

    private void ThrowIfReserved(string id)
    {
        if (id == _catalog.DefaultAgentId)
            throw new InvalidOperationException($"definition_id_reserved: '{id}' is the runtime's default agent.");
        if (_catalog.IsCodeOwned(id, out var owner))
            throw new InvalidOperationException($"definition_id_reserved: '{id}' is declared in code by '{owner}'.");
    }
}
