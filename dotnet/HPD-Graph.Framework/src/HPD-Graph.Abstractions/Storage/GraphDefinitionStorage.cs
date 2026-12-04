using HPD.Graph.Abstractions.Config;

namespace HPD.Graph.Abstractions.Storage;

public interface IGraphDefinitionStore : IGraphExecutionStore
{
    /// <summary>Gets whether stored graphs survive a process restart.</summary>
    GraphStorePersistenceCapability PersistenceCapability => GraphStorePersistenceCapability.Ephemeral;

    Task<StoredGraph?> LoadAsync(string graphId, CancellationToken ct = default);
    Task SaveAsync(StoredGraph graph, CancellationToken ct = default);

    /// <summary>Atomically saves <paramref name="graph"/> only when the store has no graph with its id.</summary>
    /// <returns>True when created; false when the id is taken.</returns>
    Task<bool> CreateAsync(StoredGraph graph, CancellationToken ct = default);

    /// <summary>
    /// Atomically saves <paramref name="graph"/> only when the stored graph still has
    /// <paramref name="expectedVersion"/> as its <see cref="StoredGraph.GraphVersion"/>.
    /// </summary>
    /// <returns>True when saved; false on a stale version or a missing graph.</returns>
    Task<bool> SaveIfUnchangedAsync(StoredGraph graph, string expectedVersion, CancellationToken ct = default);

    Task DeleteAsync(string graphId, CancellationToken ct = default);
    Task<IReadOnlyList<StoredGraphSummary>> ListAsync(CancellationToken ct = default);
}

/// <summary>Whether a store's data outlives the process.</summary>
public enum GraphStorePersistenceCapability
{
    /// <summary>Data is valid only for the current store lifetime.</summary>
    Ephemeral,

    /// <summary>Data can be read again after a process restart.</summary>
    RestartDurable
}

public sealed record StoredGraph
{
    public required string GraphId { get; init; }
    public required string Name { get; init; }
    public required string GraphVersion { get; init; }
    public required GraphConfig Config { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public string? Description { get; init; }
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();
}

public sealed record StoredGraphSummary
{
    public required string GraphId { get; init; }
    public required string Name { get; init; }
    public required string GraphVersion { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public string? Description { get; init; }
}
