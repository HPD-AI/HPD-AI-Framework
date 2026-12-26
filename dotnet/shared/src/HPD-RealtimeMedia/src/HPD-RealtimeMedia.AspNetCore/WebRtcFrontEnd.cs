#nullable enable

using HPD.Calls;
using HPD.Calls.WebRTC;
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
    /// Gets the route pattern of the signaling operations, or null for the <c>webRtcPattern</c> of <c>MapCalls</c>
    /// (default <c>/offer</c>). Each WebRTC route needs a pattern of its own.
    /// </summary>
    public string? Pattern { get; init; }

    /// <summary>
    /// Gets whether the signaling operations are published in an OpenAPI document named <see cref="OpenApiDocumentName"/>,
    /// served by <c>app.MapOpenApi()</c>. Off by default.
    /// </summary>
    public bool OpenApi { get; init; }

    /// <summary>Gets the OpenAPI document's name. Default <see cref="CallRoutes.OpenApiDocumentName"/>.</summary>
    public string OpenApiDocumentName { get; init; } = CallRoutes.OpenApiDocumentName;

    /// <summary>
    /// Gets how the caller of an offer is identified, run on the offer request before the call is admitted; its result is
    /// the call's <see cref="Call.From"/>, such as <c>context =&gt; new CallParty { UserId = context.User.Identity?.Name }</c>.
    /// Null leaves <see cref="Call.From"/> null. Renegotiations keep the call's identity.
    /// </summary>
    public Func<HttpContext, CallParty?>? IdentifyCaller { get; init; }

    /// <summary>
    /// Gets the options of each call. Default <see cref="RealtimeMediaDefaults.WebRtc"/>; a
    /// <see cref="WebRtcCallOptions.LoggerFactory"/> left null is filled from the application's services.
    /// </summary>
    public WebRtcCallOptions Calls { get; init; } = RealtimeMediaDefaults.WebRtc;
}

/// <summary>
/// A WebRTC route added with <c>AddWebRtc</c>, resolvable with <c>GetServices&lt;WebRtcRoute&gt;()</c> in the order the
/// routes were added: for signaling an application maps on the same route besides <c>MapCalls</c>, such as an offer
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
    public WebRtcCallEndpoint Endpoint => registration.Get(services).Endpoint;

    /// <summary>
    /// Identifies the caller of a signaling request as the route's own offers do (<see cref="WebRtcRouteOptions.IdentifyCaller"/>),
    /// or null when the route identifies no one.
    /// </summary>
    public CallParty? IdentifyCaller(HttpContext context)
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
                WebRtcCallOptions calls = options.Calls.LoggerFactory is null
                    ? options.Calls with { LoggerFactory = provider.GetService<ILoggerFactory>() }
                    : options.Calls;
                frontEnd = new WebRtcFrontEnd(new WebRtcCallEndpoint(provider.GetRequiredService<CallHost>(), calls), options);
            }

            return frontEnd;
        }
    }
}

/// <summary>Runs a <see cref="WebRtcCallEndpoint"/> as a front end.</summary>
internal sealed class WebRtcFrontEnd(WebRtcCallEndpoint endpoint, WebRtcRouteOptions options) : ICallFrontEnd
{
    private string? mappedPattern;

    public WebRtcCallEndpoint Endpoint { get; } = endpoint;

    public Func<HttpContext, CallParty?>? IdentifyCaller { get; } = options.IdentifyCaller;

    public string Name => options.Pattern is null ? "webrtc" : "webrtc:" + options.Pattern;

    /// <inheritdoc />
    public CallMediaKinds Media =>
        options.Calls.Video is null ? CallMediaKinds.Audio : CallMediaKinds.Audio | CallMediaKinds.Video;

    public IReadOnlyList<ICallDialer> Dialers => [];

    /// <summary>Gets the pattern the route was mapped at, or null before <c>MapCalls</c>.</summary>
    public string? MappedPattern => Volatile.Read(ref mappedPattern);

    public void Mapped(string pattern) => Volatile.Write(ref mappedPattern, pattern);

    public ValueTask StartAsync(CancellationToken cancellationToken) =>
        MappedPattern is null
            ? throw new InvalidOperationException("AddWebRtc added a WebRTC route, but it is not mapped: call app.MapCalls() after builder.Build().")
            : ValueTask.CompletedTask;

    public ValueTask StopAsync(CancellationToken cancellationToken) => Endpoint.DisposeAsync();
}
