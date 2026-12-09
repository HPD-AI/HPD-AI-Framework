using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace HPD.Agent.Voice.AspNetCore;

/// <summary>Maps the endpoints of the routes added with <see cref="VoiceCallsServiceCollectionExtensions.AddVoiceCalls"/>.</summary>
public static class VoiceCallsEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps WebRTC signalling and carrier webhooks for the call routes. SIP routes need no mapping. Carrier media sockets
    /// need <c>app.UseWebSockets()</c> first.
    /// </summary>
    /// <param name="endpoints">The application.</param>
    /// <param name="webRtcPattern">The pattern of WebRTC routes that do not set their own.</param>
    /// <param name="carrierPattern">The pattern carrier routes are mapped under.</param>
    /// <returns>The conventions of the WebRTC routes, such as <c>RequireAuthorization()</c>.</returns>
    /// <exception cref="InvalidOperationException">Voice calls were not added, or the routes are already mapped.</exception>
    public static IEndpointConventionBuilder MapVoiceCalls(
        this IEndpointRouteBuilder endpoints,
        string webRtcPattern = "/offer",
        string carrierPattern = "/phone")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapAudioCalls(webRtcPattern, carrierPattern);
    }
}
