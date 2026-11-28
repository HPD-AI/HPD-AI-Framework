#nullable enable

using System.Text.Json;
using HPD.Audio.Calls;
using HPD.Audio.WebRTC;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>Maps <see cref="WebRtcAudioCallEndpoint"/> into ASP.NET Core routing.</summary>
public static class WebRtcAudioCallEndpointRouteBuilderExtensions
{
    /// <summary>The OpenAPI tag on the signaling operations.</summary>
    public const string Tag = "WebRtcAudioCalls";

    /// <summary>
    /// Maps <c>POST {pattern}</c> (an offer; answers a new call or renegotiates a known one),
    /// <c>PATCH {pattern}</c> (trickled candidates), and <c>DELETE {pattern}</c> (a hang-up; the call
    /// ends with <see cref="AudioCallEnd.RemoteHungUp"/>). Refusals are <see cref="AudioCallProblem"/>
    /// bodies. The handlers use source-generated JSON, so this is safe under Native AOT.
    /// </summary>
    public static RouteGroupBuilder MapWebRtcAudioCalls(
        this IEndpointRouteBuilder endpoints,
        WebRtcAudioCallEndpoint calls,
        string pattern = "/offer")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(calls);
        RouteGroupBuilder group = endpoints.MapGroup(pattern).WithTags(Tag);

        group.MapPost("", (HttpContext context, CancellationToken _) => SendOfferAsync(context, calls))
            .WithOperationId("SendOffer")
            .WithSummary("Answers a new call, or renegotiates the call named by pc_id.")
            .Accepts<WebRtcOfferRequest>("application/json")
            .Produces<WebRtcOfferResponse>(StatusCodes.Status200OK, "application/json")
            .ProducesRefusals(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound, StatusCodes.Status409Conflict, StatusCodes.Status500InternalServerError);

        group.MapPatch("", (HttpContext context, CancellationToken _) => SendCandidatesAsync(context, calls))
            .WithOperationId("SendCandidates")
            .WithSummary("Adds trickled ICE candidates to the call named by pc_id.")
            .Accepts<WebRtcCandidateRequest>("application/json")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesRefusals(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        group.MapDelete("", (HttpContext context, CancellationToken _) => HangUpAsync(context, calls))
            .WithOperationId("HangUp")
            .WithSummary("Ends the call named by pc_id.")
            .Accepts<WebRtcHangUpRequest>("application/json")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesRefusals(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        return group;
    }

    // The operation id comes from a transformer, not WithName: endpoint names are global, and an
    // application may map several call endpoints (for example one per SRTP policy).
    private static RouteHandlerBuilder WithOperationId(this RouteHandlerBuilder builder, string operationId) =>
        builder.AddOpenApiOperationTransformer((operation, _, _) =>
        {
            operation.OperationId = operationId;
            return Task.CompletedTask;
        });

    private static RouteHandlerBuilder ProducesRefusals(this RouteHandlerBuilder builder, params int[] statuses)
    {
        foreach (int status in statuses)
        {
            builder.Produces<AudioCallProblem>(status, "application/problem+json");
        }

        return builder;
    }

    private static async Task SendOfferAsync(HttpContext context, WebRtcAudioCallEndpoint calls)
    {
        WebRtcOfferRequest? request = await ReadAsync(context, WebRtcAudioCallJsonContext.Default.WebRtcOfferRequest).ConfigureAwait(false);
        if (request is null)
        {
            return;
        }

        try
        {
            WebRtcOfferResponse response = await calls.HandleOfferAsync(request, context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(response, WebRtcAudioCallJsonContext.Default.WebRtcOfferResponse, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
        catch (AudioCallException exception)
        {
            await WriteProblemAsync(context, AudioCallProblem.From(exception)).ConfigureAwait(false);
        }
    }

    private static async Task SendCandidatesAsync(HttpContext context, WebRtcAudioCallEndpoint calls)
    {
        WebRtcCandidateRequest? request = await ReadAsync(context, WebRtcAudioCallJsonContext.Default.WebRtcCandidateRequest).ConfigureAwait(false);
        if (request is null)
        {
            return;
        }

        try
        {
            await calls.HandleCandidatesAsync(request, context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (AudioCallException exception)
        {
            await WriteProblemAsync(context, AudioCallProblem.From(exception)).ConfigureAwait(false);
        }
    }

    private static async Task HangUpAsync(HttpContext context, WebRtcAudioCallEndpoint calls)
    {
        WebRtcHangUpRequest? request = await ReadAsync(context, WebRtcAudioCallJsonContext.Default.WebRtcHangUpRequest).ConfigureAwait(false);
        if (request is null)
        {
            return;
        }

        try
        {
            await calls.HandleHangUpAsync(request, context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (AudioCallException exception)
        {
            await WriteProblemAsync(context, AudioCallProblem.From(exception)).ConfigureAwait(false);
        }
    }

    private static async Task<T?> ReadAsync<T>(HttpContext context, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        where T : class
    {
        try
        {
            T? value = await context.Request.ReadFromJsonAsync(typeInfo, context.RequestAborted).ConfigureAwait(false);
            if (value is not null)
            {
                return value;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            await WriteProblemAsync(context, Malformed(exception.Message)).ConfigureAwait(false);
            return null;
        }

        await WriteProblemAsync(context, Malformed("The request body was empty.")).ConfigureAwait(false);
        return null;
    }

    private static AudioCallProblem Malformed(string detail) =>
        AudioCallProblem.From(new AudioCallException(AudioCallFailure.InvalidRequest, "The request body is not valid signaling JSON: " + detail));

    private static Task WriteProblemAsync(HttpContext context, AudioCallProblem problem)
    {
        context.Response.StatusCode = problem.Status;
        return context.Response.WriteAsJsonAsync(
            problem,
            AudioCallProblemJsonContext.Default.AudioCallProblem,
            "application/problem+json",
            context.RequestAborted);
    }
}
