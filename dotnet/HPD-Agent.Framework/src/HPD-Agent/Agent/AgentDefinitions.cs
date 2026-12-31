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
/// <param name="Config">
/// The definition's portable part: an independent copy without process-local members, so it can always be
/// serialized, written to an agent store, or sent over HTTP.
/// </param>
/// <param name="ProcessLocal">
/// What the portable part leaves out: one description per live instance or delegate of a code definition, read
/// without running user code and without secret values. Empty for a stored definition.
/// </param>
public sealed record AgentDefinition(
    string Id,
    AgentDefinitionSource Source,
    AgentConfig Config,
    IReadOnlyList<ProcessLocalPart> ProcessLocal)
{
    /// <summary>When a stored definition was created; null for code definitions.</summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>When a stored definition was last saved; null for code definitions.</summary>
    public DateTime? UpdatedAt { get; init; }

    /// <summary>
    /// For a code definition, what declares it: <c>runtime</c> for an agent registered on the runtime builder, or the
    /// harness capability that declares a subagent. Null for a stored definition.
    /// </summary>
    public string? Owner { get; init; }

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
    public async Task<IReadOnlyList<AgentDefinition>> ListAsync(CancellationToken cancellationToken = default)
    {
        var code = CodeDefinitions().ToList();
        var reserved = code.Select(definition => definition.Id).ToHashSet(StringComparer.Ordinal);
        var stored = new List<AgentDefinition>();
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
    public async Task<AgentDefinition?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (CodeDefinitions().FirstOrDefault(definition => definition.Id == id) is { } code)
            return code;
        return await _catalog.Store.LoadAsync(id, cancellationToken).ConfigureAwait(false) is { } stored
            ? Stored(stored)
            : null;
    }

    /// <summary>
    /// Returns the errors that keep a definition from being stored: one
    /// <see cref="AgentDefinitionProcessLocalException.ErrorCode"/> error per process-local part, then the errors under
    /// the runtime's validation limits, then the mistakes against the runtime's composition
    /// (<see cref="AgentCompositionErrorCodes"/>). <see cref="CreateAsync"/> and <see cref="UpdateAsync"/> store only
    /// definitions with no errors. Validating reads no storage.
    /// </summary>
    public IReadOnlyList<string> Validate(AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var errors = AgentConfigCopies.ProcessLocalParts(config)
            .Select(AgentDefinitionProcessLocalException.Error)
            .ToList();
        errors.AddRange(AgentConfigValidator.Validate(config, _catalog.ValidationLimits, _catalog.Composition));
        return errors;
    }

    /// <summary>Saves a new stored definition.</summary>
    /// <exception cref="AgentDefinitionReadOnlyException">Code owns the id.</exception>
    /// <exception cref="AgentDefinitionProcessLocalException">The definition has process-local members.</exception>
    /// <exception cref="ValidationException">
    /// The definition is invalid under the runtime's limits or names a provider, harness, function, or middleware the
    /// runtime's composition does not have (<see cref="AgentCompositionErrorCodes"/>).
    /// </exception>
    /// <exception cref="AgentDefinitionExistsException">The store already has the id.</exception>
    public async Task<AgentDefinition> CreateAsync(
        string id,
        AgentConfig config,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(config);
        ThrowIfReserved(id);
        ThrowIfInvalid(id, config);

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
    /// <exception cref="AgentDefinitionReadOnlyException">Code owns the id.</exception>
    /// <exception cref="AgentDefinitionProcessLocalException">The definition has process-local members.</exception>
    /// <exception cref="ValidationException">
    /// The definition is invalid under the runtime's limits or names a provider, harness, function, or middleware the
    /// runtime's composition does not have (<see cref="AgentCompositionErrorCodes"/>).
    /// </exception>
    /// <exception cref="KeyNotFoundException">The store has no definition with this id.</exception>
    public async Task<AgentDefinition> UpdateAsync(
        string id,
        AgentConfig config,
        Dictionary<string, object>? metadata = null,
        bool replaceMetadata = false,
        AgentDefinition? expected = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(config);
        ThrowIfReserved(id);
        ThrowIfInvalid(id, config);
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

    private static AgentDefinition Stored(StoredAgent agent) =>
        new(agent.Id, AgentDefinitionSource.Stored, agent.Config.ToPortable(), [])
        {
            CreatedAt = agent.CreatedAt,
            UpdatedAt = agent.UpdatedAt,
            Metadata = agent.Metadata is null ? null : new Dictionary<string, object>(agent.Metadata)
        };

    private IEnumerable<AgentDefinition> CodeDefinitions()
    {
        // The default agent first, then every other code definition in id order.
        var definitions = _catalog.CodeDefinitions.Where(definition => !_catalog.IsHidden(definition.Id)).ToList();
        foreach (var definition in definitions.Where(definition => definition.Id == _catalog.DefaultAgentId))
            yield return Code(definition.Id, definition.Config, definition.Owner, isDefault: true);
        foreach (var definition in definitions.Where(definition => definition.Id != _catalog.DefaultAgentId))
            yield return Code(definition.Id, definition.Config, definition.Owner, isDefault: false);
    }

    // Reading a code definition never throws for its process-local members: Config is the portable part and
    // ProcessLocal describes what it leaves out.
    private static AgentDefinition Code(string id, AgentConfig config, string owner, bool isDefault) =>
        new(id,
            AgentDefinitionSource.Code,
            AgentConfigCopies.PortablePart(config),
            AgentConfigCopies.ProcessLocalParts(config).ToList())
        {
            Owner = owner,
            IsDefault = isDefault
        };

    private void ThrowIfInvalid(string agentId, AgentConfig config)
    {
        var parts = AgentConfigCopies.ProcessLocalParts(config).ToList();
        if (parts.Count > 0)
            throw new AgentDefinitionProcessLocalException(parts);
        AgentConfigValidator.ValidateAndThrow(config, _catalog.ValidationLimits, _catalog.Composition, agentId);
    }

    private void ThrowIfReserved(string id)
    {
        if (_catalog.IsCodeOwned(id, out var owner))
            throw new AgentDefinitionReadOnlyException(id, owner);
    }
}
