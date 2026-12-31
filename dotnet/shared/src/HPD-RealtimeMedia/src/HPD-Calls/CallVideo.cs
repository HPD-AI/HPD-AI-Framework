#nullable enable

using System.Runtime.CompilerServices;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Calls;

/// <summary>
/// One video of a call: <see cref="Call.Video"/> (a camera, or an avatar) or <see cref="Call.Screen"/> (a screen share).
/// It is never null, and its endpoints stay the same for the whole call, whatever is turned on and off.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IsSupported"/> says whether the route carries this video and the application enabled it. When it is false,
/// <see cref="Inbound"/> has ended, <see cref="Outbound"/> refuses writes and <see cref="ReadStatesAsync"/> ends at once, so
/// one handler serves every route. It says nothing about the peer: a peer that refuses video, or offers it later, shows in
/// <see cref="State"/>.
/// </para>
/// <para>
/// While <see cref="CallVideoState.CanReceive"/> is false the frames that waited are disposed and a reader waits. The first
/// frame after it returns has <see cref="VideoFrameFlags.Discontinuity"/>.
/// </para>
/// <para>
/// Video that nobody reads is not asked for: until the first read, and after no read for the call's unread timeout, the other
/// side is told to send nothing and nothing is decoded (<see cref="VideoPause.NotRead"/>). A pending read counts as reading,
/// however long it waits. The same holds while <see cref="ReceiveRequest"/> is paused. Each such pause disposes the frames
/// that waited, and the next frame has <see cref="VideoFrameFlags.Discontinuity"/>. The first picture then takes a request, a
/// keyframe and a round trip; a read started early, with no unread timeout, avoids it.
/// </para>
/// <para>
/// A write is taken whether or not the peer is receiving. While it is not (or while nothing sends yet) only the newest
/// frame is kept, and it is sent, as a keyframe, once the peer receives. A picture already sent is sent again when the video
/// moves to a new sender, as after a room rejoins, and not after a time without one. A write is refused only when video is unsupported
/// or over: the call has ended, or sending failed for good. A refused owned frame stays the writer's to dispose:
/// <c>if (!call.Video.Outbound.TryWrite(frame)) frame.Dispose();</c>
/// </para>
/// <para>
/// While <see cref="Call.PlayAsync"/> or <see cref="Call.PlayScreenAsync"/> plays a picture on this video, a write to <see cref="Outbound"/> is taken
/// and dropped, so an idle animation may keep writing; it shows again when the playback ends.
/// </para>
/// <para>
/// A picture that is over is said with <see cref="EndPicture"/>: a viewer then has none, rather than the last one standing
/// still. The next write starts a new one.
/// </para>
/// <para>
/// Disposing <see cref="Inbound"/> or <see cref="Outbound"/> does nothing: the call owns them, and disposes the frames nobody
/// read when it closes.
/// </para>
/// </remarks>
public sealed class CallVideo
{
    private readonly Call call;
    private readonly Lock gate = new();
    private readonly StateBroadcast<CallVideoState> states;
    private readonly Source source;
    private readonly Sink sink;
    private Inbox? inbox;
    private int capacity;
    private int reader;
    private bool completed;
    private bool receiveFailed;
    private bool sendFailed;

    // The newest frame written while nothing could be sent. A pipe of one does the copying, replacing and disposing.
    private BoundedVideoFramePipe? kept;
    private IVideoSink? sender;
    private Action? forceKeyFrame;
    private Func<OwnedVideoFrame, bool>? sendAgain;

    // A picture that a sending end already dealt with, carried to the one that replaces it, and the count of newer pictures
    // that says whether it still is the newest.
    private OwnedVideoFrame? carried;
    private long pictureMark;
    private Action? askKeyFrame;
    private TaskCompletionSource<(int Width, int Height)?>? frameToSend;
    private Action<int, int>? sourceSizeChanged;
    private Func<VideoStatistics>? statisticsSource;
    private VideoStatistics retired = new() { Outbound = new VideoOutboundStatistics { Encodings = [] } };
    private long retiredInboxDrops;
    private long framesWritten;
    private long framesDiscarded;

    // Runs of Call.PlayAsync that play now; while there is one, the application's own writes are taken and dropped.
    private int playing;

    // Whether a picture was taken since the start or since the last end, whether the last end still stands, and an end that
    // waits for the playbacks to be done.
    private bool hasPicture;
    private bool pictureEnded;
    private bool endWaits;
    private Action<bool>? pictureChanged;
    private Action? forgetPicture;

