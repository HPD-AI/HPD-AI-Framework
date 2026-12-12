using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

internal static class ThreadExecutionEndpoints
{
    internal static void Map(
        IEndpointRouteBuilder endpoints,
        IAgentThreadExecutionService threadExecutions,
        string endpointName)
    {
        endpoints.MapGet("/executions",
                (string agentId, string? sessionId, int? limit, CancellationToken ct) =>
                    QueryExecutions(agentId, sessionId, limit, threadExecutions, ct))
            .WithHostName(endpointName, "QueryExecutions")
            .WithSummary("List one agent's executions across sessions, newest first");

        endpoints.MapGet("/sessions/{sessionId}/threads/{threadId}/executions",
                (string sessionId, string threadId, CancellationToken ct) =>
                    ListExecutions(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), threadExecutions, ct))
            .WithHostName(endpointName, "ListThreadExecutions")
            .WithSummary("List runtime-owned executions projected from a thread event log");

        endpoints.MapGet("/sessions/{sessionId}/threads/{threadId}/executions/{threadExecutionId}",
                (string sessionId, string threadId, string threadExecutionId, CancellationToken ct) =>
                    GetExecution(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), RouteValue.Decode(threadExecutionId), threadExecutions, ct))
            .WithHostName(endpointName, "GetThreadExecution")
            .WithSummary("Get a runtime-owned thread execution by ID");

        endpoints.MapPost("/sessions/{sessionId}/threads/{threadId}/executions/{threadExecutionId}/cancel",
                (string sessionId, string threadId, string threadExecutionId, CancellationToken ct) =>
                    CancelExecution(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), RouteValue.Decode(threadExecutionId), threadExecutions, ct))
            .WithHostName(endpointName, "CancelThreadExecution")
            .WithSummary("Cancel one exact runtime-owned thread execution and await its terminal fact");

    }

    private static async Task<Results<Ok<List<ThreadExecutionDto>>, NotFound, ProblemHttpResult, ValidationProblem>> ListExecutions(
        string sessionId,
        string threadId,
        IAgentThreadExecutionService threadExecutions,
        CancellationToken ct = default)
    {
        var result = await threadExecutions.ListExecutionsAsync(sessionId, threadId, ct).ConfigureAwait(false);
        return result.Status switch
        {
            AgentServiceStatus.Success => TypedResults.Ok(result.Value!.ToList()),
            AgentServiceStatus.NotFound => TypedResults.NotFound(),
            AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "ListThreadExecutionsError", "Listing executions was refused."),
            _ => ServiceProblems.Validation(result, "ListThreadExecutionsError", "Listing executions was refused.")
        };
    }

    private static async Task<Results<Ok<List<ThreadExecutionDto>>, NotFound, ProblemHttpResult, ValidationProblem>> QueryExecutions(
        string agentId,
        string? sessionId,
        int? limit,
        IAgentThreadExecutionService threadExecutions,
        CancellationToken ct = default)
    {
        var result = await threadExecutions.QueryExecutionsAsync(agentId, sessionId, limit, ct).ConfigureAwait(false);
        return result.Status switch
        {
            AgentServiceStatus.Success => TypedResults.Ok(result.Value!.ToList()),
            AgentServiceStatus.NotFound => TypedResults.NotFound(),
            AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "QueryExecutionsError", "The query was refused."),
            _ => ServiceProblems.Validation(result, "QueryExecutionsError", "The query was refused.")
        };
    }

    private static async Task<Results<Ok<ThreadExecutionDto>, NotFound, ProblemHttpResult, ValidationProblem>> GetExecution(
        string sessionId,
        string threadId,
        string threadExecutionId,
        IAgentThreadExecutionService threadExecutions,
        CancellationToken ct = default)
    {
        var result = await threadExecutions.GetExecutionAsync(sessionId, threadId, threadExecutionId, ct).ConfigureAwait(false);
        return result.Status switch
        {
            AgentServiceStatus.Success => TypedResults.Ok(result.Value!),
            AgentServiceStatus.NotFound => TypedResults.NotFound(),
            AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "GetThreadExecutionError", "Reading the execution was refused."),
            _ => ServiceProblems.Validation(result, "GetThreadExecutionError", "Reading the execution was refused.")
        };
    }

    private static async Task<Results<Ok<ThreadExecutionCancellationDto>, NotFound, ProblemHttpResult, ValidationProblem>> CancelExecution(
        string sessionId,
        string threadId,
        string threadExecutionId,
        IAgentThreadExecutionService threadExecutions,
        CancellationToken ct)
    {
        var result = await threadExecutions.CancelExecutionAsync(
                sessionId, threadId, threadExecutionId, ct)
            .ConfigureAwait(false);
        return result.Status switch
        {
            AgentServiceStatus.Success => TypedResults.Ok(result.Value!),
            AgentServiceStatus.NotFound => TypedResults.NotFound(),
            AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "CancelThreadExecutionError", "Cancellation was refused."),
            _ => ServiceProblems.Validation(result, "CancelThreadExecutionError", "Cancellation was refused.")
        };
    }
}
