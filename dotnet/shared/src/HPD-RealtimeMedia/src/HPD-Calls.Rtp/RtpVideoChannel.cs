#nullable enable

using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Video.Codecs;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;
using System.Threading.Channels;

namespace HPD.Calls.Rtp;

/// <summary>Which video of a call a <see cref="RtpVideoChannel"/> carries.</summary>
public enum RtpVideoRole
{
    /// <summary><see cref="Call.Video"/>: a camera, or an avatar. It gives way first on a bad path.</summary>
    Camera,

    /// <summary><see cref="Call.Screen"/>: a screen share, sent before the camera on a bad path.</summary>
    Screen
}

/// <summary>
/// Joins one <see cref="CallVideo"/> to the video pipelines of the video sections that carry it now: one that receives,
/// made when a negotiation first lets the call receive, and one that sends, made with the first frame written while the call
/// can send. A call kind that publishes its picture only once there is one (LiveKit) gives the channel the way to: the video
/// can then be written before there is a section, and the first frame asks for it, with its size. It names no signaling: the call kind says what was negotiated (<see cref="UpdateAsync"/>) and when the
/// transport can carry media (<see cref="Start"/>), and disposes it before it disposes the transport.
/// </summary>
/// <remarks>
/// <para>
/// A direction that ends keeps its pipeline idle, so that a camera that comes back is quick. A sender or receiver other than
/// the one before, which is another section, gets new pipelines; the counters of the old ones stay in
/// <see cref="CallVideo.Statistics"/>. A pipeline that fails ends that direction for good, and neither ends the call nor
/// touches its audio.
/// </para>
/// <para>
/// What the application wants to receive (<see cref="CallVideoRoute.ReceiveWanted"/>) is followed by one loop, so that the
/// newest value is the one in force: a paused or unread video is not decoded and no keyframes are asked for, and frames above
/// its frame rate are dropped after decoding. A call kind that can ask the peer for less gives the channel the way to.
/// What a peer asks for in turn goes to <see cref="SetPeerRequest"/>.
/// </para>
/// <para>All members may be called from any thread; <see cref="UpdateAsync"/> and disposal one at a time.</para>
/// </remarks>
public sealed class RtpVideoChannel : IAsyncDisposable
{
    private readonly CallVideoRoute route;
    private readonly RtpVideoOptions options;
    private readonly VideoSendOptions send;
    private readonly string scalabilityMode;
    private readonly RtpVideoRole role;
    private readonly RtpVideoBudget budget;
    private readonly RtpCaptureTimeline captureTimeline;
    private readonly TimeProvider time;
    private readonly ILoggerFactory? loggerFactory;
    private readonly CancellationTokenSource stop = new();

    // The channel's state. The route's methods are called under it, so nothing the route calls under its video's lock takes it.
    private readonly Lock gate = new();

    // The counters, which the route reads under its video's lock: the pipelines that count, and what the disposed ones counted.
    private readonly Lock counting = new();
    private readonly List<Counted> counted = [];
    private VideoStatistics retired = new() { Outbound = new VideoOutboundStatistics { Encodings = [] } };
    private Meter inboundBytes;
    // One for each encoding, by its rid and its codec.
    private readonly List<EncodingMeter> outboundBytes = [];
    private Meter sourceFrames;
    private Meter decodedFrames;

    private RtpVideoMediaMap? sendMap;
    private RtpVideoMediaMap? receiveMap;
    private RtpSender? sender;
    private RtpReceiver? receiver;
    private Counted? receiving;
    private Counted? sending;

    // The same pictures in another codec, for who cannot read the first; only beside a sender.
    private RtpVideoMediaMap? backupMap;
    private RtpSender? backupSender;
    private Counted? backup;
    private Forked? outbound;
    private bool running;
    private bool mediaUp = true;
    private bool publishAsked;
    private readonly Func<int, int, CancellationToken, Task>? publish;
    private readonly int minimumPictureSide;
    private LargeEnough? filtered;
    private bool receiveFailed;
    private bool sendFailed;
    private bool disposed;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task sendLoop = Task.CompletedTask;
    private Task retiring = Task.CompletedTask;
    private readonly Channel<bool> wantedChanged = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Action<VideoReceiveWanted>? askPeer;
    private readonly Task followLoop;
    private readonly bool keepSizesAlive;

    // The size a publication was asked for, and the watch for a source that has outgrown it. A leaf lock: the route tells the size under
    // its video's lock.
    private readonly Lock sizes = new();
    private readonly Action<int, int>? outgrown;

    // What the peer asked of the picture it is sent, and the sender it applies to; under the sizes lock, since the scale follows the
    // size of the frames written.
    private VideoReceiveRequest peerRequest = VideoReceiveRequest.Full;
    private RtpSender? peerSender;
    private RtpSender? peerBackup;
    private ITimer? outgrowTimer;
    private (int Width, int Height) published;
    private (int Width, int Height) written;
    private bool outgrowing;

    // While a bridge asks the source for less, and after it stopped until the source is full again, the publication keeps the size
    // it has (design V-S8 section 4.3); the encodings are then scaled so that each still is the size it was published in. Under the
    // sizes lock, with what the encodings were scaled by before, while they are scaled so.
    private bool reducedByBridge;
    private bool keepingSize;
    private ITimer? keepTimer;
    private double?[]? publishedScales;
    private double?[]? backupScales;