    // A bridge's wish beside the application's (request), the smaller of the two (effective), and whether a bridge asks the
    // source of what is written here for less.
    private VideoReceiveRequest bridgeRequest = VideoReceiveRequest.Full;
    private VideoReceiveRequest effective = VideoReceiveRequest.Full;
    private VideoReceiveRequest peerRequest = VideoReceiveRequest.Full;
    private bool sourceReduced;
    private Action<bool>? sourceReducedChanged;

    // What is received: the directions negotiated, the wish, who reads, and the server's hold. A pause of this side (the wish
    // or nobody reading) starts a generation: the sink of the one before takes nothing any more.
    private bool directionReceive;
    private bool directionSend;
    private VideoReceiveRequest request = VideoReceiveRequest.Full;
    private bool requestSet;
    private bool unread = true;
    private bool reading;
    private long lastReadEnded;
    private TimeSpan? unreadTimeout = TimeSpan.FromSeconds(60);
    private ITimer? unreadTimer;
    private bool unreadTimerArmed;
    private int generation;
    private Receiving? inboundSink;
    private Action? wantedChanged;
    private ILogger? logger;
    private bool ignoredLogged;
    private bool receiveHeld;

    // The reasons of each owner on the sending side.
    private bool sendOff;
    private bool sendRequested;
    private bool sendNotWatched;
    private bool sendBandwidth;
    private int lastWidth;
    private int lastHeight;

    internal CallVideo(Call call)
    {
        this.call = call;
        states = new StateBroadcast<CallVideoState>(call, new CallVideoState { ReceivePause = VideoPause.Off, SendPause = VideoPause.Off }, completed: true);
        source = new Source(this);
        sink = new Sink(this);
    }

    /// <summary>Gets a value indicating whether the route carries this video and the application enabled it; fixed for the call.</summary>
    public bool IsSupported { get; private set; }

    /// <summary>Gets which directions run now.</summary>
    public CallVideoState State => states.Current;

