using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

/// <summary>
/// Thread CRUD endpoints for the HPD-Agent API.
/// </summary>
internal static class ThreadEndpoints
{
    internal static void Map(
        IEndpointRouteBuilder endpoints,
        IAgentThreadService threads,
        string endpointName)
    {
        endpoints.MapGet("/sessions/{sessionId}/threads", (string sessionId, CancellationToken ct) =>
                ListThreads(RouteValue.Decode(sessionId), threads, ct))
            .WithHostName(endpointName, "ListThreads")
            .WithSummary("List all threads in a session")
            .ProducesProblem(StatusCodes.Status404NotFound);

        endpoints.MapGet("/sessions/{sessionId}/thread-graph", (string sessionId, CancellationToken ct) =>
                GetThreadGraph(RouteValue.Decode(sessionId), threads, ct))
            .WithHostName(endpointName, "GetThreadGraph")
            .WithSummary("Get threads and fork groups for a session")
            .ProducesProblem(StatusCodes.Status404NotFound);

        endpoints.MapGet("/sessions/{sessionId}/threads/{threadId}", (string sessionId, string threadId, CancellationToken ct) =>
                GetThread(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), threads, ct))
            .WithHostName(endpointName, "GetThread")
            .WithSummary("Get thread metadata by ID")
            .ProducesProblem(StatusCodes.Status404NotFound);

        endpoints.MapPost("/sessions/{sessionId}/threads", (
                string sessionId,
                CreateThreadRequest request,
                LinkGenerator links,
                CancellationToken ct) =>
                CreateThread(
                    RouteValue.Decode(sessionId),
                    request,
                    threads,
                    links,
                    endpointName,
                    ct))
            .WithHostName(endpointName, "CreateThread")
            .WithSummary("Create a new thread in a session")
            .ProducesProblem(StatusCodes.Status404NotFound);

        endpoints.MapPost("/sessions/{sessionId}/threads/{threadId}/fork", (
                string sessionId,
                string threadId,
                ForkThreadRequest request,
                LinkGenerator links,
                CancellationToken ct) =>
                ForkThread(
                    RouteValue.Decode(sessionId),
                    RouteValue.Decode(threadId),
                    request,
                    threads,
                    links,
                    endpointName,
                    ct))
            .WithHostName(endpointName, "ForkThread")
            .WithSummary("Fork an existing thread at a specific message id")
            .ProducesProblem(StatusCodes.Status404NotFound);

