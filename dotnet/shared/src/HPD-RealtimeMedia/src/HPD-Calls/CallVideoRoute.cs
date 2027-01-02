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
    /// Says what the peer asks of the picture sent to it (<see cref="CallVideoState.PeerRequest"/>); the newest value replaces
    /// the one before. A paused one holds the sending side with <see cref="VideoPause.Requested"/>, and one that is not ends
    /// that. A size or frame rate of 0 or less is no limit.
    /// </summary>
    public void SetPeerRequest(VideoReceiveRequest request) => video.SetPeerRequest(request);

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
    /// <param name="sendAgain">
    /// Takes a picture carried over from an earlier sink (<see cref="CarryPicture"/>) that had been sent already, and returns
    /// whether it did; null gives it to <paramref name="sink"/> as any frame.
    /// </param>
    /// <param name="forgetPicture">
    /// Called when the application ends the picture (<see cref="CallVideo.EndPicture"/>): the sink drops what it holds, sends no
    /// more of it, and starts the next frame it takes with a keyframe.
    /// </param>
    public void AttachSender(
        IVideoSink? sink, Action? forceKeyFrame, Func<OwnedVideoFrame, bool>? sendAgain = null, Action? forgetPicture = null) =>
        video.AttachSender(sink, forceKeyFrame, sendAgain, forgetPicture);

    /// <summary>
    /// Sets what is told that the picture sent ended (true, <see cref="CallVideo.EndPicture"/>) and, after that, that a new one
    /// began (false), so that the call kind can tell the peer; or null. It is told once as it is set when an end stands. It is
    /// called under the video's lock: it must not block or call back into the call.
    /// </summary>
    public void AttachPictureEnded(Action<bool>? changed) => video.AttachPictureEnded(changed);

    /// <summary>
    /// Sets what is told whether a bridge asks the source of the frames written here for less than it has, or null. While it
    /// does, a picture that becomes smaller is the same source's, and a call kind that published it in its full size keeps
    /// that publication. It is told once as it is set when a bridge does. It is called under the video's lock: it must not block
    /// or call back into the call.
    /// </summary>
    public void AttachSourceReduced(Action<bool>? changed) => video.AttachSourceReduced(changed);

    /// <summary>
    /// Gets where the pictures stand: it changes with every newer frame and with <see cref="ForgetPicture"/>. Read it when a
    /// sending end that will be replaced is detached, and give it to <see cref="CarryPicture"/> with that end's picture.
    /// </summary>
    public long PictureMark => video.PictureMark;

    /// <summary>
    /// Gives back the newest picture of a sending end that another replaces, so that a still picture reaches the new one
    /// without the application writing again. It is disposed instead when a newer frame was written since
    /// <paramref name="mark"/>, the picture was forgotten, or the video sends nothing any more. It is not counted as written.
    /// </summary>
    /// <param name="picture">The picture; the video's from now on.</param>
    /// <param name="sent">Whether the earlier end had sent it or counted it as skipped.</param>
    /// <param name="mark"><see cref="PictureMark"/> as it was when the earlier end was detached.</param>
    public void CarryPicture(in OwnedVideoFrame picture, bool sent, long mark) => video.CarryPicture(picture, sent, mark);

    /// <summary>
    /// Says that nothing carries the video any more: a picture carried over, or still to be, is not shown to who sends it next.
    /// </summary>
    public void ForgetPicture() => video.ForgetPicture();

    /// <summary>
    /// Completes once a frame waits for a sending end: with the size of the newest one, or null once the video sends nothing
    /// any more.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting.</param>
    public Task<(int Width, int Height)?> WaitForFrameToSendAsync(CancellationToken cancellationToken = default) =>
        video.WaitForFrameToSendAsync(cancellationToken);

    /// <summary>
    /// Sets what is told the size of the frames written, when it changes and once as it is set when one was written, or null. It is
    /// called under the video's lock: it must not block or call back into the call.
    /// </summary>
    public void AttachSourceSize(Action<int, int>? changed) => video.AttachSourceSize(changed);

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
