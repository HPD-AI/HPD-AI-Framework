using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

/// <summary>
/// Agent capability inspection endpoints.
/// All routes are relative to the route group prefix set by
/// <see cref="HPDAgentHostEndpointRouteBuilderExtensions"/>.
/// </summary>
internal static class CapabilityEndpoints
{
    internal static void Map(
        IEndpointRouteBuilder endpoints,
        IAgentCapabilityService capabilities,
        string endpointName)
    {
        // GET /agents/{agentId}/capabilities — capabilities grouped by ToolHarness
        endpoints.MapGet("/agents/{agentId}/capabilities", (string agentId, ILoggerFactory loggers, CancellationToken ct) =>
                GetCapabilities(RouteValue.Decode(agentId), capabilities, loggers, ct))
            .WithHostName(endpointName, "GetAgentCapabilities")
            .WithSummary("Get the capabilities an agent exposes to its model, grouped by ToolHarness")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<Results<Ok<AgentCapabilitiesDto>, ProblemHttpResult, ValidationProblem>> GetCapabilities(
        string agentId,
        IAgentCapabilityService capabilities,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        try
        {
            var result = await capabilities.GetCapabilitiesAsync(agentId, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.Ok(result.Value!),
                AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "GetCapabilitiesError", "Capability inspection failed."),
                _ => ServiceProblems.Validation(result, "GetCapabilitiesError", "Capability inspection failed.")
            };
        }
        catch (AgentBuildFailedException exception)
        {
            // A build failure is a server problem. Log the cause; return only a stable code.
            loggers.CreateLogger(typeof(CapabilityEndpoints).FullName!)
                .LogError(exception.InnerException, "Capability inspection could not build agent {AgentId}.", exception.AgentId);
            return TypedResults.Problem(
                title: "The agent could not be built.",
                statusCode: StatusCodes.Status500InternalServerError,
                extensions: new Dictionary<string, object?> { ["code"] = "agent_build_failed" });
        }
    }
}
