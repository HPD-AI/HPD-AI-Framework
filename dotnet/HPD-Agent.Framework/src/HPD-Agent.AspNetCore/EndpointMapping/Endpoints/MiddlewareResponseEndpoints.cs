using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.AspNetCore.Serialization;
using HPD.Agent.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

/// <summary>
/// Middleware response endpoints for the HPD-Agent API.
/// These endpoints allow clients to respond to runtime request sessions.
/// </summary>
internal static class MiddlewareResponseEndpoints
{
    /// <summary>
    /// Maps all middleware response endpoints.
    /// </summary>
    internal static void Map(
        IEndpointRouteBuilder endpoints,
        IAgentMiddlewareResponseService responses,
        AgentEventCodec codec,
        string endpointName)
    {
        endpoints.MapPost("/sessions/{sessionId}/threads/{threadId}/responses", (string sessionId, string threadId, HttpRequest request, CancellationToken ct) =>
                Respond(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), request, responses, codec, ct))
            .WithHostName(endpointName, "RespondToAgentRequest")
            .WithSummary("Respond to a request from the agent");
    }

    private static async Task<IResult> Respond(
        string sessionId,
        string threadId,
        HttpRequest request,
        IAgentMiddlewareResponseService responses,
        AgentEventCodec codec,
        CancellationToken ct = default)
    {
        string json;
        using (var reader = new StreamReader(request.Body))
            json = await reader.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(json))
            return ServiceProblems.Validation("RequestResponse", "A response event envelope is required.");

        AgentEvent evt;
        try
        {
            evt = codec.DeserializeEvent(json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ServiceProblems.Validation("RequestResponse", "The request body must be a valid agent event envelope.");
        }

        if (evt is not IAgentResponseEvent response)
            return ServiceProblems.Validation("RequestResponse", "The event must implement IAgentResponseEvent.");

        return ToHttpResult(await responses.AnswerRequestAsync(sessionId, threadId, response, ct));
    }

    private static IResult ToHttpResult(AgentServiceResult<AgentRespondResult> result)
    {
        return result.Status switch
        {
            AgentServiceStatus.Success => TypedResults.Ok(result.Value),
            AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
            AgentServiceStatus.Conflict => ServiceProblems.Conflict(
                result, "MiddlewareResponseConflict", "Middleware response conflict."),
            _ => ServiceProblems.Validation(result, "MiddlewareResponseError", "Middleware response failed.")
        };
    }
}
