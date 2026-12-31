#nullable enable

using HPD.Audio.Primitives;

namespace HPD.Calls;

/// <summary>
/// What a call kind drives one <see cref="CallAudio"/> with: its endpoints, directions, the ends that receive and send its
/// frames, its counters, the call kind's pause, and its end. Only the call kind gets one, from <see cref="Call.SupportAudio"/>;
/// the audio ends with the call at the latest.
/// </summary>
/// <remarks>All members may be called from any thread. Each acts on its own audio only.</remarks>
public sealed class CallAudioRoute
{
    internal CallAudioRoute(CallAudio audio) => Audio = audio;

    /// <summary>Gets the audio this route drives.</summary>
    public CallAudio Audio { get; }

    /// <summary>
    /// Gets the PCM format of <see cref="CallAudio.Inbound"/> and <see cref="CallAudio.Outbound"/>, or null before
    /// <see cref="CreateEndpoints"/>.
    /// </summary>
    public AudioFormat? Format => Audio.EndpointFormat;

    /// <summary>
    /// Gets the sink decoded inbound frames go to: the configured sink, or a copy into <see cref="CallAudio.Inbound"/>; either
    /// takes nothing while the call does not receive. Null before <see cref="CreateEndpoints"/>.
    /// </summary>
    public IAudioFrameViewSink? InboundSink => Audio.InboundFrameSink;

    /// <summary>
    /// Sets where received frames go. An audio other than <see cref="Call.Audio"/> starts with no sink and 50 frames;
    /// <see cref="Call.Audio"/> starts with what <see cref="CallOptions.Audio"/> says.
    /// </summary>
    /// <param name="sink">
    /// Takes decoded frames directly, as <see cref="CallAudioOptions.InboundAudioSink"/> does, or null to buffer them for
    /// <see cref="CallAudio.Inbound"/>.
    /// </param>
    /// <param name="frameCapacity">How many decoded frames <see cref="CallAudio.Inbound"/> buffers before dropping.</param>
    /// <exception cref="ArgumentOutOfRangeException">The capacity is not positive.</exception>
    /// <exception cref="InvalidOperationException">The endpoints exist already.</exception>
    public void SetInboundOptions(IAudioFrameViewSink? sink, int frameCapacity) => Audio.SetInboundOptions(sink, frameCapacity);

    /// <summary>
    /// Creates <see cref="CallAudio.Inbound"/> and <see cref="CallAudio.Outbound"/> in one PCM format, before the call is admitted.
    /// A call kind calls it from its constructor or factory, before any media is negotiated if need be; the endpoints then
    /// stay for the whole call, whatever media sessions come and go beneath them, and whichever directions run
    /// (<see cref="SetDirections"/>).
    /// </summary>
    /// <param name="pcm">The format both endpoints carry.</param>
    /// <param name="canReceive">Whether the audio is received at first (<see cref="CallAudio.State"/>).</param>
    /// <param name="canSend">Whether the audio is sent at first.</param>
    /// <exception cref="InvalidOperationException">The endpoints already exist.</exception>
    public void CreateEndpoints(AudioFormat pcm, bool canReceive, bool canSend) => Audio.CreateEndpoints(pcm, canReceive, canSend);

    /// <summary>
    /// Sets the directions the audio runs in now, as the latest negotiation says (<see cref="CallAudio.State"/>). The
    /// endpoints stay the same objects and stay open. While it is not received, the frames that waited are dropped and a
    /// reader waits; while it is not sent, what is written is dropped. After <see cref="EndAsync"/> it does nothing.
    /// </summary>
    /// <param name="canReceive">Whether the peer sends it now.</param>
    /// <param name="canSend">Whether the peer receives it now.</param>
    /// <exception cref="InvalidOperationException">The endpoints do not exist yet.</exception>
    public void SetDirections(bool canReceive, bool canSend) => Audio.SetDirections(canReceive, canSend);

    /// <summary>
    /// Sets where <see cref="CallAudio.Outbound"/> frames go once the outbound path is open (<see cref="OpenOutbound"/>), or
    /// null to send them nowhere. A later call replaces the target, such as a replacement media session; the gate keeps
    /// its state. While the audio is not sent, the sink is kept and attached again once it is.
    /// </summary>
    /// <remarks>
    /// <see cref="CallAudio.Playback"/> follows the sink's own playback timeline when it tracks one (<see cref="IAudioPlaybackTracker"/>):
    /// the sink itself, or <paramref name="playback"/> when the sink wraps the tracking sink in a conversion, such as a
    /// resampler. Otherwise audio counts as played once it is handed to the sink. Replacing or detaching the sink resolves
    /// pending marks as <see cref="AudioPlaybackMarkOutcome.Cleared"/>; the timeline continues from what had played.
    /// </remarks>
    /// <param name="sink">The sink, or null.</param>
    /// <param name="playback">The sink that tracks playback behind <paramref name="sink"/>, or null to use <paramref name="sink"/> itself when it tracks playback.</param>
    public void AttachOutbound(IAudioSink? sink, IAudioPlaybackTracker? playback = null) => Audio.AttachOutbound(sink, playback);

    /// <summary>
    /// Opens the outbound path: from now on <see cref="CallAudio.Outbound"/> frames go to the attached sink. Before it is
    /// called they are dropped, even with a sink attached, so a call kind attaches its media early (for example to
    /// receive early media) and opens the path when the application may be heard: on connect, or when it starts early
    /// media on purpose. Opening an open path does nothing.
    /// </summary>
    public void OpenOutbound() => Audio.OpenOutbound();

    /// <summary>
    /// Sets what <see cref="CallAudio.Statistics"/> reads, or null. It is read for as long as the application holds the call,
    /// also after the call ended.
    /// </summary>
    public void SetStatisticsSource(Func<AudioStatistics>? read) => Audio.SetStatisticsSource(read);

    /// <summary>
    /// Pauses the outbound playbacks for the call kind itself, as <see cref="CallAudio.PauseAsync"/> does, such as
    /// while the call kind's media does not carry the application's audio (a SIP hold). The call kind's pause is separate
    /// from the application's: the playbacks go on once neither holds them. Unlike the application's pause it holds even
    /// with nothing playing, so a playback started meanwhile waits.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting for the outbound path to clear.</param>
    public ValueTask<AudioPlaybackPause> PauseForCallKindAsync(CancellationToken cancellationToken = default) =>
        Audio.PauseForCallKindAsync(cancellationToken);

    /// <summary>Ends the call kind's pause (<see cref="PauseForCallKindAsync"/>).</summary>
    /// <returns>True when the call kind's pause was in effect.</returns>
    public bool ResumeForCallKind() => Audio.ResumeForCallKind();

    /// <summary>
    /// Ends this audio before the call does, and nothing else of the call: both directions of <see cref="CallAudio.State"/>
    /// turn off and its readers end, a reader of <see cref="CallAudio.Inbound"/> takes what had arrived and then sees the end,
    /// <see cref="CallAudio.Outbound"/> refuses writes, and running playbacks end with
    /// <see cref="AudioPlaybackOutcome.CallEnded"/>. A second call does nothing.
    /// </summary>
    public ValueTask EndAsync() => Audio.EndAsync();
}
