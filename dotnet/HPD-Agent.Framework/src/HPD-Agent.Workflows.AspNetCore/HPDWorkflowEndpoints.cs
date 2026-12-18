using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Serialization;
using HPD.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HPD.Agent.Workflows.AspNetCore;

public sealed class HPDWorkflowEndpointOptions
{
    public string RoutePrefix { get; set; } = "";

    /// <summary>
    /// Maps the routes that create, change, and delete workflows. A workflow can define agents of its own, so give
    /// these the authorization agent definitions have.
    /// </summary>
    public bool MapDefinitionChanges { get; set; } = true;

    public Action<RouteGroupBuilder>? ConfigureRoutes { get; set; }
}

/// <summary>
/// The workflow routes of a hosted runtime. Watch a run, and answer what it asks, through the thread event and input
/// routes of <c>MapHPDAgent</c> on the run's root thread.
/// </summary>
public static class HPDWorkflowEndpointRouteBuilderExtensions
{
    private const string IdempotencyKey = "Idempotency-Key";

    public static RouteGroupBuilder MapHPDWorkflowApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapHPDWorkflowApi(Options.DefaultName);

    /// <summary>Maps the routes for the runtime registered with <c>AddHPDAgentRuntime(name, ...)</c>.</summary>
    public static RouteGroupBuilder MapHPDWorkflowApi(
        this IEndpointRouteBuilder endpoints,
        string name,
        Action<HPDWorkflowEndpointOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(name);
        var options = new HPDWorkflowEndpointOptions();
        configure?.Invoke(options);
        var host = endpoints.ServiceProvider.GetRequiredKeyedService<HPDAgentHost>(name);
        var group = endpoints.MapGroup(options.RoutePrefix);

        group.MapGet("/workflows", (CancellationToken ct) => Handle(async () =>
            Json<IReadOnlyList<WorkflowDto>>(
                (await host.Runtime.Workflows.ListAsync(ct)).Select(Dto).ToList(),
                WorkflowApiJson.Default.IReadOnlyListWorkflowDto)));

        group.MapGet("/workflows/{workflowId}", (string workflowId, CancellationToken ct) => Handle(async () =>
            await host.Runtime.Workflows.GetAsync(workflowId, ct) is { } workflow
                ? Json(Dto(workflow), WorkflowApiJson.Default.WorkflowDto)
                : Results.NotFound()));

        if (options.MapDefinitionChanges)
        {
            group.MapPost("/workflows", (HttpContext context, CancellationToken _) => Handle(async () =>
            {
                var request = await ReadAsync(context, WorkflowApiJson.Default.CreateWorkflowRequest);
                var created = await host.Runtime.Workflows.CreateAsync(
                    request.Id, Config(request.Id, request.Config), request.Description, request.Metadata,
                    context.RequestAborted);
                return Json(
                    Dto(created), WorkflowApiJson.Default.WorkflowDto, StatusCodes.Status201Created);
            }));

            group.MapPatch("/workflows/{workflowId}", (string workflowId, HttpContext context) => Handle(async () =>
            {
                var request = await ReadAsync(context, WorkflowApiJson.Default.UpdateWorkflowRequest);
                var updated = await host.Runtime.Workflows.UpdateAsync(
                    workflowId, Config(workflowId, request.Config), request.ExpectedRevision, request.Description,
                    request.Metadata, context.RequestAborted);
                return Json(Dto(updated), WorkflowApiJson.Default.WorkflowDto);
            }));

            group.MapDelete("/workflows/{workflowId}", (string workflowId, CancellationToken ct) => Handle(async () =>
                await host.Runtime.Workflows.DeleteAsync(workflowId, ct) ? Results.NoContent() : Results.NotFound()));
        }

        group.MapPost("/workflows/{workflowId}/runs", (string workflowId, HttpContext context) => Handle(async () =>
        {
            var request = await ReadAsync(context, WorkflowApiJson.Default.StartWorkflowRunRequest);
            if (request.Input is null)
                return Results.Problem("A run needs an input.", statusCode: StatusCodes.Status400BadRequest);
            var key = context.Request.Headers.TryGetValue(IdempotencyKey, out var keys) ? keys.ToString() : null;

            var runConfigs = request.RunConfigs is { ValueKind: not JsonValueKind.Null } entries
                ? WorkflowRunConfig.Read(entries, context.RequestServices.GetService<ProviderComposition>())
                : null;
            // A caller may make a node's security stricter, never looser, unless the host's authorizer accepts it.
            if (runConfigs is not null &&
                await AuthorizeRunSecurityAsync(host.Runtime, workflowId, runConfigs, context.RequestAborted) is { } refused)
                return refused;

            WorkflowRunAcceptedDto accepted;
            if (request.Queued || request.DueAt is not null || !string.IsNullOrWhiteSpace(key))
            {
                var ticket = await host.Runtime.QueueWorkflowAsync(
                    workflowId,
                    request.Input,
                    new WorkflowQueueOptions
                    {
                        SessionId = request.SessionId,
                        DueAt = request.DueAt,
                        RunConfigs = runConfigs,
                        IdempotencyKey = string.IsNullOrWhiteSpace(key) ? null : key
                    },
                    context.RequestAborted);
                accepted = new(ticket.RunId, ticket.SessionId, ticket.RootThreadId);
            }
            else
            {
                // The run outlives the request that started it.
                var run = host.Runtime.RunWorkflowAsync(workflowId, request.Input, request.SessionId, runConfigs);
                accepted = await AcceptedAsync(run);
            }

            return Json(accepted, WorkflowApiJson.Default.WorkflowRunAcceptedDto, StatusCodes.Status202Accepted);
        }));

        group.MapGet("/sessions/{sessionId}/workflow-runs", (string sessionId, CancellationToken ct) => Handle(async () =>
            Json(
                await host.Runtime.WorkflowRuns.ListAsync(sessionId, ct),
                WorkflowApiJson.Default.IReadOnlyListWorkflowRunStatus)));

        group.MapGet(
            "/sessions/{sessionId}/workflow-runs/{runId}",
            (string sessionId, string runId, CancellationToken ct) => Handle(async () =>
                await host.Runtime.WorkflowRuns.GetAsync(sessionId, runId, ct) is { } status
                    ? Json(status, WorkflowApiJson.Default.WorkflowRunStatus)
                    : Results.NotFound()));

        group.MapPost("/workflow-runs/{runId}/resume", (string runId) => Handle(async () =>
            Json(
                await AcceptedAsync(host.Runtime.WorkflowRuns.ResumeAsync(runId)),
                WorkflowApiJson.Default.WorkflowRunAcceptedDto,
                StatusCodes.Status202Accepted)));

        group.MapPost("/workflow-runs/{runId}/cancel", (string runId, CancellationToken ct) => Handle(async () =>
            await host.Runtime.WorkflowRuns.CancelAsync(runId, ct) ? Results.NoContent() : Results.NotFound()));

        options.ConfigureRoutes?.Invoke(group);
        return group;
    }