        endpoints.MapPatch("/sessions/{sessionId}/threads/{threadId}", (string sessionId, string threadId, UpdateThreadRequest request, CancellationToken ct) =>
                UpdateThread(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), request, threads, ct))
            .WithHostName(endpointName, "UpdateThread")
            .WithSummary("Update thread name, description, or tags")
            .ProducesProblem(StatusCodes.Status404NotFound);

        endpoints.MapDelete("/sessions/{sessionId}/threads/{threadId}", (string sessionId, string threadId, bool recursive = false, CancellationToken ct = default) =>
                DeleteThread(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), recursive, threads, ct))
            .WithHostName(endpointName, "DeleteThread")
            .WithSummary("Delete a thread")
            .ProducesProblem(StatusCodes.Status404NotFound);

    }

    private static async Task<Results<Ok<List<ThreadDto>>, ProblemHttpResult, ValidationProblem>> ListThreads(
        string sessionId,
        IAgentThreadService threads,
        CancellationToken ct = default)
    {
        var result = await threads.ListThreadsAsync(sessionId, ct);
        return result.Status switch
        {
            AgentServiceStatus.Success => TypedResults.Ok(result.Value!.ToList()),
            AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
            AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "ListThreadsError", "List threads failed."),
            _ => ServiceProblems.Validation(result, "ListThreadsError", "List threads failed.")
        };
    }

    private static async Task<Results<Ok<ThreadGraphDto>, ProblemHttpResult, ValidationProblem>> GetThreadGraph(
        string sessionId,
        IAgentThreadService threads,
        CancellationToken ct = default)
    {
        var result = await threads.GetThreadGraphAsync(sessionId, ct);
        return result.Status switch
        {
            AgentServiceStatus.Success => TypedResults.Ok(result.Value!),
            AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
            AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "GetThreadGraphError", "Get thread graph failed."),
            _ => ServiceProblems.Validation(result, "GetThreadGraphError", "Get thread graph failed.")
        };
    }

    private static async Task<Results<Ok<ThreadDto>, ProblemHttpResult, ValidationProblem>> GetThread(
        string sessionId,
        string threadId,
        IAgentThreadService threads,
        CancellationToken ct = default)
    {
        try
        {
            return ToOkNotFoundConflictValidation(await threads.GetThreadAsync(sessionId, threadId, ct), "GetThreadError");
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("GetThreadError", ex.Message);
        }
    }

    private static async Task<Results<Created<ThreadDto>, ProblemHttpResult, ValidationProblem>> CreateThread(
        string sessionId,
        CreateThreadRequest request,
        IAgentThreadService threads,
        LinkGenerator links,
        string endpointName,
        CancellationToken ct = default)
    {
        try
        {
            var result = await threads.CreateThreadAsync(sessionId, request, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.Created(
                    CreatedLocation.Resolve(
                        links,
                        $"{endpointName}.GetThread",
                        ("sessionId", sessionId),
                        ("threadId", result.Value!.Id)),
                    result.Value),
                AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "CreateThreadError", "Create thread failed."),
                _ => ServiceProblems.Validation(result, "CreateThreadError", "Create thread failed.")
            };
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("CreateThreadError", ex.Message);
        }
    }

    private static async Task<Results<Created<ThreadForkResultDto>, ProblemHttpResult, ValidationProblem>> ForkThread(
        string sessionId,
        string threadId,
        ForkThreadRequest request,
        IAgentThreadService threads,
        LinkGenerator links,
        string endpointName,
        CancellationToken ct = default)
    {
        try
        {
            var result = await threads.ForkThreadAsync(sessionId, threadId, request, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.Created(
                    CreatedLocation.Resolve(
                        links,
                        $"{endpointName}.GetThread",
                        ("sessionId", sessionId),
                        ("threadId", result.Value!.Target.Id)),
                    result.Value),
                AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "ForkThreadError", "Fork thread failed."),
                _ => ServiceProblems.Validation(result, "ForkThreadError", "Fork thread failed.")
            };
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("ForkThreadError", ex.Message);
        }
    }

    private static async Task<Results<Ok<ThreadDto>, ProblemHttpResult, ValidationProblem>> UpdateThread(
        string sessionId,
        string threadId,
        UpdateThreadRequest request,
        IAgentThreadService threads,
        CancellationToken ct = default)
    {
        try
        {
            return ToOkNotFoundConflictValidation(await threads.UpdateThreadAsync(sessionId, threadId, request, ct), "UpdateThreadError");
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("UpdateThreadError", ex.Message);
        }
    }

    private static async Task<Results<NoContent, ProblemHttpResult, ValidationProblem>> DeleteThread(
        string sessionId,
        string threadId,
        bool recursive,
        IAgentThreadService threads,
        CancellationToken ct = default)
    {
        try
        {
            var result = await threads.DeleteThreadAsync(sessionId, threadId, recursive, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.NoContent(),
                AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "DeleteThreadError", "Delete thread failed."),
                _ => ServiceProblems.Validation(result, "DeleteThreadError", "Delete thread failed.")
            };
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("DeleteThreadError", ex.Message);
        }
    }

    private static Results<Ok<ThreadDto>, ProblemHttpResult, ValidationProblem> ToOkNotFoundConflictValidation(
        AgentServiceResult<ThreadDto> result,
        string fallbackErrorCode)
    {
        return result.Status switch
        {
            AgentServiceStatus.Success => TypedResults.Ok(result.Value!),
            AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
            AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, fallbackErrorCode, "Thread operation failed."),
            _ => ServiceProblems.Validation(result, fallbackErrorCode, "Thread operation failed.")
        };
    }
}
