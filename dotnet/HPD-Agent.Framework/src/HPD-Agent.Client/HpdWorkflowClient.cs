using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.Client;

/// <summary>A workflow of a hosted runtime.</summary>
/// <param name="Source"><c>Code</c>, which is read-only, or <c>Stored</c>.</param>
/// <param name="Config">The graph in the form a workflow file is written in.</param>
public sealed record HpdWorkflow(string Id, string Source, string Revision, bool IsEditable, JsonElement Config)
{
    public string? Description { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Where to watch and answer a run: the routes of its root thread.</summary>
public sealed record HpdWorkflowRunAccepted(string RunId, string SessionId, string RootThreadId);

/// <summary>A run and where it has got to.</summary>
/// <param name="State"><c>Running</c>, <c>Unfinished</c>, <c>Succeeded</c>, <c>Failed</c>, or <c>Cancelled</c>.</param>
public sealed record HpdWorkflowRun(
    string RunId,
    string WorkflowId,
    string SessionId,
    string RootThreadId,
    string State)
{
    public string? Output { get; init; }
    public string? Error { get; init; }
}

public sealed record HpdWorkflowRunOptions
{
    public string? SessionId { get; init; }
    public bool Queued { get; init; }

    /// <summary>The earliest time to run. A run with one is queued.</summary>
    public DateTimeOffset? DueAt { get; init; }

    /// <summary>A run with one is queued, and the same key gives the same run.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary><c>[{ "node"?, "run": { run config }, "subAgents"?, "clientInheritance"? }]</c>.</summary>
    public JsonElement? RunConfigs { get; init; }
}

internal sealed record HpdWorkflowChange(JsonElement Config)
{
    public string? Id { get; init; }
    public string? ExpectedRevision { get; init; }
    public string? Description { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

internal sealed record HpdWorkflowStart(
    string Input,
    string? SessionId,
    bool Queued,
    DateTimeOffset? DueAt,
    JsonElement? RunConfigs);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HpdWorkflow))]
[JsonSerializable(typeof(List<HpdWorkflow>))]
[JsonSerializable(typeof(HpdWorkflowRunAccepted))]
[JsonSerializable(typeof(HpdWorkflowRun))]
[JsonSerializable(typeof(List<HpdWorkflowRun>))]
[JsonSerializable(typeof(HpdWorkflowChange))]
[JsonSerializable(typeof(HpdWorkflowStart))]
internal sealed partial class HpdWorkflowJson : JsonSerializerContext;

/// <summary>The workflow routes of a hosted runtime, as <c>MapHPDWorkflowApi</c> maps them.</summary>
public sealed class HpdWorkflowClient(HpdAgentClientOptions options) : HpdAgentClientBase(options)
{
    public async Task<IReadOnlyList<HpdWorkflow>> ListAsync(CancellationToken cancellationToken = default) =>
        await Transport.SendJsonAsync(
            HttpMethod.Get, "workflows", null, null, true, HpdWorkflowJson.Default.ListHpdWorkflow, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Null when the runtime does not know the workflow.</summary>
    public Task<HpdWorkflow?> GetAsync(string workflowId, CancellationToken cancellationToken = default) =>
        OrNullAsync(Transport.SendJsonAsync(
            HttpMethod.Get, $"workflows/{Segment(workflowId)}", null, null, true,
            HpdWorkflowJson.Default.HpdWorkflow, cancellationToken));

    public Task<HpdWorkflow> CreateAsync(
        string id,
        JsonElement config,
        string? description = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync(
            HttpMethod.Post, "workflows", null,
            Body(new HpdWorkflowChange(config) { Id = id, Description = description, Metadata = metadata }),
            false, HpdWorkflowJson.Default.HpdWorkflow, cancellationToken);

    /// <param name="expectedRevision">When given, applies only if the workflow still has this revision.</param>
    public Task<HpdWorkflow> UpdateAsync(
        string workflowId,
        JsonElement config,
        string? expectedRevision = null,
        string? description = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync(
            HttpMethod.Patch, $"workflows/{Segment(workflowId)}", null,
            Body(new HpdWorkflowChange(config)
            {
                ExpectedRevision = expectedRevision, Description = description, Metadata = metadata
            }),
            false, HpdWorkflowJson.Default.HpdWorkflow, cancellationToken);

    public Task DeleteAsync(string workflowId, CancellationToken cancellationToken = default) =>
        Transport.SendAsync(
            HttpMethod.Delete, $"workflows/{Segment(workflowId)}", null, null, true, cancellationToken);

    public Task<HpdWorkflowRunAccepted> StartAsync(
        string workflowId,
        string input,
        HpdWorkflowRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new HpdWorkflowRunOptions();
        var headers = new Dictionary<string, string>();
        if (options.IdempotencyKey is { Length: > 0 } key)
            headers["Idempotency-Key"] = key;
        var body = JsonSerializer.SerializeToElement(
            new HpdWorkflowStart(input, options.SessionId, options.Queued, options.DueAt, options.RunConfigs),
            HpdWorkflowJson.Default.HpdWorkflowStart);
        // Repeating a start is safe only when the server can recognise it.
        return Transport.SendJsonWithHeadersAsync(
            HttpMethod.Post, $"workflows/{Segment(workflowId)}/runs", body, headers, headers.Count > 0,
            HpdWorkflowJson.Default.HpdWorkflowRunAccepted, cancellationToken);
    }

    public async Task<IReadOnlyList<HpdWorkflowRun>> ListRunsAsync(
        string sessionId,
        CancellationToken cancellationToken = default) =>
        await Transport.SendJsonAsync(
            HttpMethod.Get, $"sessions/{Segment(sessionId)}/workflow-runs", null, null, true,
            HpdWorkflowJson.Default.ListHpdWorkflowRun, cancellationToken).ConfigureAwait(false);

    public Task<HpdWorkflowRun?> GetRunAsync(
        string sessionId,
        string runId,
        CancellationToken cancellationToken = default) =>
        OrNullAsync(Transport.SendJsonAsync(
            HttpMethod.Get, $"sessions/{Segment(sessionId)}/workflow-runs/{Segment(runId)}", null, null, true,
            HpdWorkflowJson.Default.HpdWorkflowRun, cancellationToken));

    public Task<HpdWorkflowRunAccepted> ResumeAsync(string runId, CancellationToken cancellationToken = default) =>
        Transport.SendJsonAsync(
            HttpMethod.Post, $"workflow-runs/{Segment(runId)}/resume", null, null, false,
            HpdWorkflowJson.Default.HpdWorkflowRunAccepted, cancellationToken);

    public Task CancelAsync(string runId, CancellationToken cancellationToken = default) =>
        Transport.SendAsync(
            HttpMethod.Post, $"workflow-runs/{Segment(runId)}/cancel", null, null, false, cancellationToken);

    private static string Segment(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return Uri.EscapeDataString(value);
    }

    private static JsonElement Body(HpdWorkflowChange change) =>
        JsonSerializer.SerializeToElement(change, HpdWorkflowJson.Default.HpdWorkflowChange);

    private static async Task<T?> OrNullAsync<T>(Task<T> request) where T : class
    {
        try
        {
            return await request.ConfigureAwait(false);
        }
        catch (HpdAgentApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