    /// <summary>
    /// Gets or sets what the application wants to receive. It may be set at any time, before there is a picture too, and the
    /// newest value wins. Setting a paused one empties what waits to be read.
    /// </summary>
    public VideoReceiveRequest ReceiveRequest
    {
        get
        {
            lock (gate)
            {
                return request;
            }
        }

        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Action? changed;
            bool log;
            VideoReceiveRequest bounded = value.Bounded();
            lock (gate)
            {
                requestSet = true;
                log = LogIgnoredLocked(value, bounded);
                changed = WantLocked(bounded, unread);
            }

            if (log)
            {
                CallVideoLog.RequestValueIgnored(logger!, call.Id);
            }

            changed?.Invoke();
        }
    }

    /// <summary>
    /// Gets the peer's frames. Each is the reader's to dispose. It has one reader, shared with <see cref="ReadAsync"/>: a
    /// second read while one runs throws <see cref="InvalidOperationException"/>. It ends when the call ends.
    /// </summary>
    public IVideoSource Inbound => source;

    /// <summary>Gets where the frames to send are written.</summary>
    public IVideoSink Outbound => sink;

    /// <summary>
    /// Ends the picture sent: what waits to be sent, and the last picture that would be repeated, are dropped, and the peer
    /// has no picture from then on. The next write starts one, with a keyframe.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In a LiveKit room the track is muted, and unmuted by the next write. A browser is told on the call's control channel,
    /// and HPD's client raises <c>track</c> with a null stream, and again with the stream when the picture starts anew; a page
    /// without that channel keeps the last picture.
    /// </para>
    /// <para>
    /// While <see cref="Call.PlayAsync"/> or <see cref="Call.PlayScreenAsync"/> sends a picture on this video, the playback
    /// goes first: the picture ends once no playback is left, unless a frame was written here meanwhile. A paused playback
    /// does not hold it back.
    /// </para>
    /// <para>
    /// It does nothing on a video that is not supported or is over, before the first write, and a second time in a row.
    /// </para>
    /// </remarks>
    public void EndPicture()
    {
        lock (gate)
        {
            if (IsOver)
            {
                return;
            }

            if (IsPlaybackSendingLocked())
            {
                endWaits = true;
            }
            else
            {
                EndPictureLocked();
            }
        }
    }

    /// <summary>Gets the counters of this video.</summary>
    public VideoStatistics Statistics
    {
        get
        {
            lock (gate)
            {
                VideoStatistics total = VideoStatisticsTotals.Add(retired, statisticsSource?.Invoke());
                VideoSourceStatistics written = total.Outbound.Source;
                return new VideoStatistics
                {
                    Inbound = total.Inbound with
                    {
                        DroppedFrames = total.Inbound.DroppedFrames + retiredInboxDrops + (inbox?.Pipe.DroppedFrameCount ?? 0)
                    },
                    Outbound = new VideoOutboundStatistics
                    {
                        Source = written with
                        {
                            Frames = framesWritten,
                            SkippedFrames = written.SkippedFrames + framesDiscarded + (kept?.DroppedFrameCount ?? 0),
                            Width = lastWidth,
                            Height = lastHeight
                        },
                        Encodings = total.Outbound.Encodings.Count > 0 ? total.Outbound.Encodings : [new VideoEncodingStatistics()]
                    }
                };
            }
        }
    }

    /// <summary>
    /// Reads the state, starting with the current one, until the call closes; when <see cref="IsSupported"/> is false it ends
    /// after the current one. Any number of readers may read at once.
    /// </summary>
    /// <param name="cancellationToken">Stops reading. When it fires because the call ended, the enumeration ends without an exception.</param>
    public IAsyncEnumerable<CallVideoState> ReadStatesAsync(CancellationToken cancellationToken = default) =>
        states.ReadAsync(cancellationToken);

    /// <summary>
    /// Reads the peer's frames until the call ends. Unlike audio, each frame is the reader's: dispose it exactly once. One
    /// reader at a time.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops reading. When it fires because the call ended, the enumeration ends without an exception; otherwise it throws
    /// <see cref="OperationCanceledException"/>.
    /// </param>
    /// <exception cref="InvalidOperationException">Another read of this video is running; thrown when the enumeration starts.</exception>
    public async IAsyncEnumerable<OwnedVideoFrame> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ClaimReader();
        try
        {
            while (true)
            {
                OwnedVideoFrame? frame;
                try
                {
                    frame = await NextAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && call.End is not null)
                {
                    yield break;
                }

                if (frame is not { } next)
                {
                    yield break;
                }

                yield return next;
            }
        }
        finally
        {
            Volatile.Write(ref reader, 0);
        }
    }

    /// <summary>Asks the peer for a keyframe, for a reader that lost its place. Does nothing when nothing is being received.</summary>
    public void RequestKeyFrame()
    {
        lock (gate)
        {
            if (!State.CanReceive || IsPausedHere)
            {
                return;
            }

            try
            {
                askKeyFrame?.Invoke();
            }
            catch (ObjectDisposedException)
            {
                // The receiving end stopped as this was asked: there is nothing to ask any more.
            }
        }
    }

    internal CallVideoRoute Support(int inboundFrameCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inboundFrameCapacity);
        lock (gate)
        {
            if (IsSupported || completed || call.CurrentState != CallState.New)
            {
                throw new InvalidOperationException("Video is enabled once, before the call starts connecting.");
            }

            IsSupported = true;
            capacity = inboundFrameCapacity;
            inbox = new Inbox(new BoundedVideoFramePipe(capacity), discontinuity: false);
            kept = new BoundedVideoFramePipe(1);
            states.Open();
        }

        return new CallVideoRoute(this);
    }

    internal void SetDirections(bool canReceive, bool canSend)
    {
        lock (gate)
        {
            if (!IsSupported || completed)
            {
                return;
            }

            directionReceive = canReceive;
            directionSend = canSend;
            CallVideoState previous = State;
            if (previous.CanReceive && !canReceive && !receiveFailed)
            {
                // What waited is from before the camera went off. A reader waiting on the old pipe moves to the new one.
                EmptyInboxLocked();
            }

            PublishLocked();
            if (!previous.CanSend && State.CanSend)
            {
                StartForwardingLocked();
            }

            SignalFrameToSendLocked();
        }
    }

    internal void SetReceivePaused(VideoPause reason, bool paused)
    {
        if (reason != VideoPause.Bandwidth)
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "A call kind holds the received picture for Bandwidth only.");
        }

        lock (gate)
        {
            receiveHeld = paused;
            PublishLocked();
        }
    }

    internal void SetSendPaused(VideoPause reason, bool paused)
    {
        lock (gate)
        {
            switch (reason)
            {
                case VideoPause.Off:
                    sendOff = paused;
                    break;
                case VideoPause.Requested:
                    sendRequested = paused;
                    break;
                case VideoPause.NotWatched:
                    sendNotWatched = paused;
                    break;
                case VideoPause.Bandwidth:
                    sendBandwidth = paused;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(reason), reason, "The reason is none of the sending side's.");
            }

            PublishLocked();
        }
    }

    internal void SetPeerRequest(VideoReceiveRequest asked)
    {
        ArgumentNullException.ThrowIfNull(asked);
        int? width = asked.MaxWidth > 0 ? asked.MaxWidth : null;
        int? height = asked.MaxHeight > 0 ? asked.MaxHeight : null;
        double? frameRate = asked.MaxFrameRate > 0 ? asked.MaxFrameRate : null;
        lock (gate)
        {
            peerRequest = new VideoReceiveRequest { MaxWidth = width, MaxHeight = height, MaxFrameRate = frameRate, IsPaused = asked.IsPaused };
            sendRequested = asked.IsPaused;
            PublishLocked();
        }
    }

    /// <summary>
    /// Gets or sets what a bridge wants of the peer's picture, beside <see cref="ReceiveRequest"/>, which stays the
    /// application's: the smaller of the two counts in size, frame rate and pause (design V-S8 section 4.3).
    /// </summary>
    internal VideoReceiveRequest BridgeReceiveRequest
    {
        get
        {
            lock (gate)
            {
                return bridgeRequest;
            }
        }

        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Action? changed;
            lock (gate)
            {
                bridgeRequest = value.Bounded();
                changed = WantLocked(request, unread);
            }

            changed?.Invoke();
        }
    }

    /// <summary>
    /// Gets or sets whether a bridge asks the source of what is written here for less than it has, so that a picture that
    /// becomes smaller is the same source's, and is not published again (design V-S8 section 4.3).
    /// </summary>
    internal bool BridgeReducesSource
    {
        get
        {
            lock (gate)
            {
                return sourceReduced;
            }
        }

        set
        {
            lock (gate)
            {
                if (sourceReduced != value)
                {
                    sourceReduced = value;
                    sourceReducedChanged?.Invoke(value);
                }
            }
        }
    }

    internal void AttachSourceReduced(Action<bool>? changed)
    {
        lock (gate)
        {
            sourceReducedChanged = changed;
            if (sourceReduced)
            {
                changed?.Invoke(true);
            }
        }
    }

    internal void AttachPictureEnded(Action<bool>? changed)
    {
        lock (gate)
        {
            pictureChanged = changed;
            if (pictureEnded)
            {
                changed?.Invoke(true);
            }
        }
    }

    /// <summary>Gets a value indicating whether a playback sends a picture here now: it has one and is not paused.</summary>
    internal bool IsPlaybackSending
    {
        get
        {
            lock (gate)
            {
                return IsPlaybackSendingLocked();
            }
        }
    }

    /// <summary>
    /// Writes a bridged picture, as <see cref="Outbound"/> does, except that only a playback that sends drops it: a paused one
    /// does not hold a bridge back (design V-S8 section 4.5). False leaves the frame the caller's.
    /// </summary>
    internal bool TryWriteBridged(in OwnedVideoFrame frame) => Write(frame, bridged: true);

    internal void SetReceiveOptions(VideoReceiveRequest first, TimeSpan? timeout, ILogger? log)
    {
        ArgumentNullException.ThrowIfNull(first);
        if (timeout is { } wait && wait <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The unread timeout must be above zero, or null for never.");
        }

        Action? changed = null;
        bool logIt = false;
        lock (gate)
        {
            logger = log;
            unreadTimeout = timeout;
            if (!requestSet)
            {
                VideoReceiveRequest bounded = first.Bounded();
                logIt = LogIgnoredLocked(first, bounded);
                changed = WantLocked(bounded, unread);
            }
        }

        if (logIt)
        {
            CallVideoLog.RequestValueIgnored(logger!, call.Id);
        }

        changed?.Invoke();
    }

    internal VideoReceiveWanted ReceiveWanted
    {
        get
        {
            lock (gate)
            {
                return new VideoReceiveWanted(effective, !unread);
            }
        }
    }

    internal void AttachReceiveWanted(Action? changed)
    {
        lock (gate)
        {
            wantedChanged = changed;
        }
    }

    internal IOwnedVideoFrameSink InboundSink
    {
        get
        {
            lock (gate)
            {
                return inboundSink ??= new Receiving(this, generation);
            }
        }
    }

    private bool Receive(in OwnedVideoFrame frame, int of)
    {
        lock (gate)
        {
            return of == generation && !IsPausedHere && State.CanReceive && !completed && inbox!.Pipe.TryWrite(frame);
        }
    }

    private bool IsPausedHere => effective.IsPaused || unread;

    // Called with the gate held. The call kind is told after the lock is released, without a value, so that no older one can
    // arrive last.
    private Action? WantLocked(VideoReceiveRequest nextRequest, bool nextUnread)
    {
        request = nextRequest;
        VideoReceiveRequest next = Smaller(nextRequest, bridgeRequest);
        if (effective.Equals(next) && unread == nextUnread)
        {
            return null;
        }

        bool wasPaused = IsPausedHere;
        effective = next;
        unread = nextUnread;
        if (!wasPaused && IsPausedHere)
        {
            generation++;
            inboundSink = null;
            if (IsSupported && !completed && !receiveFailed)
            {
                EmptyInboxLocked();
            }
        }

        PublishLocked();
        return wantedChanged;
    }

    // What both wishes allow. One of them that asks for nothing leaves the other as it is.
    private static VideoReceiveRequest Smaller(VideoReceiveRequest one, VideoReceiveRequest other)
    {
        if (other == VideoReceiveRequest.Full)
        {
            return one;
        }

        if (one == VideoReceiveRequest.Full)
        {
            return other;
        }

        return new VideoReceiveRequest
        {
            MaxWidth = Least(one.MaxWidth, other.MaxWidth),
            MaxHeight = Least(one.MaxHeight, other.MaxHeight),
            MaxFrameRate = Least(one.MaxFrameRate, other.MaxFrameRate),
            IsPaused = one.IsPaused || other.IsPaused
        };

        static T? Least<T>(T? first, T? second) where T : struct, IComparable<T> =>
            first is not { } a ? second : second is not { } b ? first : a.CompareTo(b) <= 0 ? a : b;
    }

    private void EmptyInboxLocked()
    {
        Inbox old = inbox!;
        retiredInboxDrops += old.Pipe.DroppedFrameCount;
        inbox = new Inbox(new BoundedVideoFramePipe(capacity), discontinuity: true);
        Dispose(old.Pipe);
    }

    private bool LogIgnoredLocked(VideoReceiveRequest asked, VideoReceiveRequest bounded)
    {
        if (ReferenceEquals(asked, bounded) || ignoredLogged || logger is null)
        {
            return false;
        }

        ignoredLogged = true;
        return true;
    }

    // Each owner sets its own reasons; the state shows the first in the order of VideoPause.
    private void PublishLocked()
    {
        bool canReceive = directionReceive && !receiveFailed;
        bool canSend = directionSend && !sendFailed;
        states.Set(new CallVideoState
        {
            CanReceive = canReceive,
            CanSend = canSend,
            ReceivePause = !canReceive ? VideoPause.Off
                : effective.IsPaused ? VideoPause.Requested
                : unread ? VideoPause.NotRead
                : receiveHeld ? VideoPause.Bandwidth
                : VideoPause.None,
            SendPause = !canSend || sendOff ? VideoPause.Off
                : sendRequested ? VideoPause.Requested
                : sendNotWatched ? VideoPause.NotWatched
                : sendBandwidth ? VideoPause.Bandwidth
                : VideoPause.None,
            PeerRequest = peerRequest
        });
    }

    private void BeginRead()
    {
        Action? changed = null;
        lock (gate)
        {
            if (!IsSupported || completed)
            {
                return;
            }

            // The timeout ran out and its timer has not fired yet: the pause happened all the same, and nothing from before it
            // is read.
            if (!unread && unreadTimeout is { } timeout && call.Clock.GetElapsedTime(lastReadEnded) >= timeout)
            {
                changed = WantLocked(request, nextUnread: true);
            }

            reading = true;
            changed = WantLocked(request, nextUnread: false) ?? changed;
        }

        changed?.Invoke();
    }

    private void EndRead()
    {
        lock (gate)
        {
            reading = false;
            if (!IsSupported || completed || unreadTimeout is not { } timeout)
            {
                return;
            }

            lastReadEnded = call.Clock.GetTimestamp();

            // One timer for the whole call, armed only when it is not: nothing is allocated for a frame.
            if (!unreadTimerArmed)
            {
                unreadTimerArmed = true;
                unreadTimer ??= call.Clock.CreateTimer(
                    static state => ((CallVideo)state!).CheckUnread(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                unreadTimer.Change(timeout, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void CheckUnread()
    {
        Action? changed;
        lock (gate)
        {
            unreadTimerArmed = false;
            if (completed || reading || unreadTimeout is not { } timeout)
            {
                return;
            }

            TimeSpan left = timeout - call.Clock.GetElapsedTime(lastReadEnded);
            if (left > TimeSpan.Zero)
            {
                unreadTimerArmed = true;
                unreadTimer!.Change(left > TimeSpan.FromMilliseconds(1) ? left : TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
                return;
            }

            changed = WantLocked(request, nextUnread: true);
        }

        changed?.Invoke();
    }

    internal void AttachSourceSize(Action<int, int>? changed)
    {
        lock (gate)
        {
            sourceSizeChanged = changed;
            if (changed is not null && lastWidth != 0)
            {
                changed(lastWidth, lastHeight);
            }
        }
    }

    internal void AttachReceiver(Action? requestKeyFrame)
    {
        lock (gate)
        {
            askKeyFrame = requestKeyFrame;
        }
    }

    internal long PictureMark
    {
        get
        {
            lock (gate)
            {
                return pictureMark;
            }
        }
    }

    // Takes the frame: it waits for the sending end as the newest picture, unless a newer one came since the mark.
    internal void CarryPicture(in OwnedVideoFrame picture, bool sent, long mark)
    {
        lock (gate)
        {
            if (IsSupported && !completed && !sendFailed && !IsOver && mark == pictureMark && kept!.Count == 0 && carried is null)
            {
                if (State.CanSend && sender is not null && (sent && sendAgain is not null ? sendAgain(picture) : sender.TryWrite(picture)))
                {
                    return;
                }

                if (sent)
                {
                    carried = picture;
                    SignalFrameToSendLocked();
                    return;
                }

                if (kept.TryWrite(picture))
                {
                    SignalFrameToSendLocked();
                    return;
                }
            }

            if (!sent)
            {
                // Written, and never sent.
                framesDiscarded++;
            }
        }

        picture.Dispose();
    }

    internal void ForgetPicture()
    {
        lock (gate)
        {
            NewerPictureLocked();
        }
    }

    // A newer picture was taken, or there is none to show any more.
    private void NewerPictureLocked()
    {
        pictureMark++;
        carried?.Dispose();
        carried = null;
    }

    internal void AttachSender(IVideoSink? sink, Action? keyFrame, Func<OwnedVideoFrame, bool>? repeat = null, Action? forget = null)
    {
        lock (gate)
        {
            if (completed || sendFailed)
            {
                return;
            }

            sender = sink;
            forceKeyFrame = keyFrame;
            sendAgain = repeat;
            forgetPicture = forget;
            if (State.CanSend)
            {
                StartForwardingLocked();
            }

            SignalFrameToSendLocked();
        }
    }

    internal Task<(int Width, int Height)?> WaitForFrameToSendAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!IsSupported || completed || sendFailed)
            {
                return Task.FromResult<(int Width, int Height)?>(null);
            }

            frameToSend ??= new TaskCompletionSource<(int Width, int Height)?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<(int Width, int Height)?> waiting = frameToSend.Task;
            SignalFrameToSendLocked();
            return waiting.WaitAsync(cancellationToken);
        }
    }

    internal void FailReceive()
    {
        lock (gate)
        {
            if (!IsSupported || completed || receiveFailed)
            {
                return;
            }

            receiveFailed = true;
            askKeyFrame = null;
            Dispose(inbox!.Pipe);
            PublishLocked();
        }
    }

    internal void FailSend()
    {
        lock (gate)
        {
            if (!IsSupported || completed || sendFailed)
            {
                return;
            }

            sendFailed = true;
            EndSendingLocked();
            PublishLocked();
        }
    }

    internal void SetStatisticsSource(Func<VideoStatistics>? read)
    {
        lock (gate)
        {
            if (statisticsSource?.Invoke() is { } last)
            {
                retired = VideoStatisticsTotals.Add(retired, last);
            }

            statisticsSource = read;
        }
    }

    // The call has closed: what nobody read or sent goes back to its pool, and readers see the end.
    internal void Complete()
    {
        lock (gate)
        {
            if (completed)
            {
                return;
            }

            completed = true;
            askKeyFrame = null;
            wantedChanged = null;
            pictureChanged = null;
            sourceReducedChanged = null;
            unreadTimer?.Dispose();
            if (IsSupported)
            {
                Dispose(inbox!.Pipe);
                EndSendingLocked();
            }
        }

        states.Complete();
    }

    private static void Dispose(BoundedVideoFramePipe pipe)
    {
        ValueTask done = pipe.DisposeAsync();
        System.Diagnostics.Debug.Assert(done.IsCompleted);
    }

    private bool IsOver => !IsSupported || completed || sendFailed || call.CurrentState is CallState.Failed or CallState.Closed;

    internal void BeginPlayback()
    {
        lock (gate)
        {
            playing++;
        }
    }

    internal void EndPlayback()
    {
        lock (gate)
        {
            playing--;
            if (playing == 0 && endWaits && !IsOver)
            {
                EndPictureLocked();
            }
        }
    }

    private bool IsPlaybackSendingLocked() =>
        playing > 0 && !(ReferenceEquals(this, call.Screen) ? call.ScreenAudio : call.Audio).Playback.IsPaused;

    // What waits and what a sending end would repeat go; the call kind tells the peer.
    private void EndPictureLocked()
    {
        endWaits = false;
        if (!hasPicture)
        {
            return;
        }

        hasPicture = false;
        pictureEnded = true;
        DiscardKeptLocked();
        NewerPictureLocked();
        forgetPicture?.Invoke();
        pictureChanged?.Invoke(true);
    }

    // A frame was taken for the peer: a picture runs, again if one had been ended.
    private void PictureTakenLocked()
    {
        hasPicture = true;
        if (pictureEnded)
        {
            pictureEnded = false;
            pictureChanged?.Invoke(false);
        }
    }

    // A frame of a playback's picture: it takes the frame and disposes it unless the sending end does.
    internal void WritePlayback(in OwnedVideoFrame frame, PicturePlayback run)
    {
        if (!frame.Frame.TryValidate(out string? reason))
        {
            frame.Dispose();
            throw new ArgumentException(reason, nameof(frame));
        }

        lock (gate)
        {
            // Asked under the gate, so that a frame of a run that was cut off cannot follow one of the next run.
            if (!run.Stopped && !IsOver)
            {
                if (!State.CanSend)
                {
                    PictureTakenLocked();
                    NewerPictureLocked();
                    Wrote(frame.Frame);
                    framesDiscarded++;
                }
                else if (SendLocked(frame))
                {
                    return;
                }
            }
        }

        frame.Dispose();
    }

    private bool Write(in VideoFrame frame)
    {
        if (!frame.TryValidate(out string? reason))
        {
            throw new ArgumentException(reason, nameof(frame));
        }

        lock (gate)
        {
            if (IsOver)
            {
                return false;
            }

            if (playing > 0)
            {
                // The application's picture goes on: it shows again when the playback ends.
                endWaits = false;
                Wrote(frame);
                framesDiscarded++;
                return true;
            }

            if (State.CanSend && sender is not null && sender.TryWrite(frame))
            {
                DiscardKeptLocked();
            }
            else if (!kept!.TryWrite(frame))
            {
                return false;
            }

            PictureTakenLocked();
            NewerPictureLocked();
            Wrote(frame);
            return true;
        }
    }

    private bool Write(in OwnedVideoFrame frame, bool bridged = false)
    {
        if (frame.Lease is null)
        {
            throw new ArgumentException("An owned frame has a lease.", nameof(frame));
        }

        if (!frame.Frame.TryValidate(out string? reason))
        {
            throw new ArgumentException(reason, nameof(frame));
        }

        lock (gate)
        {
            if (IsOver)
            {
                return false;
            }

            if (bridged ? !IsPlaybackSendingLocked() : playing == 0)
            {
                return SendLocked(frame);
            }

            if (!bridged)
            {
                endWaits = false;
            }

            Wrote(frame.Frame);
            framesDiscarded++;
        }

        frame.Dispose();
        return true;
    }

    // Gives the frame to the sending end, or keeps it as the newest; false leaves it with the caller.
    private bool SendLocked(in OwnedVideoFrame frame)
    {
        VideoFrame written = frame.Frame;
        if (State.CanSend && sender is not null && sender.TryWrite(frame))
        {
            DiscardKeptLocked();
        }
        else if (!kept!.TryWrite(frame))
        {
            return false;
        }

        PictureTakenLocked();
        NewerPictureLocked();
        Wrote(written);
        return true;
    }

    private void Wrote(in VideoFrame frame)
    {
        framesWritten++;
        if (lastWidth != frame.Format.Width || lastHeight != frame.Format.Height)
        {
            lastWidth = frame.Format.Width;
            lastHeight = frame.Format.Height;
            sourceSizeChanged?.Invoke(lastWidth, lastHeight);
        }

        SignalFrameToSendLocked();
    }

    // The sending end takes writes from now on: the picture that waited goes first, as a keyframe.
    private void StartForwardingLocked()
    {
        if (sender is null || completed)
        {
            return;
        }

        forceKeyFrame?.Invoke();
        if (TakeKept() is { } waiting)
        {
            if (!sender.TryWrite(waiting) && !kept!.TryWrite(waiting))
            {
                waiting.Dispose();
            }
        }
        else if (carried is { } picture && (sendAgain?.Invoke(picture) ?? sender.TryWrite(picture)))
        {
            carried = null;
        }
    }

    private OwnedVideoFrame? TakeKept()
    {
        if (kept is null || kept.Count == 0)
        {
            return null;
        }

        // A frame is queued and only this class reads, under its lock: the read has completed.
        ValueTask<OwnedVideoFrame?> read = kept.ReadAsync();
        return read.GetAwaiter().GetResult();
    }

    private void DiscardKeptLocked()
    {
        if (TakeKept() is { } older)
        {
            older.Dispose();
            framesDiscarded++;
        }
    }

    private void EndSendingLocked()
    {
        sender = null;
        forceKeyFrame = null;
        sendAgain = null;
        NewerPictureLocked();
        if (kept!.Count > 0)
        {
            framesDiscarded += kept.Count;
        }

        Dispose(kept);
        frameToSend?.TrySetResult(null);
        frameToSend = null;
    }

    private void SignalFrameToSendLocked()
    {
        if (frameToSend is { } waiting && sender is null && State.CanSend && (kept is { Count: > 0 } || carried is not null))
        {
            frameToSend = null;
            waiting.TrySetResult((lastWidth, lastHeight));
        }
    }

    private void ClaimReader()
    {
        if (Interlocked.CompareExchange(ref reader, 1, 0) != 0)
        {
            throw new InvalidOperationException("A call's video has one reader, and another read of it is running.");
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OwnedVideoFrame?> NextAsync(CancellationToken cancellationToken)
    {
        BeginRead();
        try
        {
            return await TakeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            EndRead();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OwnedVideoFrame?> TakeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Inbox? current;
            lock (gate)
            {
                current = inbox;
            }

            if (current is null)
            {
                return null;
            }

            if (await current.Pipe.ReadAsync(cancellationToken).ConfigureAwait(false) is { } frame)
            {
                if (!current.Discontinuity)
                {
                    return frame;
                }

                current.Discontinuity = false;
                return new OwnedVideoFrame
                {
                    Frame = frame.Frame with { Flags = frame.Frame.Flags | VideoFrameFlags.Discontinuity },
                    Lease = frame.Lease
                };
            }

            lock (gate)
            {
                // The pipe of a direction that went off ends; the reader waits on its successor.
                if (ReferenceEquals(current, inbox))
                {
                    return null;
                }
            }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OwnedVideoFrame?> ReadOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await NextAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref reader, 0);
        }
    }

    // The frames received since the direction last came on. Only the reader touches Discontinuity.
    private sealed class Inbox(BoundedVideoFramePipe pipe, bool discontinuity)
    {
        public BoundedVideoFramePipe Pipe { get; } = pipe;

        public bool Discontinuity = discontinuity;
    }

    private sealed class Source(CallVideo owner) : IVideoSource
    {
        public ValueTask<OwnedVideoFrame?> ReadAsync(CancellationToken cancellationToken = default)
        {
            owner.ClaimReader();
            return owner.ReadOnceAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // The sink of one generation: once this side has paused, it takes nothing more.
    private sealed class Receiving(CallVideo owner, int generation) : IOwnedVideoFrameSink
    {
        public bool TryWrite(in OwnedVideoFrame frame) => owner.Receive(frame, generation);
    }

    private sealed class Sink(CallVideo owner) : IVideoSink
    {
        public bool TryWrite(in VideoFrame frame) => owner.Write(frame);

        public bool TryWrite(in OwnedVideoFrame frame) => owner.Write(frame, bridged: false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
