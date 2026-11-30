#nullable enable

using HPD.Audio.Calls;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.RealtimeMedia.Hosting;

/// <summary>
/// The audio calls of an application, as <c>AddAudioCalls</c> returns them: routes are added to it (<c>AddSip</c>, and in
/// ASP.NET Core <c>AddWebRtc</c>, <c>AddTwilio</c>, and <c>AddCarriers</c>), and every route's calls run through the one
/// handler.
/// </summary>
public interface IAudioCallsBuilder
{
    /// <summary>Gets the application's services.</summary>
    IServiceCollection Services { get; }
}

/// <summary>
/// A route that admits calls into the application's <see cref="AudioCallHost"/>, such as a SIP endpoint, the WebRTC signaling
/// endpoint, or the carrier endpoint. The audio calls hosted service starts every front end with the application, in the order
/// they were added, and stops them in reverse order when it stops.
/// </summary>
/// <remarks>
/// Route packages add their front ends with <see cref="AudioCallsBuilderExtensions.AddFrontEnd"/>. A front end is resolved
/// before any front end starts, so a front end that builds its route when it is created reports invalid options before
/// anything listens.
/// </remarks>
public interface IAudioCallFrontEnd
{
    /// <summary>Gets the front end's name in logs, such as <c>sip:trunks</c> or <c>webrtc</c>; unique among the front ends.</summary>
    string Name { get; }

    /// <summary>Gets the dialers of the routes this front end places calls on, or an empty list when it places none.</summary>
    IReadOnlyList<IAudioCallDialer> Dialers { get; }

    /// <summary>Starts admitting calls: binds listeners, registers trunks, or opens routes.</summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    ValueTask StartAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Stops admitting calls and ends the calls this front end admitted or placed with <see cref="AudioCallEnd.HostStopped"/>.
    /// The host and the other front ends keep running.
    /// </summary>
    /// <param name="cancellationToken">Signals that the application's shutdown timeout has passed.</param>
    ValueTask StopAsync(CancellationToken cancellationToken);
}

/// <summary>The front end registrations of an application, in the order they were added.</summary>
internal sealed class AudioCallFrontEndRegistration(Func<IServiceProvider, IAudioCallFrontEnd> factory)
{
    public Func<IServiceProvider, IAudioCallFrontEnd> Factory { get; } = factory;
}

/// <summary>The builder <c>AddAudioCalls</c> returns.</summary>
internal sealed class AudioCallsBuilder(IServiceCollection services) : IAudioCallsBuilder
{
    public IServiceCollection Services { get; } = services;
}

/// <summary>Marks the services that already have audio calls, so <c>AddAudioCalls</c> runs once.</summary>
internal sealed class AudioCallsMarker;