    private static async Task<IResult?> AuthorizeRunSecurityAsync(
        AgentRuntime runtime,
        string workflowId,
        IReadOnlyList<WorkflowRunConfig> runConfigs,
        CancellationToken cancellationToken)
    {
        var loosenings = new List<RunSecurityLoosening>();
        for (var index = 0; index < runConfigs.Count; index++)
            loosenings.AddRange(RunSecurityLoosenings.Find(
                runConfigs[index],
                runConfigs[index].SubAgents,
                $"runConfigs[{index}].run",
                $"runConfigs[{index}].subAgents"));
        if (loosenings.Count == 0)
            return null;
        try
        {
            await runtime.AuthorizeRunSecurityAsync(new RunSecurityLooseningContext
            {
                Source = ProviderSelectionSource.Hosting,
                Loosenings = loosenings,
                WorkflowId = workflowId
            }, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (AgentRunConfigurationException exception)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [exception.Code] = [exception.Message] });
        }
    }

    private static async Task<WorkflowRunAcceptedDto> AcceptedAsync(WorkflowRun run)
    {
        // Its failure is reported on the run's thread; observing it here keeps it from going unhandled.
        _ = run.Completion.ContinueWith(task => task.Exception, TaskScheduler.Default);
        var started = await run.Started;
        return new(started.RunId, started.SessionId, started.RootThreadId);
    }

    private static async Task<IResult> Handle(Func<Task<IResult>> request)
    {
        try
        {
            return await request();
        }
        catch (WorkflowInvalidException exception)
        {
            return Results.ValidationProblem(
                new Dictionary<string, string[]> { ["config"] = exception.Errors.ToArray() });
        }
        catch (Exception exception) when (exception is WorkflowExistsException or WorkflowReadOnlyException
            or WorkflowChangedException or WorkflowRunClaimedException or WorkflowIdempotencyConflictException)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status409Conflict);
        }
        // Unknown workflows, runs, and sessions.
        catch (KeyNotFoundException exception)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (AgentRunConfigurationException exception)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [exception.Code] = [exception.Message] });
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return Results.Problem(exception.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpContext context, JsonTypeInfo<T> type) where T : class =>
        await JsonSerializer.DeserializeAsync(context.Request.Body, type, context.RequestAborted)
        ?? throw new JsonException("The request needs a body.");

    private static IResult Json<T>(T value, JsonTypeInfo<T> type, int status = StatusCodes.Status200OK) =>
        Results.Json(value, type, statusCode: status);

    private static GraphDocumentOptions Documents => new() { NodeKinds = [new AgentNodeKind()] };

    private static GraphConfig Config(string id, JsonElement config) =>
        config.ValueKind == JsonValueKind.Object
            ? GraphConfigSerializer.DeserializeConfig(config.GetRawText(), HpdConfigFormat.Json, Documents)
                ?? throw new JsonException($"Workflow '{id}' needs a config.")
            : throw new JsonException($"Workflow '{id}' needs a config.");

    private static WorkflowDto Dto(WorkflowDefinition workflow)
    {
        using var config = JsonDocument.Parse(
            GraphConfigSerializer.SerializeConfig(workflow.Config, HpdConfigFormat.Json, Documents));
        return new WorkflowDto(
            workflow.Id, workflow.Source, workflow.Revision, workflow.IsEditable, config.RootElement.Clone())
        {
            Description = workflow.Description,
            CreatedAt = workflow.CreatedAt,
            UpdatedAt = workflow.UpdatedAt,
            Metadata = workflow.Metadata.Count == 0 ? null : workflow.Metadata
        };
    }
}
