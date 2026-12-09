using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HPD.Audio.Calls;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Voice.AspNetCore;

/// <summary>Maps the endpoints of the routes added with <see cref="VoiceCallsServiceCollectionExtensions.AddVoiceCalls"/>.</summary>
public static class VoiceCallsEndpointRouteBuilderExtensions
{
    /// <summary>The pattern of a browser call on a thread, beside the thread's <c>/inputs</c> and <c>/events</c>.</summary>
    public const string ThreadCallPattern = "/sessions/{sessionId}/threads/{threadId}/voice";

    /// <summary>
    /// Maps WebRTC signalling and carrier webhooks for the call routes, and, when a WebRTC route was added, browser calls
    /// on a thread at <see cref="ThreadCallPattern"/>. SIP routes need no mapping. Carrier media sockets need
    /// <c>app.UseWebSockets()</c> first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>POST /sessions/{sessionId}/threads/{threadId}/voice</c> takes the browser's WebRTC offer, the body
    /// <c>POST {webRtcPattern}</c> takes, and an optional <c>agentId</c> query parameter. The session, thread and agent
    /// are checked as for <c>/inputs</c>, then the call joins the thread
    /// (<see cref="VoiceRuntimeExtensions.AnswerCallAsync(AgentRuntime, AudioCall, ThreadKey, string?, CancellationToken)"/>):
    /// its own channel <c>("call", callId)</c> attached to the thread, not persisted. The caller is identified by the
    /// WebRTC route's <see cref="WebRtcRouteOptions.IdentifyCaller"/>, as on its own offers. The answer is the WebRTC
    /// answer and the call's id (<c>{"sdp", "type", "pc_id"}</c>). <c>PATCH</c> (candidates) and <c>DELETE</c> (hang-up)
    /// at the same path act on a call by its id, as they do at <c>{webRtcPattern}</c>, so a realtime client pointed at
    /// the thread's path works unchanged. Refusals are <see cref="AudioCallProblem"/> bodies: <c>not_found</c> (404) for a
    /// session, thread or agent that does not exist, <c>invalid_state</c> (409) when a call is live on the thread.
    /// </para>
    /// <para>
    /// The thread routes use the first WebRTC route added (<c>AddWebRtc</c>). They sit at the root of
    /// <paramref name="endpoints"/>: when the agent API is mapped under a prefix (<c>MapHPDAgent</c> with a
    /// <c>RoutePrefix</c>), map the calls in a group with the same prefix, so the thread's <c>/voice</c> sits beside its
    /// <c>/inputs</c>.
    /// </para>
    /// </remarks>
    /// <param name="endpoints">The application.</param>
    /// <param name="webRtcPattern">The pattern of WebRTC routes that do not set their own.</param>
    /// <param name="carrierPattern">The pattern carrier routes are mapped under.</param>
    /// <returns>
    /// The conventions of the WebRTC routes and the thread routes, such as <c>RequireAuthorization()</c>: who may call
    /// which thread is the application's authorization, as for the thread's other endpoints.
    /// </returns>
    /// <exception cref="InvalidOperationException">Voice calls were not added, or the routes are already mapped.</exception>
    public static IEndpointConventionBuilder MapVoiceCalls(
        this IEndpointRouteBuilder endpoints,
        string webRtcPattern = "/offer",
        string carrierPattern = "/phone")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var signalling = endpoints.MapAudioCalls(webRtcPattern, carrierPattern);
        var services = endpoints.ServiceProvider;
        if (services.GetService<VoiceCallsRuntime>() is not { } runtime ||
            services.GetServices<WebRtcRoute>().FirstOrDefault() is not { } route)
            return signalling;