    /// <summary>Initializes the channel of one video of a call.</summary>
    /// <param name="route">The video's route, from <see cref="Call.SupportVideo"/>.</param>
    /// <param name="options">The call's video options.</param>
    /// <param name="role">Which video it is.</param>
    /// <param name="budget">What the videos of the call share; one per call.</param>
    /// <param name="captureTimeline">The timeline of what the call receives, the one its audio has too.</param>
    /// <param name="time">The clock of the pipelines.</param>
    /// <param name="loggerFactory">The factory of the pipelines' loggers, or null.</param>
    /// <param name="askPeer">
    /// Tells the other side what is wanted now, for a call kind whose signaling can say it; null otherwise. It is called from
    /// one loop, first with the value at the start and then with each newer one, never with an older one after a newer one. It
    /// must not block or throw.
    /// </param>
    /// <param name="publish">
    /// For a call kind that has no section until there is a picture: asks it to publish one of the given width and height,
    /// which it then gives to <see cref="UpdateAsync"/>, or ends with <see cref="FailSending"/>. Called once, with the size of
    /// the first frame, once <see cref="Start"/> was called; it may wait, and is cancelled when the channel is disposed. Null
    /// where a negotiation decides the sections.
    /// </param>
    /// <param name="minimumPictureSide">
    /// Received pictures narrower or lower than this are dropped: a LiveKit server sends tiny blank frames when a track ends.
    /// </param>
    /// <param name="outgrown">
    /// For a call kind with <paramref name="publish"/>: told the size of the frames written when, for 2 s, it has been one that the
    /// publication does not serve, since it is sent in another number of sizes (<see cref="VideoSendSizes"/>) or its long side is under
    /// half or over twice the published one. The call kind then publishes again with that size, which the channel holds as the published
    /// one from then on. It is called from a timer and must not block or throw.
    /// </param>
    /// <param name="pictureEnded">
    /// Told that the application ended the picture sent (true) and, after that, that a new one began (false), for a call kind
    /// that can tell the other side. It is called under the video's lock and must not block or call back into the call.
    /// </param>
    /// <param name="keepSizesAlive">
    /// Whether each size is kept from going quiet (<see cref="VideoPipelineOptions.KeepSizesAlive"/>): for a camera towards a server
    /// that drops a size that does.
    /// </param>
    /// <param name="scalabilityMode">The temporal layers of each size where <see cref="VideoSendOptions.ScalabilityMode"/> leaves it open.</param>
    public RtpVideoChannel(
        CallVideoRoute route,
        RtpVideoOptions options,
        RtpVideoRole role,
        RtpVideoBudget budget,
        RtpCaptureTimeline captureTimeline,
        TimeProvider time,
        ILoggerFactory? loggerFactory = null,
        Action<VideoReceiveWanted>? askPeer = null,
        Func<int, int, CancellationToken, Task>? publish = null,
        int minimumPictureSide = 0,
        Action<int, int>? outgrown = null,
        bool keepSizesAlive = false,
        Action<bool>? pictureEnded = null,
        VideoScalabilityMode scalabilityMode = VideoScalabilityMode.L1T1)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(captureTimeline);
        ArgumentNullException.ThrowIfNull(time);
        this.route = route;
        this.options = options;
        this.role = role;
        this.budget = budget;
        this.captureTimeline = captureTimeline;
        this.time = time;
        this.loggerFactory = loggerFactory;
        send = role == RtpVideoRole.Camera
            ? options.Send
            : options.ScreenSend with { ContentHint = options.ScreenSend.ContentHint ?? VideoContentHint.Detail };
        this.scalabilityMode = (send.ScalabilityMode ?? scalabilityMode).ToString();
        route.SetStatisticsSource(ReadStatistics);
        this.askPeer = askPeer;
        this.publish = publish;
        this.minimumPictureSide = minimumPictureSide;
        this.keepSizesAlive = keepSizesAlive;
        if (publish is not null && outgrown is not null)
        {
            this.outgrown = outgrown;
            outgrowTimer = time.CreateTimer(
                static channel => ((RtpVideoChannel)channel!).OnOutgrown(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            keepTimer = time.CreateTimer(
                static channel => ((RtpVideoChannel)channel!).StopKeepingSize(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        route.AttachSourceSize(OnSourceSize);
        if (outgrown is not null && publish is not null)
        {
            route.AttachSourceReduced(OnSourceReduced);
        }

        if (pictureEnded is not null)
        {
            route.AttachPictureEnded(pictureEnded);
        }

        route.SetReceiveOptions(
            role == RtpVideoRole.Camera ? options.Receive : options.ScreenReceive,
            options.UnreadTimeout,
            loggerFactory?.CreateLogger("HPD.Calls.CallVideo"));
        route.AttachReceiveWanted(() => wantedChanged.Writer.TryWrite(true));

        // Once as it attaches, whatever changed before.
        wantedChanged.Writer.TryWrite(true);
        followLoop = Task.Run(FollowReceiveWantedAsync);
        if (publish is not null)
        {
            lock (gate)
            {
                PublishLocked();
            }
        }
    }

    // How long a source has to be another size before its publication is made again: each new one is a new track for every viewer.
    private static readonly TimeSpan OutgrownAfter = TimeSpan.FromSeconds(2);

    // How long a source has, once a bridge no longer asks for less, to be its full size again before its size is judged as any.
    private static readonly TimeSpan FullAgainWithin = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets the sizes a source of the given width and height is sent in with this video's options, smallest first: what a call kind
    /// publishes, and the encodings it gives its sender.
    /// </summary>
    /// <param name="width">The source's width.</param>
    /// <param name="height">The source's height.</param>
    public IReadOnlyList<VideoSendSize> SizesFor(int width, int height) => VideoSendSizes.For(width, height, send);

    private void OnSourceSize(int width, int height)
    {
        lock (sizes)
        {
            written = (width, height);
            if (outgrown is not null)
            {
                if (keepingSize && !reducedByBridge && IsFullAgainLocked())
                {
                    keepingSize = false;
                    keepTimer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }

                if (keepingSize || publishedScales is not null || backupScales is not null)
                {
                    wantedChanged.Writer.TryWrite(true);
                }

                JudgeSizeLocked();
            }

            ApplyPeerSizeLocked();
        }
    }

    /// <summary>
    /// Applies what the peer asks of the picture it is sent, for a call kind whose signaling can carry it: the newest value
    /// replaces the one before, and it is kept until there is a picture and across negotiations. A paused one holds the
    /// sending side with <see cref="VideoPause.Requested"/> and sends nothing; a largest width or height scales the picture down,
    /// computed again whenever the frames written change size; a frame rate limits it. A value of 0 or less is no limit.
    /// </summary>
    /// <param name="request">What the peer asks for.</param>
    public void SetPeerRequest(VideoReceiveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            bool resumed;
            lock (sizes)
            {
                resumed = peerRequest.IsPaused && !request.IsPaused;
                peerRequest = request;
                ApplyPeerSizeLocked();
            }

            ApplyPeerPauseLocked();
            route.SetPeerRequest(request);

            // The peer may have dropped what it had: it starts again at once, also from a picture that stands still.
            if (resumed)
            {
                ForceKeyFrameLocked();
            }
        }
    }

    private void ForceKeyFrameLocked()
    {
        sending?.Pipeline.ForceKeyFrame();
        backup?.Pipeline.ForceKeyFrame();
    }

    // Called with the gate held, under which the sender and the request are written.
    private void ApplyPeerPauseLocked()
    {
        Apply(peerSender);
        Apply(peerBackup);

        void Apply(RtpSender? to)
        {
            for (int i = 0; to is not null && i < to.EncodingCount; i++)
            {
                to.SetSuspended(new(i), RtpSuspendReason.PeerRequest, peerRequest.IsPaused);
            }
        }
    }

    // Called with the sizes lock held, from under the video's lock too.
    private void ApplyPeerSizeLocked()
    {
        if (peerSender is null)
        {
            return;
        }

        double? rate = peerRequest.MaxFrameRate is > 0 ? peerRequest.MaxFrameRate : null;
        var asked = new RtpPeerVideoRequest(PeerScale(peerRequest, written.Width, written.Height), rate);
        peerSender.PeerRequest = asked;
        if (peerBackup is not null)
        {
            peerBackup.PeerRequest = asked;
        }
    }

    // How much the source is scaled down to fit what the peer asked for, or null for not at all.
    private static double? PeerScale(VideoReceiveRequest request, int width, int height)
    {
        // The encoder takes even sizes.
        width &= ~1;
        height &= ~1;
        double scale = 1;
        if (request.MaxWidth is int widest && widest > 0)
        {
            scale = Math.Max(scale, width / (double)widest);
        }

        if (request.MaxHeight is int highest && highest > 0)
        {
            scale = Math.Max(scale, height / (double)highest);
        }

        // Not below what is encoded at all.
        scale = Math.Min(scale, Math.Min(width, height) / 16.0);

        // A hair under, so that a division that rounds up does not lose two columns of the size asked for.
        return scale > 1 ? scale * (1 - 1e-9) : null;
    }

    // Called under the video's lock, so it takes the sizes lock only.
    private void OnSourceReduced(bool reduced)
    {
        lock (sizes)
        {
            reducedByBridge = reduced;
            if (reduced)
            {
                keepingSize = true;
                keepTimer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
            else if (keepingSize)
            {
                if (IsFullAgainLocked())
                {
                    keepingSize = false;
                }
                else
                {
                    keepTimer!.Change(FullAgainWithin, Timeout.InfiniteTimeSpan);
                }
            }

            JudgeSizeLocked();
        }

        wantedChanged.Writer.TryWrite(true);
    }

    private void StopKeepingSize()
    {
        lock (sizes)
        {
            if (reducedByBridge || !keepingSize)
            {
                return;
            }

            keepingSize = false;
            JudgeSizeLocked();
        }

        wantedChanged.Writer.TryWrite(true);
    }

    private bool IsFullAgainLocked() => Math.Max(written.Width, written.Height) >= Math.Max(published.Width, published.Height);

    // Outside the video's lock, with the channel's: each encoding of a size that is kept goes on being the size it was published
    // in, as far as the smaller source allows, since the server was told those sizes.
    private void ScaleToPublished()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            if (sender is { Kind: RtpMediaKind.Video } first)
            {
                Scale(first, ref publishedScales);
            }

            if (backupSender is { } second)
            {
                Scale(second, ref backupScales);
            }
        }

        void Scale(RtpSender current, ref double?[]? before)
        {
            double factor = 1;
            double?[] scales;
            lock (sizes)
            {
                if (keepingSize && published.Width != 0 && written.Width != 0)
                {
                    factor = Math.Min(1, Math.Max(written.Width, written.Height) / (double)Math.Max(published.Width, published.Height));
                }

                if (before is null)
                {
                    if (factor >= 1)
                    {
                        return;
                    }

                    before = new double?[current.EncodingCount];
                    for (int i = 0; i < before.Length; i++)
                    {
                        before[i] = current.CurrentEncoding(i).ScaleResolutionDownBy;
                    }
                }

                scales = before;
                if (factor >= 1)
                {
                    before = null;
                }
            }

            var rids = new string?[scales.Length];
            for (int i = 0; i < rids.Length; i++)
            {
                rids[i] = current.CurrentEncoding(i).Rid;
            }

            current.UpdateEncodings(encoding =>
            {
                int at = Array.IndexOf(rids, encoding.Rid);
                double? scale = factor >= 1
                    ? scales[at]
                    : Math.Max(1, (scales[at] ?? (1 << (scales.Length - 1 - at))) * factor);
                return encoding with { ScaleResolutionDownBy = scale };
            });
        }
    }

    private bool IsOutgrownLocked()
    {
        if (published.Width == 0 || written.Width == 0)
        {
            return false;
        }

        // A smaller source is the same one, asked for less.
        if (keepingSize && Math.Max(written.Width, written.Height) <= Math.Max(published.Width, published.Height))
        {
            return false;
        }

        int now = Math.Max(written.Width, written.Height);
        int then = Math.Max(published.Width, published.Height);
        return VideoSendSizes.Count(written.Width, written.Height, send) != VideoSendSizes.Count(published.Width, published.Height, send) ||
            (long)now * 2 < then || now > (long)then * 2;
    }

    private void JudgeSizeLocked()
    {
        bool over = IsOutgrownLocked();
        if (over != outgrowing)
        {
            outgrowing = over;
            outgrowTimer?.Change(over ? OutgrownAfter : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnOutgrown()
    {
        (int Width, int Height) size;
        lock (sizes)
        {
            if (!outgrowing || !IsOutgrownLocked())
            {
                return;
            }

            outgrowing = false;
            published = size = written;
        }

        outgrown!(size.Width, size.Height);
    }

    /// <summary>
    /// Gets the priority of the video's RTP sender: the camera gives way first, then the screen; audio is above both.
    /// </summary>
    public static RtpPriority PriorityOf(RtpVideoRole role) => role == RtpVideoRole.Camera ? RtpPriority.Low : RtpPriority.Medium;

    /// <summary>
    /// Takes what the sections that carry the video say now, each with its media map and its negotiated state already applied
    /// to the transport; null for a direction no section carries. A browser's one section gives both; a LiveKit call has one
    /// for what it publishes and another for what it subscribes to.
    /// </summary>
    /// <param name="send">The map and sender of the section sent on, or null.</param>
    /// <param name="receive">The map and receiver of the section received on, or null.</param>
    /// <returns>A task that completes when the pipelines this replaced are disposed.</returns>
    public Task UpdateAsync((RtpVideoMediaMap Map, RtpSender Sender)? send, (RtpVideoMediaMap Map, RtpReceiver Receiver)? receive)
    {
        lock (gate)
        {
            if (disposed)
            {
                return Task.CompletedTask;
            }

            // The picture goes on to a sender that takes this one's place at once. After a time without one it does not: the
            // other side turned the video away, and what was on a screen then is not for it to see later.
            bool goesOn = send is { Map.CanSend: true };
            if (!goesOn)
            {
                route.ForgetPicture();
            }

            if (!ReferenceEquals(send?.Sender, sender))
            {
                DropSendingLocked(carry: goesOn);
                sender = send?.Sender;
                if (sender is not null)
                {
                    Prepare(sender);
                }

                lock (sizes)
                {
                    // A sender of another kind is refused when the pipeline starts; it is asked nothing here.
                    peerSender = sender is { Kind: RtpMediaKind.Video } ? sender : null;
                    publishedScales = null;
                    ApplyPeerSizeLocked();
                }

                ApplyPeerPauseLocked();
                wantedChanged.Writer.TryWrite(true);
            }

            if (!ReferenceEquals(receive?.Receiver, receiver))
            {
                DropReceivingLocked();
                receiver = receive?.Receiver;
            }

            sendMap = send?.Map;
            receiveMap = receive?.Map;
            if (sendMap is not null)
            {
                sending?.Pipeline.Update(sendMap);
            }

            if (receiveMap is not null)
            {
                receiving?.Pipeline.Update(receiveMap);
            }

            ApplyLocked();
            return retiring;
        }
    }

    private void Prepare(RtpSender next)
    {
        string? mode = next.Kind == RtpMediaKind.Video ? scalabilityMode : null;
        next.UpdateEncodings(encoding => encoding with { Priority = PriorityOf(role), ScalabilityMode = mode });
    }

    /// <summary>
    /// Sends the same pictures on a second section as well, in another codec for who cannot read the first, until the sender of
    /// <see cref="UpdateAsync"/> is another one or none. Each of the two encodes only while its sender has a size that is not turned off.
    /// One that fails ends alone. Without a sender now it does nothing.
    /// </summary>
    /// <param name="map">The media map of the second section.</param>
    /// <param name="second">Its sender.</param>
    /// <returns>A task that completes when the pipeline this replaced is disposed.</returns>
    public Task SendBackupOnAsync(RtpVideoMediaMap map, RtpSender second)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(second);
        lock (gate)
        {
            if (disposed || sendFailed || sender is null)
            {
                return Task.CompletedTask;
            }

            if (ReferenceEquals(second, backupSender))
            {
                backupMap = map;
                backup?.Pipeline.Update(map);
                return retiring;
            }

            DropBackupLocked();
            (backupMap, backupSender) = (map, second);
            Prepare(second);
            lock (sizes)
            {
                peerBackup = second;
                backupScales = null;
                ApplyPeerSizeLocked();
            }

            ApplyPeerPauseLocked();
            wantedChanged.Writer.TryWrite(true);
            StartBackupLocked();
            return retiring;
        }
    }

    /// <summary>
    /// The media map of a video section's latest negotiation (RFC 3264 section 6.1: receive with the local section, send with
    /// the remote one), or null when the two share no format: the section then carries no video.
    /// </summary>
    /// <param name="local">This side's section.</param>
    /// <param name="remote">The other side's section.</param>
    /// <param name="answerer">Whether this side answered.</param>
    /// <param name="direction">The negotiated direction, as this side sees it.</param>
    /// <param name="mid">The section's media identifier.</param>
    /// <param name="generation">The negotiation's generation.</param>
    /// <param name="previous">The section's map before this negotiation, or null.</param>
    public static RtpVideoMediaMap? CreateMediaMap(
        in SdpMediaSection local,
        in SdpMediaSection remote,
        bool answerer,
        SdpMediaDirection direction,
        string mid,
        ulong generation,
        RtpVideoMediaMap? previous = null) =>
        RtpVideoMediaMap.TryCreate(
            RtpVideoMediaMapSide.FromSdp(local),
            RtpVideoMediaMapSide.FromSdp(remote),
            answerer ? RtpVideoNegotiationRole.Answerer : RtpVideoNegotiationRole.Offerer,
            direction,
            mid,
            generation,
            previous,
            out RtpVideoMediaMap? created,
            out _) == RtpVideoMediaMapStatus.Success
            ? created
            : null;

    /// <summary>
    /// Gets the packets with media received so far by the pipeline that receives now, or 0 without one
    /// (<see cref="VideoPipeline.ReceivedMediaPackets"/>).
    /// </summary>
    public long ReceivedMediaPackets
    {
        get
        {
            lock (gate)
            {
                return receiving?.Pipeline.ReceivedMediaPackets ?? 0;
            }
        }
    }

    /// <summary>Says whether the transport's media is up: while it is not, <see cref="VideoPause.Off"/> holds the sending side.</summary>
    public void SetMediaUp(bool up)
    {
        lock (gate)
        {
            if (!disposed && mediaUp != up)
            {
                mediaUp = up;
                PublishLocked();
            }
        }
    }

    /// <summary>
    /// Makes the next picture sent a keyframe of every size, as when a server that asked for nothing of the video asks again. It does
    /// nothing while nothing is sent.
    /// </summary>
    public void ForceKeyFrame()
    {
        lock (gate)
        {
            ForceKeyFrameLocked();
        }
    }

    /// <summary>Ends the sending direction for good, as when a publication was refused or taken away.</summary>
    public void FailSending()
    {
        lock (gate)
        {
            if (disposed || sendFailed)
            {
                return;
            }

            sendFailed = true;
            DropSendingLocked(carry: false);
            route.FailSend();
            ApplyLocked();
        }
    }

    /// <summary>Lets the pipelines run: the transport has its keys and its path.</summary>
    public void Start()
    {
        lock (gate)
        {
            if (disposed || running)
            {
                return;
            }

            running = true;
            ApplyLocked();
            sendLoop = Task.Run(() => SendAsync(stop.Token));
        }
    }

    /// <summary>Disposes the pipelines, which keep their counters in <see cref="CallVideo.Statistics"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        Task loop;
        Task disposing;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            route.ForgetPicture();
            DropSendingLocked(carry: false);
            DropReceivingLocked();
            loop = sendLoop;
            disposing = retiring;
        }

        route.AttachReceiveWanted(null);
        route.AttachSourceSize(null);
        route.AttachSourceReduced(null);
        route.AttachPictureEnded(null);
        if (outgrowTimer is not null)
        {
            lock (sizes)
            {
                outgrowing = false;
                published = default;
            }

            outgrowTimer.Dispose();
            keepTimer!.Dispose();
        }

        wantedChanged.Writer.TryComplete();
        await followLoop.ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        await loop.ConfigureAwait(false);
        await disposing.ConfigureAwait(false);
        stop.Dispose();
    }

    private async Task FollowReceiveWantedAsync()
    {
        VideoReceiveWanted? asked = null;
        await foreach (bool _ in wantedChanged.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            VideoReceiveWanted wanted;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                // The newest value, whatever was signalled: the sink first changes with a pause, and the pipeline is told of it.
                wanted = route.ReceiveWanted;
                receiving?.Pipeline.SetReceiving(wanted.IsPaused, wanted.Request.MaxFrameRate, Sink());
            }

            if (asked != wanted)
            {
                asked = wanted;
                askPeer?.Invoke(wanted);
            }

            if (outgrown is not null)
            {
                ScaleToPublished();
            }
        }
    }

    // What the state is now, and the receiving pipeline it needs. Called with the gate held.
    private void ApplyLocked()
    {
        bool canReceive = receiveMap is { CanReceive: true } && receiver is not null && !receiveFailed;

        // Told before the pipeline starts, so that the video takes its first frame.
        PublishLocked();
        if (canReceive && running && receiving is null)
        {
            StartReceivingLocked();
        }

        if (sending is { } video && sendMap is { CanSend: true })
        {
            ShareBudgetLocked();
        }
        else
        {
            budget.Stop(this);
        }

        changed.TrySetResult();
        changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private int Weight => role == RtpVideoRole.Camera ? 1 : 2;

    // The video's share goes to what of it is sent: of two codecs of which one is turned off, all of it to the other.
    private void ShareBudgetLocked()
    {
        bool second = backup is { Pipeline.IsSendWanted: true };
        bool first = !second || sending!.Pipeline.IsSendWanted;
        budget.Start(this, first ? sender : null, second ? backupSender : null, Weight);
    }

    // Held for the bit rate when something of the video is, and nothing of it goes out.
    private bool IsHeldForBitrateLocked()
    {
        if (sending?.Pipeline is not { } first)
        {
            return false;
        }

        return backup?.Pipeline is not { IsSendWanted: true } second
            ? first.IsSendPaused
            : second.IsSendPaused && (first.IsSendPaused || !first.IsSendWanted);
    }

    private void PublishLocked()
    {
        bool canReceive = receiveMap is { CanReceive: true } && receiver is not null && !receiveFailed;

        // Before a publication there is no section, and the frame that asks for one must be writable.
        bool canSend = !sendFailed && (sender is null ? publish is not null : sendMap is { CanSend: true });

        // A direction that goes off is said first, so that no state between the two is seen.
        if (!canSend)
        {
            route.SetDirections(canReceive, canSend);
        }

        route.SetSendPaused(VideoPause.Bandwidth, IsHeldForBitrateLocked());
        route.SetSendPaused(VideoPause.Off, !running || !mediaUp);
        route.SetDirections(canReceive, canSend);
    }

    // Called with the gate held: the video's sink of the generation that runs, behind the size filter when there is one.
    private IOwnedVideoFrameSink Sink()
    {
        IOwnedVideoFrameSink sink = route.InboundSink;
        if (minimumPictureSide == 0)
        {
            return sink;
        }

        if (!ReferenceEquals(filtered?.Inner, sink))
        {
            filtered = new LargeEnough(sink, minimumPictureSide);
        }

        return filtered;
    }

    private void StartReceivingLocked()
    {
        var next = new Counted(receiver, null);
        VideoReceiveWanted wanted = route.ReceiveWanted;
        VideoPipeline pipeline;
        try
        {
            pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Receiver = receiver,
                MediaMap = receiveMap!,
                Codecs = options.Codecs,
                InboundSink = Sink(),
                ReceivePaused = wanted.IsPaused,
                MaxDeliveredFrameRate = wanted.Request.MaxFrameRate,
                Playout = options.Playout,
                CaptureTimeline = captureTimeline,
                ReceiveFailed = () => _ = Task.Run(() => Fail(next, sendingSide: false)),
                TimeProvider = time,
                LoggerFactory = loggerFactory,
            });
        }
        catch (Exception)
        {
            // The pipeline has said why in its log, or the options did not fit the section: the direction is over.
            receiveFailed = true;
            route.FailReceive();
            return;
        }

        next.Pipeline = pipeline;
        receiving = next;
        lock (counting)
        {
            counted.Add(next);
        }

        route.AttachReceiver(pipeline.RequestKeyFrame);
    }

