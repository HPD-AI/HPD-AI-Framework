#nullable enable

using HPD.Audio.Calls;
using HPD.RealtimeMedia.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the routes of an application's audio calls.</summary>
public static class AudioCallsEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps every browser and carrier route added to <c>AddAudioCalls</c>: for each WebRTC route, <c>POST</c>, <c>PATCH</c>, and
    /// <c>DELETE</c> at its pattern (default <paramref name="webRtcPattern"/>); for carriers, each carrier's webhook
    /// (<c>POST {carrierPattern}/{carrier}</c>), its media WebSocket, and its extra webhooks, such as Twilio's status
    /// callback. SIP routes need no mapping.
    /// </summary>
    /// <param name="endpoints">The application.</param>
    /// <param name="webRtcPattern">The pattern of WebRTC routes that do not set their own.</param>
    /// <param name="carrierPattern">The pattern carrier routes are mapped under.</param>
    /// <returns>
    /// The conventions of the WebRTC routes, such as <c>RequireAuthorization()</c> or <c>RequireRateLimiting(...)</c>. They do not
    /// apply to carrier routes: carriers authenticate by signing their requests, so those routes allow anonymous callers and check
    /// every signature.
    /// </returns>
    /// <remarks>
    /// Carrier media sockets need the WebSocket middleware: call <c>app.UseWebSockets()</c> before mapping. Without it, each
    /// media socket is refused with a 400 problem naming <c>UseWebSockets</c>, and the first refusal is logged as an error.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Audio calls are not added, or the routes are already mapped.</exception>
    public static IEndpointConventionBuilder MapAudioCalls(this IEndpointRouteBuilder endpoints, string webRtcPattern = "/offer", string carrierPattern = "/phone")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(webRtcPattern);
        ArgumentException.ThrowIfNullOrEmpty(carrierPattern);
        IServiceProvider services = endpoints.ServiceProvider;
        if (services.GetService<AudioCallHost>() is null)
        {
            throw new InvalidOperationException("Audio calls are not added: call builder.Services.AddAudioCalls(...) before builder.Build().");
        }

        RouteGroupBuilder webRtc = endpoints.MapGroup(string.Empty);
        var patterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (WebRtcRegistration registration in services.GetServices<WebRtcRegistration>())
        {
            WebRtcFrontEnd frontEnd = registration.Get(services);
            if (frontEnd.MappedPattern is not null)
            {
                throw new InvalidOperationException("The audio call routes are already mapped; call MapAudioCalls once.");
            }

            string pattern = registration.Pattern ?? webRtcPattern;
            if (!patterns.Add(pattern))
            {
                throw new InvalidOperationException($"Two WebRTC routes map at '{pattern}'; give each AddWebRtc its own Pattern.");
            }

            WebRtcRoutes.Map(webRtc, pattern, frontEnd);
            frontEnd.Mapped(pattern);
        }

        if (services.GetService<CarrierRegistration>() is { } carriers)
        {
            ILogger logger = (services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger("HPD.RealtimeMedia.AspNetCore.CarrierRoutes");
            CarrierFrontEnd frontEnd = carriers.Get(services);
            frontEnd.Map(carrierPattern);
            CarrierRoutes.Map(endpoints, carrierPattern, frontEnd, logger);
        }

        return webRtc;
    }
}
