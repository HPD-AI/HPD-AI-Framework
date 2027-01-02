#nullable enable

using HPD.Video.Primitives;

namespace HPD.Calls;

/// <summary>
/// One call as a bridge holds it (design V-S8 sections 4.3 to 4.5): what only the one bridge of a call may do with its
/// pictures, and what it has to see of the call's playbacks. A call is taken by one at a time (<see cref="TryClaim"/>);
/// disposing gives it back. An application's own <see cref="CallVideo.ReceiveRequest"/> is not touched by it.
/// </summary>
public sealed class CallBridgeLeg : IDisposable
{
    private int disposed;

    private CallBridgeLeg(Call call) => Call = call;

    /// <summary>Gets the call.</summary>
    public Call Call { get; }

    /// <summary>Gets the clock the call is paced with, which the clock of a pair measures its limits by.</summary>
    public TimeProvider TimeProvider => Call.Clock;

    /// <summary>Takes the call for one bridge; null while another has it.</summary>
    public static CallBridgeLeg? TryClaim(Call call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return Interlocked.CompareExchange(ref call.Bridged, 1, 0) == 0 ? new CallBridgeLeg(call) : null;
    }

    /// <summary>
    /// Gets a value indicating whether a playback sends on this audio now, and is not paused: what a bridge would send there
    /// is dropped meanwhile.
    /// </summary>
    public bool IsPlaybackSending(CallAudio audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        return audio.IsPlaybackSending;
    }

    /// <summary>
    /// Gets a value indicating whether a playback sends a picture on this video now, and is not paused: what
    /// <see cref="TryWrite"/> takes is dropped meanwhile.
    /// </summary>
    public bool IsPlaybackSending(CallVideo video) => Own(video).IsPlaybackSending;

    /// <summary>
    /// Sets what the bridge wants of the peer's picture, beside <see cref="CallVideo.ReceiveRequest"/>: the smaller of the two
    /// counts in size, frame rate and pause. <see cref="VideoReceiveRequest.Full"/> asks for nothing less.
    /// </summary>
    public void SetReceiveRequest(CallVideo video, VideoReceiveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        CallVideo own = Own(video);
        if (Volatile.Read(ref disposed) == 0)
        {
            own.BridgeReceiveRequest = request;
        }
    }

    /// <summary>
    /// Says whether the bridge asks the source of what it writes to this video for less than the source has. A picture that
    /// becomes smaller meanwhile is the same source's: what was published of it keeps its size, and is not published again.
    /// </summary>
    public void SetReducesSource(CallVideo video, bool reduces)
    {
        CallVideo own = Own(video);
        if (Volatile.Read(ref disposed) == 0)
        {
            own.BridgeReducesSource = reduces;
        }
    }

    /// <summary>
    /// Writes a picture to the peer, as <see cref="CallVideo.Outbound"/> does, except that only a playback that sends drops it:
    /// a paused one does not hold a bridge back. False leaves the frame the caller's.
    /// </summary>
    public bool TryWrite(CallVideo video, in OwnedVideoFrame frame)
    {
        CallVideo own = Own(video);
        return Volatile.Read(ref disposed) == 0 && own.TryWriteBridged(frame);
    }

    /// <summary>Gives the call back, and takes the bridge's wishes off its pictures.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        foreach (CallVideo video in (ReadOnlySpan<CallVideo>)[Call.Video, Call.Screen])
        {
            video.BridgeReceiveRequest = VideoReceiveRequest.Full;
            video.BridgeReducesSource = false;
        }

        Volatile.Write(ref Call.Bridged, 0);
    }

    private CallVideo Own(CallVideo video)
    {
        ArgumentNullException.ThrowIfNull(video);
        return ReferenceEquals(video, Call.Video) || ReferenceEquals(video, Call.Screen)
            ? video
            : throw new ArgumentException("The video is another call's.", nameof(video));
    }
}
