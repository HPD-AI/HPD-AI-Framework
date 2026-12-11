using System.Security.Cryptography;
using System.Text;
using HPD.Base;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Abstractions.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HPD.Agent.Workflows.HpdBase;

/// <summary>Keeps saved workflows, and the journals of their runs, in HPD Base collections.</summary>
public sealed partial class HpdBaseWorkflowStore : IGraphDefinitionStore
{
    private const int PageSize = 250;
    private static readonly PrincipalContext StorePrincipal = new()
    {
        AuthenticationState = PrincipalAuthenticationState.System,
        SubjectKind = AccessSubjectKind.System,
        SubjectId = "hpd-agent-stores",
    };

    private readonly BaseSession _session;

    public HpdBaseWorkflowStore(IBaseSessionFactory sessions)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        _session = sessions.For(StorePrincipal);
    }

    public GraphStorePersistenceCapability PersistenceCapability => GraphStorePersistenceCapability.RestartDurable;

    private BaseCollectionSession<HpdBaseWorkflowDefinition> Collection =>
        _session.Collection(HpdBaseWorkflowDefinition.Collection);

    public async Task<StoredGraph?> LoadAsync(string graphId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(graphId);
        return await FindAsync(graphId, ct).ConfigureAwait(false) is { } record
            ? Read(record.Value.Payload, graphId)
            : null;
    }

    public async Task SaveAsync(StoredGraph graph, CancellationToken ct = default)
    {
        var definition = ToDefinition(graph);
        (await Collection.UpsertAsync(Key(graph.GraphId), definition, definition, cancellationToken: ct)
            .ConfigureAwait(false)).RequireValue();
    }

    public async Task<bool> CreateAsync(StoredGraph graph, CancellationToken ct = default)
    {
        var definition = ToDefinition(graph);
        var saved = await Collection.UpsertAsync(
            Key(graph.GraphId), definition, definition, RecordUpsertExistenceCondition.CreateOnly,
            cancellationToken: ct).ConfigureAwait(false);
        if (saved is BaseFailure<BaseUpsertResult<HpdBaseWorkflowDefinition>> failure &&
            failure.Status == OperationStatus.Conflict)
            return false;
        saved.RequireValue();
        return true;
    }

    public async Task<bool> SaveIfUnchangedAsync(
        StoredGraph graph,
        string expectedVersion,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expectedVersion);
        var definition = ToDefinition(graph);
        if (await FindAsync(graph.GraphId, ct).ConfigureAwait(false) is not { } current ||
            current.Value.Version != expectedVersion)
            return false;
        if (current.Revision is not { } revision)
            throw new InvalidOperationException($"Stored workflow '{graph.GraphId}' has no Base revision authority.");

        // The record's revision makes the check and the write one step.
        var saved = await Collection.UpsertAsync(
            Key(graph.GraphId), definition, definition, RecordUpsertExistenceCondition.UpdateOnly, revision, ct)
            .ConfigureAwait(false);
        if (saved is BaseFailure<BaseUpsertResult<HpdBaseWorkflowDefinition>> failure &&
            failure.Status is OperationStatus.Conflict or OperationStatus.NotFound)
            return false;
        saved.RequireValue();
        return true;
    }

    public async Task DeleteAsync(string graphId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(graphId);
        if (await FindAsync(graphId, ct).ConfigureAwait(false) is null)
            return;
        await Collection.DeleteAsync(Key(graphId), cancellationToken: ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StoredGraphSummary>> ListAsync(CancellationToken ct = default)
    {
        var summaries = new List<StoredGraphSummary>();
        var query = Collection.Query().OrderBy(HpdBaseWorkflowDefinition.Fields.WorkflowId).Take(PageSize);
        while (true)
        {
            var page = (await query.PageAsync(ct).ConfigureAwait(false)).RequireValue();
            foreach (var item in page.Items)
            {
                var graph = Read(item.Value.Payload, item.Value.WorkflowId);
                summaries.Add(new StoredGraphSummary
                {
                    GraphId = graph.GraphId,
                    Name = graph.Name,
                    GraphVersion = graph.GraphVersion,
                    CreatedAt = graph.CreatedAt,
                    UpdatedAt = graph.UpdatedAt,
                    Description = graph.Description
                });
            }

            if (!page.Page.HasMore || string.IsNullOrWhiteSpace(page.Page.NextCursor))
                return summaries;
            query = query.ContinueFrom(page.Page.NextCursor);
        }
    }

    private async Task<BaseRecord<HpdBaseWorkflowDefinition>?> FindAsync(string graphId, CancellationToken ct)
    {
        var result = await Collection.GetAsync(Key(graphId), ct).ConfigureAwait(false);
        if (result is BaseFailure<BaseRecord<HpdBaseWorkflowDefinition>> failure &&
            failure.Status == OperationStatus.NotFound)
            return null;
        var record = result.RequireValue();
        return record.Redacted
            ? throw new InvalidOperationException($"Stored workflow '{graphId}' was redacted by Base policy.")
            : record;
    }

    private static StoredGraph Read(string payload, string graphId) =>
        GraphConfigSerializer.DeserializeStoredGraph(payload)
        ?? throw new InvalidDataException($"Stored workflow '{graphId}' is empty.");

    private static RecordId Key(string graphId) => RecordId.Create(
        "workflow_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(graphId))));

    private static HpdBaseWorkflowDefinition ToDefinition(StoredGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentException.ThrowIfNullOrWhiteSpace(graph.GraphId);
        return new HpdBaseWorkflowDefinition
        {
            WorkflowId = graph.GraphId,
            Version = graph.GraphVersion,
            Payload = GraphConfigSerializer.SerializeStoredGraph(graph),
            UpdatedAt = graph.UpdatedAt.ToUniversalTime()
        };
    }
}

/// <summary>Registration for the HPD Base-backed workflow store.</summary>
public static class HpdBaseWorkflowStoreExtensions
{
    /// <summary>Adds the workflow collection to the HPD Base application graph.</summary>
    public static HPDBaseBuilder AddHpdWorkflowStore(this HPDBaseBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .AddCollection(HpdBaseWorkflowDefinition.Collection)
            .AddCollection(HpdBaseWorkflowRun.Collection)
            .AddCollection(HpdBaseWorkflowJob.Collection);
    }

    /// <summary>
    /// Registers the HPD Base-backed workflow store, which a hosted runtime takes as it does a session store.
    /// </summary>
    public static IServiceCollection AddHpdBaseWorkflowStore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IGraphDefinitionStore, HpdBaseWorkflowStore>();
        return services;
    }
}
