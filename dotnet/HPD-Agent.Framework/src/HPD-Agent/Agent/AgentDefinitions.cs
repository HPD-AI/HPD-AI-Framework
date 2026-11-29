using HPD.Agent.Validation;

namespace HPD.Agent;

/// <summary>Where an agent definition comes from.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<AgentDefinitionSource>))]
public enum AgentDefinitionSource
{
    /// <summary>Declared in code: registered on the runtime builder or declared by a harness subagent. Read-only.</summary>
    Code,

    /// <summary>Saved in the agent store. Editable.</summary>
    Stored
}

/// <summary>One agent definition the runtime can run.</summary>
/// <param name="Id">The agent id passed to <c>RunAsync(agentId:)</c>.</param>
/// <param name="Source">Where the definition comes from.</param>
/// <param name="Config">A snapshot of the definition.</param>
/// <param name="Owner">
/// For code definitions, what declares it: <c>runtime</c> for an agent registered on the runtime builder, or the
/// harness capability that declares a subagent.
/// </param>
public sealed record AgentDefinitionInfo(
    string Id,
    AgentDefinitionSource Source,
    AgentConfig Config,
    string? Owner = null)
{
    /// <summary>When a stored definition was created; null for code definitions.</summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>When a stored definition was last saved; null for code definitions.</summary>
    public DateTime? UpdatedAt { get; init; }

    /// <summary>A stored definition's metadata; null for code definitions.</summary>
    public Dictionary<string, object>? Metadata { get; init; }

    /// <summary>Whether the definition can be updated or deleted through <see cref="AgentDefinitions"/>.</summary>
    public bool IsEditable => Source == AgentDefinitionSource.Stored;

    /// <summary>Whether this is the runtime's default agent, which runs inputs that name no agent.</summary>
    public bool IsDefault { get; init; }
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
                stored.Add(Stored(agent));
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
            ? Stored(stored)
            : null;
    }

    /// <summary>
    /// Returns the errors in a definition under the runtime's validation limits. The runtime writes and
    /// builds only definitions with no errors.
    /// </summary>
    public IReadOnlyList<string> Validate(AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return AgentConfigValidator.Validate(config, _catalog.ValidationLimits);
    }

    /// <summary>Saves a new stored definition.</summary>
    /// <exception cref="ValidationException">The definition is invalid under the runtime's limits.</exception>
    /// <exception cref="AgentDefinitionReadOnlyException">Code owns the id.</exception>
    /// <exception cref="AgentDefinitionExistsException">The store already has the id.</exception>
    public async Task<AgentDefinitionInfo> CreateAsync(
        string id,
        AgentConfig config,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(config);
        ThrowIfReserved(id);
        AgentConfigValidator.ValidateAndThrow(config, _catalog.ValidationLimits);

        var now = DateTime.UtcNow;
        var created = new StoredAgent
        {
            Id = id,
            Config = config.ToPortable(),
            CreatedAt = now,
            UpdatedAt = now,
            Metadata = metadata is null ? null : new Dictionary<string, object>(metadata)
        };
        if (!await _catalog.Store.CreateAsync(created, cancellationToken).ConfigureAwait(false))
            throw new AgentDefinitionExistsException(id);
        _catalog.Retire(id);
        return Stored(created);
    }

    /// <summary>Replaces a stored definition. The next run of the id builds from the new definition.</summary>
    /// <param name="id">The stored definition's id.</param>
    /// <param name="config">The new definition.</param>
    /// <param name="metadata">The metadata to store; null keeps the current metadata unless <paramref name="replaceMetadata"/>.</param>
    /// <param name="replaceMetadata">Store <paramref name="metadata"/> even when it is null.</param>
    /// <param name="expected">
    /// The definition as last read. When given, the update applies only if the stored definition is unchanged;
    /// otherwise <see cref="AgentStoreConcurrencyException"/> is thrown.
    /// </param>
    /// <param name="cancellationToken">Cancels the update.</param>
    /// <exception cref="ValidationException">The definition is invalid under the runtime's limits.</exception>
    /// <exception cref="AgentDefinitionReadOnlyException">Code owns the id.</exception>
    /// <exception cref="KeyNotFoundException">The store has no definition with this id.</exception>
    public async Task<AgentDefinitionInfo> UpdateAsync(
        string id,
        AgentConfig config,
        Dictionary<string, object>? metadata = null,
        bool replaceMetadata = false,
        AgentDefinitionInfo? expected = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(config);
        ThrowIfReserved(id);
        AgentConfigValidator.ValidateAndThrow(config, _catalog.ValidationLimits);
        var existing = await _catalog.Store.LoadAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Agent definition '{id}' was not found.");

        var updated = new StoredAgent
        {
            Id = id,
            Config = config.ToPortable(),
            CreatedAt = existing.CreatedAt,
            UpdatedAt = DateTime.UtcNow,
            Metadata = replaceMetadata || metadata is not null
                ? metadata is null ? null : new Dictionary<string, object>(metadata)
                : existing.Metadata
        };
        if (expected is null)
        {
            await _catalog.Store.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var expectedStored = new StoredAgent
            {
                Id = id,
                Config = expected.Config,
                CreatedAt = expected.CreatedAt ?? existing.CreatedAt,
                UpdatedAt = expected.UpdatedAt ?? existing.UpdatedAt,
                Metadata = expected.Metadata
            };
            if (!await _catalog.Store.SaveIfUnchangedAsync(updated, expectedStored, cancellationToken).ConfigureAwait(false))
                throw new AgentStoreConcurrencyException(id);
        }
        _catalog.Retire(id);
        return Stored(updated);
    }

    /// <summary>Deletes a stored definition. Returns false when the store has no definition with this id.</summary>
    /// <exception cref="AgentDefinitionReadOnlyException">Code owns the id.</exception>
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

    private static AgentDefinitionInfo Stored(StoredAgent agent) =>
        new(agent.Id, AgentDefinitionSource.Stored, agent.Config.ToPortable())
        {
            CreatedAt = agent.CreatedAt,
            UpdatedAt = agent.UpdatedAt,
            Metadata = agent.Metadata is null ? null : new Dictionary<string, object>(agent.Metadata)
        };

    private IEnumerable<AgentDefinitionInfo> CodeDefinitions()
    {
        // The default agent first, then every other code definition in id order.
        var definitions = _catalog.CodeDefinitions;
        foreach (var (id, config, owner) in definitions.Where(definition => definition.Id == _catalog.DefaultAgentId))
            yield return new AgentDefinitionInfo(id, AgentDefinitionSource.Code, AgentConfigCopies.PortablePart(config), owner)
            {
                IsDefault = true
            };
        foreach (var (id, config, owner) in definitions.Where(definition => definition.Id != _catalog.DefaultAgentId))
            yield return new AgentDefinitionInfo(id, AgentDefinitionSource.Code, AgentConfigCopies.PortablePart(config), owner);
    }

    private void ThrowIfReserved(string id)
    {
        if (_catalog.IsCodeOwned(id, out var owner))
            throw new AgentDefinitionReadOnlyException(id, owner);
    }
}
