#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;
using HPD.RealtimeMedia.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>Configures a WebRTC signaling route (<c>AddWebRtc</c>).</summary>
public sealed record WebRtcRouteOptions
{
    /// <summary>
    /// Gets the route pattern of the signaling operations, or null for the <c>webRtcPattern</c> of <c>MapAudioCalls</c>
    /// (default <c>/offer</c>). Each WebRTC route needs a pattern of its own.
    /// </summary>
    public string? Pattern { get; init; }

    /// <summary>
    /// Gets whether the signaling operations are published in an OpenAPI document named <see cref="OpenApiDocumentName"/>,
    /// served by <c>app.MapOpenApi()</c>. Off by default.
    /// </summary>
    public bool OpenApi { get; init; }

    /// <summary>Gets the OpenAPI document's name. Default <see cref="AudioCallRoutes.OpenApiDocumentName"/>.</summary>
    public string OpenApiDocumentName { get; init; } = AudioCallRoutes.OpenApiDocumentName;

    /// <summary>
    /// Gets how the caller of an offer is identified, run on the offer request before the call is admitted; its result is
    /// the call's <see cref="AudioCall.From"/>, such as <c>context =&gt; new AudioCallParty { UserId = context.User.Identity?.Name }</c>.
    /// Null leaves <see cref="AudioCall.From"/> null. Renegotiations keep the call's identity.
    /// </summary>
    public Func<HttpContext, AudioCallParty?>? IdentifyCaller { get; init; }

    /// <summary>
    /// Gets the options of each call. Default <see cref="RealtimeMediaDefaults.WebRtc"/>; a
    /// <see cref="WebRtcAudioCallOptions.LoggerFactory"/> left null is filled from the application's services.
    /// </summary>
    public WebRtcAudioCallOptions Calls { get; init; } = RealtimeMediaDefaults.WebRtc;
}

/// <summary>
/// A WebRTC route added with <c>AddWebRtc</c>, resolvable with <c>GetServices&lt;WebRtcRoute&gt;()</c> in the order the
/// routes were added: for signaling an application maps on the same route besides <c>MapAudioCalls</c>, such as an offer
/// whose call joins a conversation the request names.
/// </summary>
public sealed class WebRtcRoute
{
    private readonly WebRtcRegistration registration;
    private readonly IServiceProvider services;

    internal WebRtcRoute(WebRtcRegistration registration, IServiceProvider services, WebRtcRouteOptions options)
    {
        this.registration = registration;
        this.services = services;
        Options = options;
    }

    /// <summary>Gets the route's options.</summary>
    public WebRtcRouteOptions Options { get; }

    /// <summary>Gets the route's endpoint, which answers offers, candidates, and hang-ups.</summary>
    public WebRtcAudioCallEndpoint Endpoint => registration.Get(services).Endpoint;

    /// <summary>
    /// Identifies the caller of a signaling request as the route's own offers do (<see cref="WebRtcRouteOptions.IdentifyCaller"/>),
    /// or null when the route identifies no one.
    /// </summary>
    public AudioCallParty? IdentifyCaller(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Options.IdentifyCaller?.Invoke(context);
    }
}

/// <summary>One <c>AddWebRtc</c>: builds its front end once, when it is first resolved.</summary>
internal sealed class WebRtcRegistration(WebRtcRouteOptions options)
{
    private readonly object gate = new();
    private WebRtcFrontEnd? frontEnd;

    public string? OpenApiDocumentName => options.OpenApi ? options.OpenApiDocumentName : null;

    public string? Pattern => options.Pattern;

    public WebRtcFrontEnd Get(IServiceProvider provider)
    {
        lock (gate)
        {
            if (frontEnd is null)
            {
                WebRtcAudioCallOptions calls = options.Calls.LoggerFactory is null
                    ? options.Calls with { LoggerFactory = provider.GetService<ILoggerFactory>() }
                    : options.Calls;
                frontEnd = new WebRtcFrontEnd(new WebRtcAudioCallEndpoint(provider.GetRequiredService<AudioCallHost>(), calls), options);
            }

            return frontEnd;
        }
    }
}

/// <summary>Runs a <see cref="WebRtcAudioCallEndpoint"/> as a front end.</summary>
internal sealed class WebRtcFrontEnd(WebRtcAudioCallEndpoint endpoint, WebRtcRouteOptions options) : IAudioCallFrontEnd
{
    private string? mappedPattern;

    public WebRtcAudioCallEndpoint Endpoint { get; } = endpoint;

    public Func<HttpContext, AudioCallParty?>? IdentifyCaller { get; } = options.IdentifyCaller;

    public string Name => options.Pattern is null ? "webrtc" : "webrtc:" + options.Pattern;

    public IReadOnlyList<IAudioCallDialer> Dialers => [];

    /// <summary>Gets the pattern the route was mapped at, or null before <c>MapAudioCalls</c>.</summary>
    public string? MappedPattern => Volatile.Read(ref mappedPattern);

    public void Mapped(string pattern) => Volatile.Write(ref mappedPattern, pattern);

    public ValueTask StartAsync(CancellationToken cancellationToken) =>
        MappedPattern is null
            ? throw new InvalidOperationException("AddWebRtc added a WebRTC route, but it is not mapped: call app.MapAudioCalls() after builder.Build().")
            : ValueTask.CompletedTask;

    public ValueTask StopAsync(CancellationToken cancellationToken) => Endpoint.DisposeAsync();
}
