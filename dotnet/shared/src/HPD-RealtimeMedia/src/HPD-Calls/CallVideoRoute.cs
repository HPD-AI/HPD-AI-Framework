#nullable enable

using HPD.Video.Primitives;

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

    internal CallVideoRoute(CallVideo video)
    {
        this.video = video;
        InboundSink = new Receiving(video);
    }

    /// <summary>
    /// Gets where received frames go, to be read from <see cref="CallVideo.Inbound"/>. It takes no frame while the call does
    /// not receive; a frame it refuses stays the writer's.
    /// </summary>
    public IOwnedVideoFrameSink InboundSink { get; }

    /// <summary>
    /// Applies what a negotiation or a server says now. <see cref="CallVideoState.IsSendPaused"/> is forced true without
    /// <see cref="CallVideoState.CanSend"/>, <see cref="CallVideoState.IsReceivePaused"/> false without
    /// <see cref="CallVideoState.CanReceive"/>, and a failed direction stays off.
    /// </summary>
    public void SetState(CallVideoState state) => video.SetState(state);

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

    private sealed class Receiving(CallVideo video) : IOwnedVideoFrameSink
    {
        public bool TryWrite(in OwnedVideoFrame frame) => video.Receive(frame);
    }
}
