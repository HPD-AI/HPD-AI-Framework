using System.Text.Json;
using HPD.Agent;
using HPD.Agent.AspNetCore.Streaming;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Serialization;
using HPD.Agent.Serialization;
using HPD.Agent.AspNetCore.Serialization;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

/// <summary>
/// Streaming endpoints for real-time agent communication.
/// Uses committed SSE observation with separate lifecycle submission endpoints.
/// </summary>
internal static class StreamingEndpoints
{
    /// <summary>
    /// Maps all streaming-related endpoints.
    /// </summary>
    internal static void Map(
        IEndpointRouteBuilder endpoints,
        IAgentStreamingService streaming,
        AgentInputCodec inputCodec,
        AgentEventCodec eventCodec,
        string endpointName)
    {
        // The input names the agent that runs it; none runs the default agent.
        endpoints.MapPost("/sessions/{sessionId}/threads/{threadId}/inputs",
                async (string sessionId, string threadId, JsonElement request, CancellationToken ct) =>
                    await SubmitInput(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), request, streaming, inputCodec, ct))
            .WithHostName(endpointName, "SubmitAgentInput")
            .WithSummary("Submit an agent input event to the runtime");

        endpoints.MapPost("/sessions/{sessionId}/threads/{threadId}/context-usage",
                async (string sessionId, string threadId, JsonElement? request, CancellationToken ct) =>
                    await EstimateContextUsage(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), request, streaming, inputCodec, ct))
            .WithHostName(endpointName, "EstimateAgentThreadContextUsage")
            .WithSummary("Estimate model context usage for the current thread");

        // The hierarchy query matches the event stream's, so a reader restores the requests of every thread it observes.
        endpoints.MapGet("/sessions/{sessionId}/threads/{threadId}/state",
                async (string sessionId, string threadId, HttpContext context, CancellationToken ct) =>
                    await GetThreadState(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), context, streaming, eventCodec, ct))
            .WithHostName(endpointName, "GetAgentThreadRuntimeState")
            .WithSummary("Get one authoritative thread history and active-run snapshot");

        // One stream performs finite catch-up and remains attached for future commits.
        endpoints.MapGet("/sessions/{sessionId}/threads/{threadId}/events",
                async (string sessionId, string threadId, HttpContext context, CancellationToken ct) =>
                    await ObserveEventsWithSse(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), context, streaming, ct))
            .WithHostName(endpointName, "ObserveLiveEventsWithSse")
            .WithSummary("Replay durable thread events and observe all live runtime events using SSE");

    }

    private static async Task<IResult> SubmitInput(
        string sessionId,
        string threadId,
        JsonElement request,
        IAgentStreamingService streaming,
        AgentInputCodec inputCodec,
        CancellationToken ct = default)
    {
        var parsed = ParseInputEvent(request, inputCodec);
        if (parsed.Problem is not null)
            return parsed.Problem;

        // The service decides whether an input is internal or unsupported, so a client reads the same
        // InternalInput / UnsupportedInput codes whether it calls the service in-process or over HTTP.
        var result = await streaming.SubmitInputAsync(sessionId, threadId, parsed.Input!, ct);
        return ToSubmissionHttpResult(result);
    }

    private static async Task<IResult> GetThreadState(
        string sessionId,
        string threadId,
        HttpContext context,
        IAgentStreamingService streaming,
        AgentEventCodec eventCodec,
        CancellationToken ct)
    {
        if (!TryParseHierarchy(context.Request.Query["hierarchy"].ToString(), out var hierarchy))
            return ServiceProblems.Validation(
                "InvalidEventHierarchy",
                "Unknown hierarchy; use exactThread, directChildren, threadAndDirectChildren, descendants or threadAndDescendants.");
        return ToThreadStateHttpResult(
            await streaming.GetThreadStateAsync(new ThreadKey(sessionId, threadId), hierarchy, ct),
            eventCodec);
    }

    private static async Task<IResult> EstimateContextUsage(
        string sessionId,
        string threadId,
        JsonElement? request,
        IAgentStreamingService streaming,
        AgentInputCodec inputCodec,
        CancellationToken ct = default)
    {
        AgentRunConfig? runConfig;
        try
        {
            runConfig = request is { } body ? ParseRunConfig(body, inputCodec) : null;
        }
        catch (Exception ex) when (ex is JsonException or AgentRunConfigurationException)
        {
            return ServiceProblems.Validation(RunConfigErrorCode(ex), ex.Message);
        }

        var result = await streaming.EstimateContextUsageAsync(sessionId, threadId, runConfig, ct);
        return ToValueHttpResult(result);
    }

    /// <summary>
    /// Streams a thread's events over SSE. The wire format, including the terminal events, is documented on
    /// <see cref="SseEventHandler"/>. A refusal before the stream starts is an ordinary HTTP problem.
    /// </summary>
    private static async Task<IResult> ObserveEventsWithSse(
        string sessionId,
        string threadId,
        HttpContext context,
        IAgentStreamingService streaming,
        CancellationToken ct = default)
    {
        if (!TryParseHierarchy(context.Request.Query["hierarchy"].ToString(), out var hierarchy))
            return ServiceProblems.Validation(
                "InvalidEventHierarchy",
                $"Unknown agent event hierarchy '{context.Request.Query["hierarchy"]}'.");

        // Refuse a bad start position before opening an observation.
        if (!SseEventHandler.TryReadStart(context.Request, new ThreadKey(sessionId, threadId), out _, out var startProblem))
            return ServiceProblems.Validation(startProblem!.Value.Code, startProblem.Value.Message);

        var leaseResult = await streaming.ObserveThreadEventsAsync(new ThreadKey(sessionId, threadId), hierarchy, ct);
        if (leaseResult.Status != AgentServiceStatus.Success || leaseResult.Value is null)
            return ToValueHttpResult(leaseResult);

        await using var observation = leaseResult.Value;
        await SseEventHandler.StreamEventsAsync(context, observation, ct);
        return TypedResults.Empty;
    }

    private static bool TryParseHierarchy(string value, out AgentEventHierarchy hierarchy)
    {
        if (value.Length == 0 || value.Equals("exactThread", StringComparison.OrdinalIgnoreCase))
            hierarchy = AgentEventHierarchy.ExactThread;
        else if (value.Equals("directChildren", StringComparison.OrdinalIgnoreCase))
            hierarchy = AgentEventHierarchy.DirectChildren;
        else if (value.Equals("threadAndDirectChildren", StringComparison.OrdinalIgnoreCase))
            hierarchy = AgentEventHierarchy.ThreadAndDirectChildren;
        else if (value.Equals("descendants", StringComparison.OrdinalIgnoreCase))
            hierarchy = AgentEventHierarchy.Descendants;
        else if (value.Equals("threadAndDescendants", StringComparison.OrdinalIgnoreCase))
            hierarchy = AgentEventHierarchy.ThreadAndDescendants;
        else
        {
            hierarchy = default;
            return false;
        }
        return true;
    }

    private readonly record struct ParsedInput(AgentInputEvent? Input, IResult? Problem);

    private static ParsedInput ParseInputEvent(
        JsonElement request,
        AgentInputCodec inputCodec)
    {
        if (request.ValueKind != JsonValueKind.Object)
            return Refused("InvalidInput", "The request body must be an agent input event object.");

        var typed = TryGetPropertyIgnoreCase(request, "type", out _);
        try
        {
            // The full codec, not DeserializePublic: whether an input is internal is the service's answer.
            return new ParsedInput(inputCodec.Deserialize(request.GetRawText()), null);
        }
        catch (UnknownAgentInputDiscriminatorException ex)
        {
            return Refused("UnsupportedInput", ex.Message);
        }
        catch (NotSupportedException ex) when (typed)
        {
            // A reserved input whose payload a client cannot send (an abstract event, for example) is internal.
            return Refused("InternalInput", ex.Message);
        }
        catch (Exception ex) when (ex is JsonException or AgentRunConfigurationException)
        {
            // A typed but malformed envelope is an invalid request. An untyped object may still be the text
            // convenience shape below.
            if (typed)
                return Refused(RunConfigErrorCodeOr(ex, "InvalidInput"), ex.Message);
        }

        var text = TryGetPropertyIgnoreCase(request, "text", out var textElement) && textElement.ValueKind == JsonValueKind.String
            ? textElement.GetString()
            : null;
        var clientInputId = TryGetPropertyIgnoreCase(request, "clientInputId", out var clientInputElement) && clientInputElement.ValueKind == JsonValueKind.String
            ? clientInputElement.GetString()
            : null;
        var agentId = TryGetPropertyIgnoreCase(request, "agentId", out var agentElement) && agentElement.ValueKind == JsonValueKind.String
            ? agentElement.GetString()
            : null;
        AgentRunConfig? runConfig;
        try
        {
            runConfig = ParseRunConfig(request, inputCodec);
        }
        catch (Exception ex) when (ex is JsonException or AgentRunConfigurationException)
        {
            return Refused(RunConfigErrorCode(ex), ex.Message);
        }
        if (string.IsNullOrWhiteSpace(text))
            return Refused("InvalidInput", "An input needs a typed agent input envelope or a non-empty 'text'.");
        return new ParsedInput(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, text)],
            RunConfig = runConfig,
            ClientInputId = clientInputId,
            AgentId = agentId
        }, null);

        static ParsedInput Refused(string code, string message) =>
            new(null, ServiceProblems.Validation(code, message));
    }

    private static string RunConfigErrorCode(Exception ex) => RunConfigErrorCodeOr(ex, "InvalidRunConfig");

    private static string RunConfigErrorCodeOr(Exception ex, string fallback) =>
        ex is AgentRunConfigurationException configuration ? configuration.Code : fallback;

    /// <summary>Reads <c>runConfig</c> with the provider-aware serializer; the input and context-usage paths share it.</summary>
    private static AgentRunConfig? ParseRunConfig(JsonElement request, AgentInputCodec inputCodec) =>
        request.ValueKind == JsonValueKind.Object &&
        TryGetPropertyIgnoreCase(request, "runConfig", out var runConfigElement) &&
        runConfigElement.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined
            ? HpdAgentConfigSerializer.DeserializeRunConfig(runConfigElement.GetRawText(), inputCodec.ProviderComposition)
            : null;

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
            return true;

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static IResult ToThreadStateHttpResult(
        AgentServiceResult<ThreadRuntimeStateDto> result, AgentEventCodec codec)
    {
        if (result.Status != AgentServiceStatus.Success || result.Value is not { } state)
            return ToValueHttpResult(result);

        var pending = state.PendingRequests.Select(item =>
        {
            using var document = JsonDocument.Parse(codec.Serialize(item.Request));
            return new PendingAgentRequestEnvelope(document.RootElement.Clone(), item.CreatedAt, item.Thread);
        }).ToArray();
        return TypedResults.Json(
            new ThreadRuntimeStateEnvelope(state.ObservedCursor, state.ActiveExecution, pending),
            HPDAgentAspNetCoreJsonSerializerContext.Default.ThreadRuntimeStateEnvelope);
    }

    private static IResult ToSubmissionHttpResult(AgentServiceResult<InputSubmissionDto> result)
    {
        return result.Status switch
        {
            AgentServiceStatus.Success => TypedResults.Accepted(string.Empty, result.Value),
            _ => ToFailureHttpResult(result)
        };
    }

    private static IResult ToValueHttpResult<T>(AgentServiceResult<T> result)
    {
        return result.Status switch
        {
            AgentServiceStatus.Success => TypedResults.Ok(result.Value),
            _ => ToFailureHttpResult(result)
        };
    }

    private static IResult ToFailureHttpResult<T>(AgentServiceResult<T> result)
    {
        return result.Status switch
        {
            AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
            AgentServiceStatus.Conflict => ServiceProblems.Conflict(
                result, "Conflict", "The requested operation conflicts with the current thread state."),
            AgentServiceStatus.ValidationError => ServiceProblems.Validation(result, "ValidationError", "Validation failed."),
            _ => TypedResults.StatusCode(StatusCodes.Status500InternalServerError)
        };
    }

}

internal sealed record ThreadRuntimeStateEnvelope(
    ThreadJournalCursor ObservedCursor,
    ThreadExecutionDto? ActiveExecution,
    IReadOnlyList<PendingAgentRequestEnvelope> PendingRequests);

internal sealed record PendingAgentRequestEnvelope(JsonElement Request, DateTimeOffset CreatedAt, ThreadKey Thread);