        var threads = endpoints.MapGroup(ThreadCallPattern);
        threads.MapPost("", (HttpContext context) => OfferAsync(context, runtime, route));
        threads.MapPatch("", (HttpContext context) => CandidatesAsync(context, route));
        threads.MapDelete("", (HttpContext context) => HangUpAsync(context, route));
        threads.ExcludeFromDescription();
        return new Conventions(signalling, threads);
    }

    private static async Task OfferAsync(HttpContext context, VoiceCallsRuntime runtime, WebRtcRoute route)
    {
        if (await ReadAsync(context, WebRtcAudioCallJsonContext.Default.WebRtcOfferRequest).ConfigureAwait(false) is not { } request)
            return;
        var thread = new ThreadKey(RouteValue(context, "sessionId"), RouteValue(context, "threadId"));
        var agentId = context.Request.Query["agentId"].ToString() is { Length: > 0 } named ? named : null;
        if (agentId is not null && string.IsNullOrWhiteSpace(agentId))
        {
            await WriteAsync(context, new AudioCallException(AudioCallFailure.InvalidRequest, "agentId is blank.")).ConfigureAwait(false);
            return;
        }

        try
        {
            // The caller is identified on the offer request, as the WebRTC route's own offers are.
            var answer = await runtime.Resolve(context.RequestServices).AnswerWebRtcOfferAsync(
                    request,
                    route.IdentifyCaller(context),
                    thread,
                    agentId,
                    route.Endpoint,
                    context.RequestAborted)
                .ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status200OK;
            await context.Response.WriteAsJsonAsync(
                    answer, WebRtcAudioCallJsonContext.Default.WebRtcOfferResponse, cancellationToken: context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (AudioCallException exception)
        {
            await WriteAsync(context, exception).ConfigureAwait(false);
        }
    }

    private static async Task CandidatesAsync(HttpContext context, WebRtcRoute route)
    {
        if (await ReadAsync(context, WebRtcAudioCallJsonContext.Default.WebRtcCandidateRequest).ConfigureAwait(false) is not { } request)
            return;
        try
        {
            await route.Endpoint.HandleCandidatesAsync(request, context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (AudioCallException exception)
        {
            await WriteAsync(context, exception).ConfigureAwait(false);
        }
    }

    private static async Task HangUpAsync(HttpContext context, WebRtcRoute route)
    {
        if (await ReadAsync(context, WebRtcAudioCallJsonContext.Default.WebRtcHangUpRequest).ConfigureAwait(false) is not { } request)
            return;
        try
        {
            await route.Endpoint.HandleHangUpAsync(request, context.RequestAborted).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (AudioCallException exception)
        {
            await WriteAsync(context, exception).ConfigureAwait(false);
        }
    }

    // Route values arrive still escaped where ASP.NET leaves them so (%2F); the thread endpoints unescape them the same way.
    private static string RouteValue(HttpContext context, string name) =>
        Uri.UnescapeDataString(context.Request.RouteValues[name]?.ToString() ?? string.Empty);

    private static async Task<T?> ReadAsync<T>(HttpContext context, JsonTypeInfo<T> type)
        where T : class
    {
        string detail;
        try
        {
            if (await context.Request.ReadFromJsonAsync(type, context.RequestAborted).ConfigureAwait(false) is { } value)
                return value;
            detail = "The request body was empty.";
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or BadHttpRequestException)
        {
            detail = exception.Message;
        }

        await WriteAsync(context, new AudioCallException(
                AudioCallFailure.InvalidRequest, "The request body is not valid signaling JSON: " + detail))
            .ConfigureAwait(false);
        return null;
    }

    private static Task WriteAsync(HttpContext context, AudioCallException exception)
    {
        var problem = AudioCallProblem.From(exception);
        context.Response.StatusCode = problem.Status;
        return context.Response.WriteAsJsonAsync(
            problem, AudioCallProblemJsonContext.Default.AudioCallProblem, "application/problem+json", context.RequestAborted);
    }

    /// <summary>Applies each convention to the signalling routes and the thread routes.</summary>
    private sealed class Conventions(IEndpointConventionBuilder signalling, IEndpointConventionBuilder threads)
        : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention)
        {
            signalling.Add(convention);
            threads.Add(convention);
        }

        public void Finally(Action<EndpointBuilder> finallyConvention)
        {
            signalling.Finally(finallyConvention);
            threads.Finally(finallyConvention);
        }
    }
}
