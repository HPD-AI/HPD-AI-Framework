#nullable enable

using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Calls;

/// <summary>
/// What a call kind that carries video drives one <see cref="CallVideo"/> with: its directions, the ends that receive and
/// send its frames, its failures and its counters. Only the call kind gets one, from <see cref="Call.SupportVideo"/>; it
/// closes with the call, which ends the video itself.
/// </summary>
/// <remarks>All members may be called from any thread. A delegate or sink given here is called under the video's lock: it must
/// not block or call back into the call.</remarks>
public sealed class CallVideoRoute
{
    private readonly CallVideo video;

    internal CallVideoRoute(CallVideo video) => this.video = video;

    /// <summary>
    /// Gets where received frames go now, to be read from <see cref="CallVideo.Inbound"/>. It takes no frame while the call does
    /// not receive or this side has paused; a frame it refuses stays the writer's. Each pause of this side makes a new one,
    /// and the one before takes nothing any more, so that no frame from before a pause is read after it: get it again when
    /// <see cref="ReceiveWanted"/> changed.
    /// </summary>
    public IOwnedVideoFrameSink InboundSink => video.InboundSink;

    /// <summary>
    /// Applies what a negotiation or a server says now. A direction that is off shows as <see cref="VideoPause.Off"/>, and a
    /// failed one stays off.
    /// </summary>
    public void SetDirections(bool canReceive, bool canSend) => video.SetDirections(canReceive, canSend);

    /// <summary>
    /// Says that a server holds the peer's picture back (<see cref="VideoPause.Bandwidth"/>), or no longer does. What has
    /// arrived stays.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The reason is another one: those are the video's own.</exception>
    public void SetReceivePaused(VideoPause reason, bool paused) => video.SetReceivePaused(reason, paused);

    /// <summary>
    /// Sets or clears one reason why no picture leaves: <see cref="VideoPause.Off"/> while the call is not connected,
    /// <see cref="VideoPause.Requested"/> by the peer, <see cref="VideoPause.NotWatched"/>, or
    /// <see cref="VideoPause.Bandwidth"/>. Each has one owner, which sets and clears only its own.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The reason is none of the sending side's.</exception>
    public void SetSendPaused(VideoPause reason, bool paused) => video.SetSendPaused(reason, paused);

    /// <summary>
    /// Sets the first <see cref="CallVideo.ReceiveRequest"/>, which one the application has set keeps, how long after the last
    /// read the video counts as unread (null for never), and where a value out of bounds is logged. A call kind calls it
    /// before the call is handed to the application.
    /// </summary>
    public void SetReceiveOptions(VideoReceiveRequest first, TimeSpan? unreadTimeout, ILogger? logger = null) =>
        video.SetReceiveOptions(first, unreadTimeout, logger);

    /// <summary>
    /// Gets what to ask the other side for now. Read it when the callback of <see cref="AttachReceiveWanted"/> says it
    /// changed, from one place, so that an older value can never arrive last.
    /// </summary>
    public VideoReceiveWanted ReceiveWanted => video.ReceiveWanted;

    /// <summary>
    /// Sets what is called, outside the video's lock, after <see cref="ReceiveWanted"/> may have changed, or null. It carries no
    /// value. It runs on the thread that made the change and must not block.
    /// </summary>
    public void AttachReceiveWanted(Action? changed) => video.AttachReceiveWanted(changed);

    /// <summary>Sets how <see cref="CallVideo.RequestKeyFrame"/> asks the peer, or null once nothing receives.</summary>
    public void AttachReceiver(Action? requestKeyFrame) => video.AttachReceiver(requestKeyFrame);

    /// <summary>
    /// Sets where written frames go while the call can send, or null to detach. Each time frames start to flow to a sink,
    /// <paramref name="forceKeyFrame"/> is called first and the newest frame that waited is written next.
    /// </summary>
    /// <param name="sink">The sending end. A frame it refuses is kept, as one written with no sink is.</param>
    /// <param name="forceKeyFrame">Makes the next frame the sink takes a keyframe.</param>
    public void AttachSender(IVideoSink? sink, Action? forceKeyFrame) => video.AttachSender(sink, forceKeyFrame);

    /// <summary>
    /// Waits until a frame waits that the call can send and no sink is attached, so that a call kind makes its sending end
    /// with the first picture and not before.
    /// </summary>
    /// <returns>True when a frame waits; false when this video will send no more.</returns>
    public Task<bool> WaitForFrameToSendAsync(CancellationToken cancellationToken = default) =>
        video.WaitForFrameToSendAsync(cancellationToken);

    /// <summary>Ends receiving for good: <see cref="CallVideoState.CanReceive"/> stays false and a reader's enumeration ends.</summary>
    public void FailReceive() => video.FailReceive();

    /// <summary>Ends sending for good: <see cref="CallVideoState.CanSend"/> stays false and writes are refused.</summary>
    public void FailSend() => video.FailSend();

    /// <summary>
    /// Sets what <see cref="CallVideo.Statistics"/> reads from the ends, or null. The counters of the source replaced are read
    /// once more and kept, so replace a source while it can still be read. The call adds what it counts itself: the frames
    /// written, those it replaced or discarded, their size, and the frames a slow reader lost.
    /// </summary>
    public void SetStatisticsSource(Func<VideoStatistics>? read) => video.SetStatisticsSource(read);
}
