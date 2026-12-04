using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.Workflows.AspNetCore;

/// <summary>A workflow as the API returns it.</summary>
/// <param name="Config">The graph in the form a workflow file is written in.</param>
public sealed record WorkflowDto(
    string Id,
    WorkflowDefinitionSource Source,
    string Revision,
    bool IsEditable,
    JsonElement Config)
{
    public string? Description { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

public sealed record CreateWorkflowRequest(string Id, JsonElement Config)
{
    public string? Description { get; init; }
    public Dictionary<string, string>? Metadata { get; init; }
}

public sealed record UpdateWorkflowRequest(JsonElement Config)
{
    /// <summary>When given, the update applies only if the stored workflow still has this revision.</summary>
    public string? ExpectedRevision { get; init; }
    public string? Description { get; init; }
    public Dictionary<string, string>? Metadata { get; init; }
}

public sealed record StartWorkflowRunRequest(string Input)
{
    /// <summary>The session to run in; without one a session is created.</summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Runs through the queue. A run with a due time or an <c>Idempotency-Key</c> header is queued too.
    /// </summary>
    public bool Queued { get; init; }

    public DateTimeOffset? DueAt { get; init; }

    /// <summary><c>[{ "node"?, "run": { run config }, "subAgents"?, "clientInheritance"? }]</c>.</summary>
    public JsonElement? RunConfigs { get; init; }
}

/// <summary>Where to watch a run: its root thread's event and input routes.</summary>
public sealed record WorkflowRunAcceptedDto(string RunId, string SessionId, string RootThreadId);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorkflowDto))]
[JsonSerializable(typeof(IReadOnlyList<WorkflowDto>))]
[JsonSerializable(typeof(CreateWorkflowRequest))]
[JsonSerializable(typeof(UpdateWorkflowRequest))]
[JsonSerializable(typeof(StartWorkflowRunRequest))]
[JsonSerializable(typeof(WorkflowRunAcceptedDto))]
[JsonSerializable(typeof(WorkflowRunStatus))]
[JsonSerializable(typeof(IReadOnlyList<WorkflowRunStatus>))]
internal sealed partial class WorkflowApiJson : JsonSerializerContext;