    private void StartSendingLocked()
    {
        if (StartOnLocked(sender!, sendMap!) is not { } next)
        {
            sendFailed = true;
            DropBackupLocked();
            route.FailSend();
            return;
        }

        sending = next;
        var fork = new Forked(next.Pipeline);
        outbound = fork;
        ShareBudgetLocked();
        StartBackupLocked();
        route.AttachSender(fork, fork.ForceKeyFrame, fork.TrySendAgain, fork.ForgetPicture);
        PublishLocked();
    }

    // Null when no pipeline can send here: it has said why in its log, or the options did not fit the section.
    private Counted? StartOnLocked(RtpSender on, RtpVideoMediaMap map)
    {
        var next = new Counted(null, on);
        try
        {
            next.Pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Sender = on,
                Send = send,
                MediaMap = map,
                Codecs = options.Codecs,
                SendPausedChanged = OnSendPausedChanged,
                KeepSizesAlive = keepSizesAlive,
                SendFailed = () => _ = Task.Run(() => Fail(next, sendingSide: true)),
                TimeProvider = time,
                LoggerFactory = loggerFactory,
            });
        }
        catch (Exception)
        {
            return null;
        }

        lock (counting)
        {
            counted.Add(next);
        }

        return next;
    }

    // The backup runs beside a pipeline that sends, and starts with its picture, which a source that stands still does not write again.
    private void StartBackupLocked()
    {
        if (sending is not { } first || backup is not null || backupSender is not { } on || backupMap is not { CanSend: true } map)
        {
            return;
        }

        if (StartOnLocked(on, map) is not { } next)
        {
            DropBackupLocked();
            return;
        }

        backup = next;
        outbound!.Second = next.Pipeline;
        first.Pipeline.SharePicture(picture =>
        {
            if (!next.Pipeline.TrySendAgain(picture))
            {
                picture.Dispose();
            }
        });
        ShareBudgetLocked();
        PublishLocked();
    }

    private void DropBackupLocked()
    {
        (backupMap, backupSender) = (null, null);
        lock (sizes)
        {
            peerBackup = null;
            backupScales = null;
        }

        if (backup is { } old)
        {
            backup = null;
            if (outbound is not null)
            {
                outbound.Second = null;
            }

            Retire(old);
        }
    }

    private void OnSendPausedChanged()
    {
        lock (gate)
        {
            if (!disposed)
            {
                if (backup is not null && sendMap is { CanSend: true })
                {
                    ShareBudgetLocked();
                }

                PublishLocked();
            }
        }
    }

    private void Fail(Counted failed, bool sendingSide)
    {
        lock (gate)
        {
            if (!disposed && ReferenceEquals(backup, failed))
            {
                // The first codec goes on.
                DropBackupLocked();
                ApplyLocked();
                return;
            }

            if (disposed || !ReferenceEquals(sendingSide ? sending : receiving, failed))
            {
                return;
            }

            if (sendingSide)
            {
                sendFailed = true;
                DropSendingLocked(carry: false);
                route.FailSend();
            }
            else
            {
                receiveFailed = true;
                DropReceivingLocked();
                route.FailReceive();
            }

            ApplyLocked();
        }
    }

    // The first picture written while the call can send starts the sending pipeline: a call that never writes video has no
    // encoder, and publishes nothing.
    private async Task SendAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await route.WaitForFrameToSendAsync(cancellationToken).ConfigureAwait(false) is { } size)
            {
                Task? wait = null;
                bool ask = false;
                lock (gate)
                {
                    if (disposed || sendFailed)
                    {
                        return;
                    }

                    if (sending is null && sender is not null && sendMap is { CanSend: true })
                    {
                        StartSendingLocked();
                        continue;
                    }

                    if (publish is not null && !publishAsked)
                    {
                        publishAsked = ask = true;
                    }
                    else
                    {
                        wait = changed.Task;
                    }
                }

                if (ask)
                {
                    lock (sizes)
                    {
                        published = (size.Width, size.Height);
                        JudgeSizeLocked();
                    }

                    await publish!(size.Width, size.Height, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await wait!.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    // With carry, the sender is replaced: the newest picture the pipeline held goes back to the video for the next one.
    private void DropSendingLocked(bool carry)
    {
        DropBackupLocked();
        if (sending is { } old)
        {
            sending = null;
            outbound = null;
            budget.Stop(this);
            route.AttachSender(null, null);
            Retire(old, carry ? route.PictureMark : null);
        }
    }

    private void DropReceivingLocked()
    {
        if (receiving is { } old)
        {
            receiving = null;
            route.AttachReceiver(null);
            Retire(old);
        }
    }

    // Disposed outside every lock; its counters go on being read until they are final and added to the retired ones.
    private void Retire(Counted old, long? carryFrom = null)
    {
        Task before = retiring;
        retiring = Task.Run(async () =>
        {
            await before.ConfigureAwait(false);
            if (carryFrom is not { } mark)
            {
                await old.Pipeline.DisposeAsync().ConfigureAwait(false);
            }
            else if (await old.Pipeline.DisposeTakingPictureAsync().ConfigureAwait(false) is { } held)
            {
                lock (gate)
                {
                    route.CarryPicture(held.Picture, held.Sent, mark);
                }
            }

            lock (counting)
            {
                retired = Add(retired, Read(old), live: false);
                counted.Remove(old);
            }
        });
    }

    private VideoStatistics ReadStatistics()
    {
        lock (counting)
        {
            VideoStatistics total = retired;
            foreach (Counted one in counted)
            {
                total = Add(total, Read(one), live: true);
            }

            long now = time.GetTimestamp();
            VideoInboundStatistics inbound = total.Inbound;
            long bytesReceived = 0;
            long decoded = 0;
            long captured = 0;
            foreach (Counted one in counted)
            {
                VideoPipelineStatistics statistics = one.Pipeline.Statistics;
                decoded += statistics.Receive?.FramesDecoded ?? 0;
                captured += statistics.Send?.FramesCaptured ?? 0;
                bytesReceived += one.Receiver?.Statistics.BytesReceived ?? 0;
            }

            double? incoming = inboundBytes.Sample(bytesReceived, now, time);
            var encodings = new List<VideoEncodingStatistics>(total.Outbound.Encodings.Count);
            foreach (VideoEncodingStatistics encoding in total.Outbound.Encodings)
            {
                if (!outboundBytes.Exists(meter => meter.Rid == encoding.Rid && meter.Codec == encoding.Codec))
                {
                    outboundBytes.Add(new EncodingMeter(encoding.Rid, encoding.Codec));
                }

                encodings.Add(encoding with { Bitrate = null });
            }

            foreach (EncodingMeter meter in outboundBytes)
            {
                long octetsSent = 0;
                foreach (Counted one in counted)
                {
                    for (int i = 0; one.Sender is { } sent && MimeType(one.Pipeline.MediaMap.SendFormat.Encoding) == meter.Codec && i < sent.EncodingCount; i++)
                    {
                        if (sent.CurrentEncoding(i).Rid == meter.Rid)
                        {
                            octetsSent += sent.GetStatistics(i).OctetCount;
                        }
                    }
                }

                double? outgoing = meter.Bytes.Sample(octetsSent, now, time);
                int at = encodings.FindIndex(encoding => encoding.Rid == meter.Rid && encoding.Codec == meter.Codec);
                if (at >= 0 && encodings[at].Active && outgoing is { } leaving)
                {
                    encodings[at] = encodings[at] with { Bitrate = (long)(leaving * 8) };
                }
            }

            return total with
            {
                Inbound = inbound with
                {
                    FrameRate = decodedFrames.Sample(decoded, now, time) ?? 0,
                    Bitrate = incoming is { } arriving ? (long)(arriving * 8) : null,
                },
                Outbound = new VideoOutboundStatistics
                {
                    Source = total.Outbound.Source with { FrameRate = sourceFrames.Sample(captured, now, time) ?? 0 },
                    Encodings = encodings,
                },
            };
        }
    }

    private VideoStatistics Read(Counted one)
    {
        VideoPipelineStatistics statistics = one.Pipeline.Statistics;
        var result = new VideoStatistics { Outbound = new VideoOutboundStatistics { Encodings = [] } };
        if (statistics.Receive is { } inbound)
        {
            result = result with
            {
                Inbound = new VideoInboundStatistics
                {
                    Frames = inbound.FramesReceived,
                    DroppedFrames = inbound.FramesDropped,
                    KeyFrames = inbound.KeyFramesDecoded,
                    FreezeCount = inbound.FreezeCount,
                    TotalFreezesDuration = inbound.TotalFreezesDuration,
                    Width = inbound.FrameWidth,
                    Height = inbound.FrameHeight,
                    Codec = MimeType(inbound.Encoding),
                },
            };
        }

        if (statistics.Send is { } outbound)
        {
            var encodings = new List<VideoEncodingStatistics>(outbound.Encodings.Count);
            for (int i = 0; i < outbound.Encodings.Count; i++)
            {
                VideoSendEncodingStatistics encoding = outbound.Encodings[i];
                encodings.Add(new VideoEncodingStatistics
                {
                    Rid = encoding.Rid,
                    Ssrc = one.Sender!.CurrentEncoding(i).Ssrc!.Value,
                    Active = encoding.Active && one.Pipeline.MediaMap.CanSend && !one.Pipeline.IsSendPaused,
                    Codec = MimeType(one.Pipeline.MediaMap.SendFormat.Encoding),
                    ScalabilityMode = encoding.FramesEncoded > 0 ? encoding.ScalabilityMode.ToString() : null,
                    Frames = encoding.FramesEncoded,
                    KeyFrames = encoding.KeyFramesEncoded,
                    Width = encoding.FrameWidth,
                    Height = encoding.FrameHeight,
                    QualityLimitation = encoding.QualityLimitationReason switch
                    {
                        VideoQualityLimitationReason.Cpu => VideoQualityLimitation.Cpu,
                        VideoQualityLimitationReason.Bandwidth => VideoQualityLimitation.Bandwidth,
                        VideoQualityLimitationReason.Other => VideoQualityLimitation.Other,
                        _ => VideoQualityLimitation.None,
                    },
                });
            }

            result = result with
            {
                Outbound = new VideoOutboundStatistics
                {
                    Source = new VideoSourceStatistics
                    {
                        SkippedFrames = outbound.FramesSkippedReplaced + outbound.FramesSkippedPaused + outbound.FramesSkippedQueue +
                            outbound.FramesSkippedFrameRate + outbound.FramesSkippedEncoder,
                    },
                    Encodings = encodings,
                },
            };
        }

        return result;
    }

    // Counters add up; what describes a moment is that of what runs, and of the last to run when nothing does.
    private static VideoStatistics Add(VideoStatistics total, VideoStatistics next, bool live)
    {
        VideoInboundStatistics before = total.Inbound;
        VideoInboundStatistics now = next.Inbound;
        VideoInboundStatistics moment = now.Width != 0 || now.Codec is not null ? now : before;
        var encodings = new List<VideoEncodingStatistics>(total.Outbound.Encodings);
        foreach (VideoEncodingStatistics later in next.Outbound.Encodings)
        {
            int at = encodings.FindIndex(earlier => earlier.Rid == later.Rid && earlier.Codec == later.Codec);
            if (at < 0)
            {
                encodings.Add(later);
            }
            else
            {
                encodings[at] = later with { Frames = encodings[at].Frames + later.Frames, KeyFrames = encodings[at].KeyFrames + later.KeyFrames };
            }
        }

        if (!live)
        {
            for (int i = 0; i < encodings.Count; i++)
            {
                encodings[i] = encodings[i] with { Active = false, QualityLimitation = VideoQualityLimitation.None };
            }
        }

        return new VideoStatistics
        {
            Inbound = new VideoInboundStatistics
            {
                Frames = before.Frames + now.Frames,
                DroppedFrames = before.DroppedFrames + now.DroppedFrames,
                KeyFrames = before.KeyFrames + now.KeyFrames,
                FreezeCount = before.FreezeCount + now.FreezeCount,
                TotalFreezesDuration = before.TotalFreezesDuration + now.TotalFreezesDuration,
                Width = moment.Width,
                Height = moment.Height,
                Codec = moment.Codec,
            },
            Outbound = new VideoOutboundStatistics
            {
                Source = new VideoSourceStatistics { SkippedFrames = total.Outbound.Source.SkippedFrames + next.Outbound.Source.SkippedFrames },
                Encodings = encodings,
            },
        };
    }

    private static string? MimeType(VideoEncoding? encoding) => encoding switch
    {
        VideoEncoding.Vp8 => "video/VP8",
        VideoEncoding.H264 => "video/H264",
        VideoEncoding.Vp9 => "video/VP9",
        VideoEncoding.Av1 => "video/AV1",
        _ => null,
    };

    // One pipeline and what carries it, whose counters it shares.
    private sealed class Counted(RtpReceiver? receiver, RtpSender? sender)
    {
        public VideoPipeline Pipeline { get; set; } = null!;

        public RtpReceiver? Receiver { get; } = receiver;

        public RtpSender? Sender { get; } = sender;
    }

    // What the video writes to: the pipeline that sends, and beside it at times a second one of the same pictures.
    private sealed class Forked(VideoPipeline first) : IVideoSink
    {
        private readonly IVideoSink sink = first.OutboundVideo!;
        private VideoPipeline? second;

        public VideoPipeline? Second { get => Volatile.Read(ref second); set => Volatile.Write(ref second, value); }

        public bool TryWrite(in VideoFrame frame)
        {
            // It copies the frame, and whether it takes it changes nothing for the first.
            Second?.OutboundVideo!.TryWrite(frame);
            return sink.TryWrite(frame);
        }

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            Second?.OutboundVideo!.TryWrite(frame.Frame);
            return sink.TryWrite(frame);
        }

        public ValueTask DisposeAsync() => sink.DisposeAsync();

        public void ForceKeyFrame()
        {
            first.ForceKeyFrame();
            Second?.ForceKeyFrame();
        }

        // A picture carried over from an earlier sender: a second pipeline that is there already takes it from the first.
        public bool TrySendAgain(OwnedVideoFrame picture) => first.TrySendAgain(picture);

        public void ForgetPicture()
        {
            first.ForgetPicture();
            Second?.ForgetPicture();
        }
    }

    internal sealed class LargeEnough(IOwnedVideoFrameSink inner, int side) : IOwnedVideoFrameSink
    {
        public IOwnedVideoFrameSink Inner { get; } = inner;

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            if (frame.Frame.Format.Width >= side && frame.Frame.Format.Height >= side)
            {
                return Inner.TryWrite(frame);
            }

            // Taken and given back: it is nobody's picture, and not a frame the reader missed.
            frame.Dispose();
            return true;
        }
    }

    private sealed class EncodingMeter(string? rid, string? codec)
    {
        public string? Rid { get; } = rid;

        public string? Codec { get; } = codec;

        public Meter Bytes;
    }

    // A count's rate over at least a second, measured when the statistics are read.
    private struct Meter
    {
        private long at;
        private long last;
        private double? rate;

        public double? Sample(long total, long now, TimeProvider time)
        {
            if (at == 0)
            {
                (at, last) = (now, total);
                return rate;
            }

            TimeSpan elapsed = time.GetElapsedTime(at, now);
            if (elapsed >= TimeSpan.FromSeconds(1))
            {
                rate = Math.Max(0, total - last) / elapsed.TotalSeconds;
                (at, last) = (now, total);
            }

            return rate;
        }
    }
}
