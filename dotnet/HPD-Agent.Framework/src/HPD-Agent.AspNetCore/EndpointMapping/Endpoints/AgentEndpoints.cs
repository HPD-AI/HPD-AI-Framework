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
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // DELETE /agents/{agentId} — delete definition + evict cached instance
        endpoints.MapDelete("/agents/{agentId}", (string agentId, CancellationToken ct) =>
                DeleteAgent(RouteValue.Decode(agentId), agents, ct))
            .WithHostName(endpointName, "DeleteAgent")
            .WithSummary("Delete a stored agent definition and retire the built agent")
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status404NotFound);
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
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "agent_definition_conflict", "The agent definition conflicts with the runtime's agents."),
                _ => ServiceProblems.Validation(result, "CreateAgentError", "Agent definition operation failed.")
            };
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("CreateAgentError", ex.Message);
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
            return ServiceProblems.Validation("ListAgentsError", ex.Message);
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
            return ServiceProblems.Validation("GetAgentError", ex.Message);
        }
    }

    private static async Task<Results<Ok<AgentDefinitionDto>, ProblemHttpResult, ValidationProblem>> UpdateAgent(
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
                AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "agent_definition_conflict", "The agent definition conflicts with the runtime's agents."),
                _ => ServiceProblems.Validation(result, "UpdateAgentError", "Agent definition operation failed.")
            };
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("UpdateAgentError", ex.Message);
        }
    }

    private static async Task<Results<NoContent, ProblemHttpResult, ValidationProblem>> DeleteAgent(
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
                AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "agent_definition_conflict", "The agent definition conflicts with the runtime's agents."),
                _ => ServiceProblems.Validation(result, "DeleteAgentError", "Agent definition operation failed.")
            };
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("DeleteAgentError", ex.Message);
        }
    }
}
