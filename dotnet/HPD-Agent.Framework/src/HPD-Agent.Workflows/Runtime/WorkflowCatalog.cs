using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Core.Config;

namespace HPD.Agent.Workflows;

/// <summary>Where a workflow definition comes from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkflowDefinitionSource>))]
public enum WorkflowDefinitionSource
{
    /// <summary>Registered on the runtime builder. Read-only.</summary>
    Code,

    /// <summary>Saved in the workflow store. Editable.</summary>
    Stored
}

/// <summary>One workflow the runtime can run.</summary>
/// <param name="Id">The id passed to <c>RunWorkflowAsync</c>.</param>
/// <param name="Revision">
/// Changes whenever a stored workflow's graph changes. A run keeps the revision it started with.
/// </param>
/// <param name="Config">The graph. A step or agent that exists only in code is marked, not included.</param>
public sealed record WorkflowDefinition(
    string Id,
    WorkflowDefinitionSource Source,
    string Revision,
    GraphConfig Config)
{
    public string? Description { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

    /// <summary>Whether the workflow can be updated or deleted through <see cref="WorkflowDefinitions"/>.</summary>
    public bool IsEditable => Source == WorkflowDefinitionSource.Stored;
}

/// <summary>The runtime does not know the workflow.</summary>
public sealed class WorkflowNotFoundException(string workflowId)
    : KeyNotFoundException($"There is no workflow '{workflowId}'.")
{
    public string WorkflowId { get; } = workflowId;
}

/// <summary>The workflow cannot run as it is written, or names something the runtime does not have.</summary>
public sealed class WorkflowInvalidException(string workflowId, IReadOnlyList<string> errors)
    : InvalidOperationException(
        $"Workflow '{workflowId}' is not valid:{System.Environment.NewLine}- " +
        string.Join(System.Environment.NewLine + "- ", errors))
{
    public string WorkflowId { get; } = workflowId;

    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>The id is taken.</summary>
public sealed class WorkflowExistsException(string workflowId)
    : InvalidOperationException($"A workflow '{workflowId}' already exists.")
{
    public string WorkflowId { get; } = workflowId;
}

/// <summary>The workflow is registered in code, so it cannot be changed while the application runs.</summary>
public sealed class WorkflowReadOnlyException(string workflowId)
    : InvalidOperationException($"Workflow '{workflowId}' is registered in code and cannot be changed.")
{
    public string WorkflowId { get; } = workflowId;
}

/// <summary>The stored workflow is no longer the revision the caller read.</summary>
public sealed class WorkflowChangedException(string workflowId)
    : InvalidOperationException($"Workflow '{workflowId}' was changed by someone else.")
{
    public string WorkflowId { get; } = workflowId;
}

/// <summary>
/// The workflows a runtime knows: those registered in code, which are read-only, and those in the workflow store.
/// </summary>
public sealed class WorkflowDefinitions
{
    private readonly AgentRuntime _runtime;

    internal WorkflowDefinitions(AgentRuntime runtime) => _runtime = runtime;

    /// <summary>Lists every workflow, those registered in code first.</summary>
    public async Task<IReadOnlyList<WorkflowDefinition>> ListAsync(CancellationToken cancellationToken = default)
    {
        var feature = await FeatureAsync(cancellationToken).ConfigureAwait(false);
        var definitions = feature.CodeDefinitions().ToList();
        var reserved = definitions.Select(definition => definition.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var summary in await feature.Store.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!reserved.Contains(summary.GraphId) &&
                await feature.Store.LoadAsync(summary.GraphId, cancellationToken).ConfigureAwait(false) is { } stored)
                definitions.Add(Stored(stored));
        }

        return definitions;
    }

    /// <summary>Gets one workflow, or null when the runtime does not know the id.</summary>
    public async Task<WorkflowDefinition?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var feature = await FeatureAsync(cancellationToken).ConfigureAwait(false);
        if (feature.IsRegistered(id))
            return feature.CodeDefinitions().Single(definition => definition.Id == id);
        return AgentNodes.IsName(id) &&
               await feature.Store.LoadAsync(id, cancellationToken).ConfigureAwait(false) is { } stored
            ? Stored(stored)
            : null;
    }

    /// <summary>Returns what keeps a graph from being stored as the workflow <paramref name="id"/>.</summary>
    public async Task<IReadOnlyList<string>> ValidateAsync(
        string id,
        GraphConfig config,
        CancellationToken cancellationToken = default)
    {
        AgentNodes.RequireName(id, "Workflow id");
        ArgumentNullException.ThrowIfNull(config);
        var feature = await FeatureAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await feature.CheckStoredAsync(id, config, cancellationToken).ConfigureAwait(false);
            return [];
        }
        catch (WorkflowInvalidException invalid)
        {
            return invalid.Errors;
        }
    }

    /// <summary>Saves a new workflow.</summary>
    /// <exception cref="WorkflowInvalidException">The graph cannot run on this runtime.</exception>
    /// <exception cref="WorkflowExistsException">The id is taken.</exception>
    public async Task<WorkflowDefinition> CreateAsync(
        string id,
        GraphConfig config,
        string? description = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        AgentNodes.RequireName(id, "Workflow id");
        ArgumentNullException.ThrowIfNull(config);
        var feature = await FeatureAsync(cancellationToken).ConfigureAwait(false);
        if (feature.IsRegistered(id))
            throw new WorkflowReadOnlyException(id);
        await feature.CheckStoredAsync(id, config, cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var stored = new StoredGraph
        {
            GraphId = id,
            Name = string.IsNullOrWhiteSpace(config.Name) ? id : config.Name,
            GraphVersion = RevisionOf(config),
            Config = config,
            Description = description,
            Metadata = metadata is null ? new Dictionary<string, string>() : new Dictionary<string, string>(metadata),
            CreatedAt = now,
            UpdatedAt = now
        };
        if (!await feature.Store.CreateAsync(stored, cancellationToken).ConfigureAwait(false))
            throw new WorkflowExistsException(id);
        return Stored(stored);
    }

    /// <summary>
    /// Replaces a stored workflow. Runs already started finish with the revision they started with.
    /// </summary>
    /// <param name="expectedRevision">
    /// The revision as last read. When given, the update applies only if the stored workflow still has it.
    /// </param>
    /// <param name="description">The new description; null keeps the current one.</param>
    /// <param name="metadata">The new metadata; null keeps the current one.</param>
    /// <exception cref="WorkflowNotFoundException">The store has no workflow with this id.</exception>
    /// <exception cref="WorkflowChangedException">The stored workflow is not the expected revision.</exception>
    public async Task<WorkflowDefinition> UpdateAsync(
        string id,
        GraphConfig config,
        string? expectedRevision = null,
        string? description = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        AgentNodes.RequireName(id, "Workflow id");
        ArgumentNullException.ThrowIfNull(config);
        var feature = await FeatureAsync(cancellationToken).ConfigureAwait(false);
        if (feature.IsRegistered(id))
            throw new WorkflowReadOnlyException(id);
        var existing = await feature.Store.LoadAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowNotFoundException(id);
        if (expectedRevision is not null && RevisionOf(existing.Config) != expectedRevision)
            throw new WorkflowChangedException(id);
        await feature.CheckStoredAsync(id, config, cancellationToken).ConfigureAwait(false);

        var updated = existing with
        {
            Name = string.IsNullOrWhiteSpace(config.Name) ? id : config.Name,
            GraphVersion = RevisionOf(config),
            Config = config,
            Description = description ?? existing.Description,
            Metadata = metadata is null ? existing.Metadata : new Dictionary<string, string>(metadata),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        if (expectedRevision is null)
            await feature.Store.SaveAsync(updated, cancellationToken).ConfigureAwait(false);
        else if (!await feature.Store.SaveIfUnchangedAsync(updated, existing.GraphVersion, cancellationToken)
                     .ConfigureAwait(false))
            throw new WorkflowChangedException(id);
        await feature.RetireAsync(id, cancellationToken).ConfigureAwait(false);
        return Stored(updated);
    }

    /// <summary>
    /// Deletes a stored workflow. Runs already started finish. Returns false when the store has no workflow with
    /// this id.
    /// </summary>
    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        AgentNodes.RequireName(id, "Workflow id");
        var feature = await FeatureAsync(cancellationToken).ConfigureAwait(false);
        if (feature.IsRegistered(id))
            throw new WorkflowReadOnlyException(id);
        if (await feature.Store.LoadAsync(id, cancellationToken).ConfigureAwait(false) is null)
            return false;
        await feature.Store.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        await feature.RetireAsync(id, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private Task<WorkflowFeature> FeatureAsync(CancellationToken cancellationToken) =>
        _runtime.GetOrAddFeatureAsync(() => new WorkflowFeature(), cancellationToken);

    /// <summary>A revision follows the graph's content, so a definition edited in its store is a new one.</summary>
    internal static string RevisionOf(GraphConfig config) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(GraphConfigSerializer.SerializeConfig(config))))
            [..12];

    private static WorkflowDefinition Stored(StoredGraph stored) =>
        new(stored.GraphId, WorkflowDefinitionSource.Stored, RevisionOf(stored.Config), stored.Config)
        {
            Description = stored.Description,
            CreatedAt = stored.CreatedAt,
            UpdatedAt = stored.UpdatedAt,
            Metadata = stored.Metadata
        };
}
