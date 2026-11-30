#nullable enable

using System.Text.Json;
using HPD.Audio.Calls;
using HPD.Audio.WebRTC;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>
/// The WebRTC signaling routes: <c>POST {pattern}</c> (an offer; answers a new call or renegotiates a known one),
/// <c>PATCH {pattern}</c> (trickled candidates), and <c>DELETE {pattern}</c> (a hang-up; the call ends with
/// <see cref="AudioCallEnd.RemoteHungUp"/>). Refusals are <see cref="AudioCallProblem"/> bodies. The handlers use
/// source-generated JSON, so they are safe under Native AOT.
/// </summary>
internal static class WebRtcRoutes
{
    public static RouteGroupBuilder Map(IEndpointRouteBuilder endpoints, string pattern, WebRtcFrontEnd frontEnd)
    {
        RouteGroupBuilder group = endpoints.MapGroup(pattern).WithTags(AudioCallRoutes.WebRtcTag);

        group.MapPost("", (HttpContext context, CancellationToken _) => SendOfferAsync(context, frontEnd))
            .WithOperationId("SendOffer")
            .WithSummary("Answers a new call, or renegotiates the call named by pc_id.")
            .Accepts<WebRtcOfferRequest>("application/json")
            .Produces<WebRtcOfferResponse>(StatusCodes.Status200OK, "application/json")
            .ProducesRefusals(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound, StatusCodes.Status409Conflict, StatusCodes.Status500InternalServerError);

        group.MapPatch("", (HttpContext context, CancellationToken _) => SendCandidatesAsync(context, frontEnd.Endpoint))
            .WithOperationId("SendCandidates")
            .WithSummary("Adds trickled ICE candidates to the call named by pc_id.")
            .Accepts<WebRtcCandidateRequest>("application/json")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesRefusals(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        group.MapDelete("", (HttpContext context, CancellationToken _) => HangUpAsync(context, frontEnd.Endpoint))
            .WithOperationId("HangUp")
            .WithSummary("Ends the call named by pc_id.")
            .Accepts<WebRtcHangUpRequest>("application/json")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesRefusals(StatusCodes.Status400BadRequest, StatusCodes.Status404NotFound);

        return group;
    }

    // The operation id comes from a transformer, not WithName: endpoint names are global, and an
    // application may map several WebRTC routes (for example one per SRTP policy).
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

    private static async Task SendOfferAsync(HttpContext context, WebRtcFrontEnd frontEnd)
    {
        WebRtcOfferRequest? request = await ReadAsync(context, WebRtcAudioCallJsonContext.Default.WebRtcOfferRequest).ConfigureAwait(false);
        if (request is null)
        {
            return;
        }

        try
        {
            // The caller is identified on the offer request, before admission, so the handler sees it as From.
            AudioCallParty? caller = frontEnd.IdentifyCaller?.Invoke(context);
            WebRtcOfferResponse response = await frontEnd.Endpoint.HandleOfferAsync(request, caller, context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(response, WebRtcAudioCallJsonContext.Default.WebRtcOfferResponse, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
        catch (AudioCallException exception)
        {
            await AudioCallProblemWriter.WriteAsync(context, AudioCallProblem.From(exception)).ConfigureAwait(false);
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
            await AudioCallProblemWriter.WriteAsync(context, AudioCallProblem.From(exception)).ConfigureAwait(false);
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
            await AudioCallProblemWriter.WriteAsync(context, AudioCallProblem.From(exception)).ConfigureAwait(false);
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
            await AudioCallProblemWriter.WriteAsync(context, Malformed(exception.Message)).ConfigureAwait(false);
            return null;
        }

        await AudioCallProblemWriter.WriteAsync(context, Malformed("The request body was empty.")).ConfigureAwait(false);
        return null;
    }

    private static AudioCallProblem Malformed(string detail) =>
        AudioCallProblem.From(new AudioCallException(AudioCallFailure.InvalidRequest, "The request body is not valid signaling JSON: " + detail));
}
