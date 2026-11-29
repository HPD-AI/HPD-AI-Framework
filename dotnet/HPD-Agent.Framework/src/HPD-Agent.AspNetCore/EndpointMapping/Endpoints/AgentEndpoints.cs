using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

/// <summary>
/// Agent definition endpoints: each route is the <see cref="AgentRuntime.Agents"/> read or write of the same name.
/// All routes are relative to the route group prefix set by
/// <see cref="HPDAgentHostEndpointRouteBuilderExtensions"/>.
/// </summary>
/// <remarks>
/// A refused definition is <c>400</c> with errors keyed by code (<c>agent_definition_process_local</c> and the
/// <see cref="AgentCompositionErrorCodes"/> values), each naming its definition path. A code agent's id is <c>409</c>
/// with the code <c>agent_definition_read_only</c>.
/// </remarks>
internal static class AgentEndpoints
{
    internal static void Map(
        IEndpointRouteBuilder endpoints,
        IAgentDefinitionService agents,
        string endpointName)
    {
        // POST /agents — create definition
        endpoints.MapPost("/agents", (
                CreateAgentRequest request,
                LinkGenerator links,
                CancellationToken ct) =>
                CreateAgent(request, agents, links, endpointName, ct))
            .WithHostName(endpointName, "CreateAgent")
            .WithSummary("Create a stored agent definition")
            .ProducesProblem(StatusCodes.Status409Conflict);

        // GET /agents — list definitions
        endpoints.MapGet("/agents", (CancellationToken ct) =>
                ListAgents(agents, ct))
            .WithHostName(endpointName, "ListAgents")
            .WithSummary("List the code and stored agent definitions the runtime runs");

        // GET /agents/{agentId} — get definition
        endpoints.MapGet("/agents/{agentId}", (string agentId, CancellationToken ct) =>
                GetAgent(RouteValue.Decode(agentId), agents, ct))
            .WithHostName(endpointName, "GetAgent")
            .WithSummary("Get a code or stored agent definition by ID");

        // PATCH /agents/{agentId} — patch definition fields and/or metadata
        endpoints.MapPatch("/agents/{agentId}", (string agentId, UpdateAgentRequest request, CancellationToken ct) =>
                UpdateAgent(RouteValue.Decode(agentId), request, agents, ct))
            .WithHostName(endpointName, "UpdateAgent")
            .WithSummary("Patch a stored agent definition or its metadata and retire the built agent")
            .ProducesProblem(StatusCodes.Status409Conflict);

        // DELETE /agents/{agentId} — delete definition + evict cached instance
        endpoints.MapDelete("/agents/{agentId}", (string agentId, CancellationToken ct) =>
                DeleteAgent(RouteValue.Decode(agentId), agents, ct))
            .WithHostName(endpointName, "DeleteAgent")
            .WithSummary("Delete a stored agent definition and retire the built agent")
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<Results<Created<AgentDefinitionDto>, ProblemHttpResult, ValidationProblem>> CreateAgent(
        CreateAgentRequest request,
        IAgentDefinitionService agents,
        LinkGenerator links,
        string endpointName,
        CancellationToken ct = default)
    {
        try
        {
            var result = await agents.CreateAgentAsync(request, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.Created(
                    CreatedLocation.Resolve(
                        links,
                        $"{endpointName}.GetAgent",
                        ("agentId", result.Value!.Id)),
                    result.Value),
                AgentServiceStatus.Conflict => Conflict(result.ErrorCode, result.ErrorMessage),
                _ => ToValidation(result.Errors, result.ErrorCode, result.ErrorMessages, result.ErrorMessage, "CreateAgentError")
            };
        }
        catch (Exception ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["CreateAgentError"] = [ex.Message]
            });
        }
    }

    private static async Task<Results<Ok<List<AgentDefinitionDto>>, ValidationProblem>> ListAgents(
        IAgentDefinitionService agents,
        CancellationToken ct)
    {
        try
        {
            return TypedResults.Ok((await agents.ListAgentsAsync(ct)).ToList());
        }
        catch (Exception ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["ListAgentsError"] = [ex.Message]
            });
        }
    }

    private static async Task<Results<Ok<AgentDefinitionDto>, NotFound, ValidationProblem>> GetAgent(
        string agentId,
        IAgentDefinitionService agents,
        CancellationToken ct)
    {
        try
        {
            var definition = await agents.GetAgentAsync(agentId, ct);
            if (definition == null)
                return TypedResults.NotFound();

            return TypedResults.Ok(definition);
        }
        catch (Exception ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["GetAgentError"] = [ex.Message]
            });
        }
    }

    private static async Task<Results<Ok<AgentDefinitionDto>, NotFound, ProblemHttpResult, ValidationProblem>> UpdateAgent(
        string agentId,
        UpdateAgentRequest request,
        IAgentDefinitionService agents,
        CancellationToken ct)
    {
        try
        {
            var result = await agents.UpdateAgentAsync(agentId, request, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.Ok(result.Value!),
                AgentServiceStatus.NotFound => TypedResults.NotFound(),
                AgentServiceStatus.Conflict => Conflict(result.ErrorCode, result.ErrorMessage),
                _ => ToValidation(result.Errors, result.ErrorCode, result.ErrorMessages, result.ErrorMessage, "UpdateAgentError")
            };
        }
        catch (Exception ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["UpdateAgentError"] = [ex.Message]
            });
        }
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult, ValidationProblem>> DeleteAgent(
        string agentId,
        IAgentDefinitionService agents,
        CancellationToken ct)
    {
        try
        {
            var result = await agents.DeleteAgentAsync(agentId, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.NoContent(),
                AgentServiceStatus.NotFound => TypedResults.NotFound(),
                AgentServiceStatus.Conflict => Conflict(result.ErrorCode, result.ErrorMessage),
                _ => ToValidation(result.Errors, result.ErrorCode, result.ErrorMessages, result.ErrorMessage, "DeleteAgentError")
            };
        }
        catch (Exception ex)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["DeleteAgentError"] = [ex.Message]
            });
        }
    }

    /// <summary>A <c>409</c> problem whose <c>code</c> extension is the conflict's error code.</summary>
    private static ProblemHttpResult Conflict(string? code, string? message) =>
        TypedResults.Problem(
            title: "The agent definition conflicts with the runtime's agents.",
            detail: message,
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?> { ["code"] = code ?? "agent_definition_conflict" });

    private static ValidationProblem ToValidation(
        IReadOnlyDictionary<string, string[]>? errors,
        string? errorCode,
        IReadOnlyList<string>? errorMessages,
        string? errorMessage,
        string fallbackErrorCode)
    {
        if (errors is { Count: > 0 })
            return TypedResults.ValidationProblem(errors);

        return TypedResults.ValidationProblem(new Dictionary<string, string[]>
        {
            [errorCode ?? fallbackErrorCode] = errorMessages?.ToArray()
                ?? [errorMessage ?? "Agent definition operation failed."]
        });
    }
}
