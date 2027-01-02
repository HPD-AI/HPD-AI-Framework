#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Video.Pipeline;

/// <summary>
/// The receiving side of a pipeline (design section 5). <see cref="OnPacket"/> is the receive loop's: it puts a packet into
/// the assembler. <see cref="Step"/> is the decode thread's: it decodes what is due, delivers it, and asks for keyframes.
/// One lock guards the state; it is never held while decoding, calling the sink or calling the transport. Nothing is
/// allocated per packet or per frame once a stream is running.
/// </summary>
internal sealed class VideoReceiveHalf : IVideoPipelineStep
{
    private const long ClockRate = 90000;

    // Another SSRC takes over once it has sent this many packets and the current one has been silent (design section 4.3).
    private const int TakeOverPackets = 3;
    private static readonly TimeSpan TakeOverSilence = TimeSpan.FromMilliseconds(200);

    // Falling behind (design section 5.4).
    private static readonly TimeSpan BehindBacklog = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan BehindTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BehindInterval = TimeSpan.FromSeconds(10);

    // A late frame is delivered anyway when none has been for this long.
    private static readonly TimeSpan MaxDeliveryGap = TimeSpan.FromMilliseconds(100);

    // A playout time further off than any delay says the clocks disagree: the frame is not held.
    private static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(2);

    // The frames whose durations make the average a freeze is measured against (W3C freezeCount), and how many of them
    // there must be before it means something (libwebrtc's video quality observer).
    private const int FreezeFrames = 30;
    private const int MinFreezeFrames = 5;

    private readonly Lock gate = new();
    private readonly RtpReceiver receiver;
    private readonly IVideoCodecFactory codecs;
    private readonly TimeProvider time;
    private readonly RtpCaptureTimeline? captureTimeline;
    private readonly ILogger logger;
    private readonly VideoPipelineMetrics metrics;
    private readonly Action wake;
    private readonly bool stepped;
    private readonly long startTimestamp;
    private readonly DateTimeOffset startTime;
    private readonly KeyFrameRequester requester = new();
    private readonly VideoPlayoutClock clock;
    private readonly DecodedPicture output = new();

    private RtpVideoMediaMap map;

    // What the application wants now. A pause forgets the stream; frames of it that are still in work go nowhere, uncounted.
    private IOwnedVideoFrameSink sink;
    private bool paused;
    private bool resumed;
    private double? maxFrameRate;
    private FrameRateLimit frameRateLimit;
    private VideoEncoding? leftEncoding;
    private InboundStream? stream;
    private uint candidate;
    private int candidatePackets;
    private volatile bool stopped;
    private bool inStep;
    private bool closed;

    // The decode thread's alone, except for the frame's identity, which the lock guards.
    private readonly Action? failed;
    private bool decoderMade;
    private IVideoDecoder? decoder;
    private EncodedVideoFormat decoderFormat;
    private VideoAssembledFrame? pending;
    private InboundStream? pendingStream;
    private byte[] scratch = [];

    private TimeSpan? behindSince;
    private TimeSpan? behindAsked;
    private bool discontinuity;
    private bool waitingLogged;
    private bool noIndicationLogged;
    private bool sizeLogged;
    private bool staleLogged;
    private bool decoderThrowLogged;
    private bool sinkThrowLogged;

    private long framesReceived;
    private long framesDecoded;
    private long keyFramesDecoded;
    private long framesDropped;
    private long multiPacketFrames;
    private long framesRendered;
    private long freezes;
    private TimeSpan freezesDuration;
    private TimeSpan decodeTotal;
    private TimeSpan interFrameTotal;
    private double interFrameSquared;
    private TimeSpan jitterDelay;
    private TimeSpan jitterTarget;
    private long emitted;
    private long mediaPackets;
    private int width;
    private int height;
    private readonly long[] requests = new long[VideoReceiveStatistics.ReasonCount];
    private readonly long[] frameDurations = new long[FreezeFrames];
    private long frameDurationSum;
    private long frameDurationCount;
    private TimeSpan? renderedAt;

    // The picture that was delivered last: a larger layer of it that came too late for it is decoded, for what refers to it, and not shown.
    private uint? shownTimestamp;

    public VideoReceiveHalf(VideoPipelineOptions options, IOwnedVideoFrameSink sink, ILogger logger, VideoPipelineMetrics metrics, Action wake)
    {
        receiver = options.Receiver!;
        codecs = options.Codecs;
        failed = options.ReceiveFailed;
        map = options.MediaMap;
        time = options.TimeProvider;
        captureTimeline = options.CaptureTimeline;
        stepped = options.Stepped;
        this.sink = sink;
        paused = options.ReceivePaused;
        maxFrameRate = options.MaxDeliveredFrameRate;
        this.logger = logger;
        this.metrics = metrics;
        this.wake = wake;
        clock = new VideoPlayoutClock(options.Playout);
        startTimestamp = time.GetTimestamp();
        startTime = time.GetUtcNow();
    }

    /// <summary>Gets a value indicating whether <see cref="Step"/> is running.</summary>
    public bool IsStepping => Volatile.Read(ref inStep);

    /// <summary>Gets the assembler of the stream that is received, for tests of its bounds.</summary>
    public VideoFrameAssembler? Assembler
    {
        get
        {
            lock (gate)
            {
                return stream?.Assembler;
            }
        }
    }

    public RtpVideoMediaMap MediaMap
    {
        get
        {
            lock (gate)
            {
                return map;
            }
        }
    }

    // The receive loop ------------------------------------------------------------------------------------------

    /// <summary>Takes one packet of the receiver. Its payload is copied before the call returns.</summary>
    public void OnPacket(in RtpIncomingPacket packet)
    {
        bool due;
        TimeSpan now = Now();
        lock (gate)
        {
            if (stopped || paused || !map.CanReceive)
            {
                return;
            }

            uint ssrc = packet.Header.Ssrc;
            RtpVideoReceiveFormat? format = null;

            // Padding, and a payload type the section does not take, only fill their sequence numbers.
            bool known = map.TryGetReceiveFormat(packet.Header.PayloadType, out format);
            bool media = known && !packet.IsSkipped && !packet.Payload.IsEmpty;
            InboundStream? current = stream;
            if (current is null || ssrc != current.Ssrc)
            {
                // Padding can be the first packet to arrive of a stream, and its number is part of the first frame's: it
                // begins a stream when there is none. A source that has sent no media gives way to the first that does.
                if (current is null ? !known : !media || (current.HasMedia && !TakesOver(ssrc, now, current)))
                {
                    return;
                }

                current = Begin(ssrc, format!, restarted: current is { HasMedia: true });
            }

            long sequence = current.ExtendSequence(packet.Header.SequenceNumber);
            if (media && !SameFormat(current.Format, format!))
            {
                // Another codec under the same SSRC: a late packet of the old one does not switch back.
                if (sequence < current.HighestSequence)
                {
                    return;
                }

                current = Begin(ssrc, format!, restarted: true);
                sequence = current.ExtendSequence(packet.Header.SequenceNumber);
            }

            if (captureTimeline is not null && receiver.TryGetRemoteSenderReport(ssrc, out RtpRemoteSenderReport report))
            {
                // Design V-S5 section 5.3: each stream maps with its latest reports.
                (current.Capture ??= captureTimeline.CreateStream()).Observe(report, (int)ClockRate);
            }

            current.LastPacketAt = now;
            current.HasMedia |= media;
            if (media)
            {
                mediaPackets++;
            }

            current.ObserveTimestamp(packet.Header.Timestamp);
            VideoFrameAssembler assembler = current.Assembler;
            long completed = assembler.CompletedFrames;
            assembler.Insert(new VideoRtpPacket
            {
                SequenceNumber = sequence,
                Timestamp = packet.Header.Timestamp,
                Marker = packet.Header.Marker,
                Payload = media ? packet.Payload.Span : default,
                Arrival = packet.ArrivalTime,
                Skipped = !media,
                Orientation = packet.Extensions.VideoOrientation,
                PlayoutDelay = packet.Extensions.PlayoutDelay,
                DependencyDescriptor = packet.DependencyDescriptor.Span,
            });

            VideoKeyFrameNeeds needs = assembler.TakeKeyFrameNeeds();
            if ((needs & VideoKeyFrameNeeds.StreamRestarted) != 0)
            {
                current.Restart(sequence, packet.Header.Timestamp);
                clock.Reset();
                discontinuity = true;
            }

            Absorb(needs);
            long keyFrame = 0;
            if (media && assembler.IsOfNewestKeyFrame(packet.Header.Timestamp))
            {
                keyFrame = assembler.KeyFramesBegun;
                requester.OnKeyFrameBegan(assembler.NewestKeyFrameWidth, assembler.NewestKeyFrameHeight);
            }

            bool awaited = media && (assembler.Tracker.LastDecodedSequenceNumber is not { } last || sequence > last);
            due = requester.OnPacket(now, awaited, keyFrame);

            // After the packet is noted: a keyframe given up with its only packet is not one that is arriving.
            Count(current);
            due |= packet.Header.Marker || needs != VideoKeyFrameNeeds.None || assembler.CompletedFrames != completed;
        }

        if (due)
        {
            wake();
        }
    }

    // Design section 4.3: a stray packet restarts nothing.
    private bool TakesOver(uint ssrc, TimeSpan now, InboundStream current)
    {
        if (ssrc != candidate)
        {
            candidate = ssrc;
            candidatePackets = 0;
        }

        return ++candidatePackets >= TakeOverPackets && now - current.LastPacketAt >= TakeOverSilence;
    }

    // Called with the lock held.
    private InboundStream Begin(uint ssrc, RtpVideoReceiveFormat format, bool restarted)
    {
        // Another format under the same SSRC is the same stream on the call's timeline; a new SSRC starts without a time.
        RtpCaptureStream? capture = stream is { } left && left.Ssrc == ssrc ? left.Capture : null;
        Leave();
        var next = new InboundStream(ssrc, format) { Capture = capture };
        frameRateLimit.Reset();
        stream = next;
        candidate = 0;
        candidatePackets = 0;
        requester.Reset();
        requester.CanAsk = map.NegotiatesPictureLoss(format.PayloadType);
        clock.Reset();
        behindSince = null;
        discontinuity |= restarted;
        VideoPipelineLog.StreamStarted(logger, format.Format.Encoding, ssrc, format.PayloadType);
        return next;
    }

    // The frames that wait in a stream that is left are never delivered. Called with the lock held.
    private void Leave()
    {
        if (stream is { Assembler.WaitingFrames: > 0 and int waiting })
        {
            Drop(waiting);
        }

        stream = null;
    }

    // Whether a frame is of the stream as it is now: the sender may have changed, or started again, while the frame was
    // decoded or held. Such a frame says nothing about what follows. Called with the lock held.
    private bool IsCurrent(InboundStream of, int epoch) => ReferenceEquals(stream, of) && of.Assembler.Tracker.Epoch == epoch;

    private static bool SameFormat(RtpVideoReceiveFormat a, RtpVideoReceiveFormat b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (!a.Format.Equals(b.Format) || a.RequiresSpsPpsIdrInKeyFrame != b.RequiresSpsPpsIdrInKeyFrame ||
            a.ParameterSets.Count != b.ParameterSets.Count)
        {
            return false;
        }

        for (int i = 0; i < a.ParameterSets.Count; i++)
        {
            if (!a.ParameterSets[i].Span.SequenceEqual(b.ParameterSets[i].Span))
            {
                return false;
            }
        }

        return true;
    }

    // Called with the lock held.
    private void Absorb(VideoKeyFrameNeeds needs)
    {
        if (needs == VideoKeyFrameNeeds.None)
        {
            return;
        }

        if ((needs & (VideoKeyFrameNeeds.NoKeyFrame | VideoKeyFrameNeeds.StreamRestarted)) != 0)
        {
            requester.Need(VideoKeyFrameRequestReason.StreamStart);
        }

        if ((needs & VideoKeyFrameNeeds.MissingReference) != 0)
        {
            requester.Need(VideoKeyFrameRequestReason.MissingReference);
        }

        if ((needs & VideoKeyFrameNeeds.UnknownParameterSet) != 0)
        {
            requester.Need(VideoKeyFrameRequestReason.UnknownParameterSet);
        }

        if ((needs & VideoKeyFrameNeeds.BrokenFrame) != 0)
        {
            requester.Need(VideoKeyFrameRequestReason.BrokenFrame);
        }

        if ((needs & VideoKeyFrameNeeds.BufferCleared) != 0)
        {
            requester.Need(VideoKeyFrameRequestReason.BufferCleared);
        }

        // A keyframe that waits for its sets (StaleParameterSet) is a wait like the one for missing packets: it is read
        // from the assembler where the wait is timed.
    }

    // Takes over what the assembler counted since the last call. Called with the lock held.
    private void Count(InboundStream current)
    {
        VideoFrameAssembler assembler = current.Assembler;
        long received = assembler.CompletedFrames - current.Completed;
        if (received != 0)
        {
            current.Completed += received;
            framesReceived += received;
            metrics.FramesReceived(received);
        }

        long dropped = assembler.DroppedFrames - current.Dropped;
        if (dropped != 0)
        {
            current.Dropped += dropped;
            Drop(dropped);
        }

        if (assembler.UndecodableKeyFrames != current.UndecodableKeyFrames)
        {
            current.UndecodableKeyFrames = assembler.UndecodableKeyFrames;
            requester.KeyFrameEnded();
            requester.OnKeyFrameUndecodable();
        }
    }

    private void Drop(long count)
    {
        framesDropped += count;
        metrics.FramesDropped(count);
    }

    // The application and the transport --------------------------------------------------------------------------

    public void Need(VideoKeyFrameRequestReason reason)
    {
        lock (gate)
        {
            requester.Need(reason);
        }

        wake();
    }

    /// <summary>See <see cref="VideoPipeline.SetReceiving"/>.</summary>
    public void SetReceiving(bool pause, double? frameRate, IOwnedVideoFrameSink? nextSink)
    {
        lock (gate)
        {
            // A new sink says that this side paused since the last call, though it may have resumed again.
            bool replaced = nextSink is not null && !ReferenceEquals(nextSink, sink);
            bool wasPaused = paused;
            if ((pause && !wasPaused) || replaced)
            {
                ForgetStream();
            }

            if (frameRate != maxFrameRate)
            {
                frameRateLimit.Reset();
                ResetFreezeMeasure();
            }

            resumed = !pause && (resumed || wasPaused || replaced);
            paused = pause;
            maxFrameRate = frameRate;
            sink = nextSink ?? sink;
        }

        wake();
    }

    // A pause of this side is no loss: nothing of the stream is counted as dropped, asked for or measured across it. Called
    // with the lock held.
    private void ForgetStream()
    {
        if (stream is { } current)
        {
            current.Forgotten = true;
            leftEncoding = current.Format.Format.Encoding;
            stream = null;
            discontinuity = true;
        }

        candidate = 0;
        candidatePackets = 0;
        requester.Reset();
        clock.Reset();
        behindSince = null;
        frameRateLimit.Reset();
        ResetFreezeMeasure();
    }

    // Called with the lock held.
    private void ResetFreezeMeasure()
    {
        renderedAt = null;
        frameDurationSum = 0;
        frameDurationCount = 0;
        Array.Clear(frameDurations);
    }

    public void Update(RtpVideoMediaMap next)
    {
        lock (gate)
        {
            if (map.CanReceive != next.CanReceive)
            {
                // Time the peer sent nothing because it was told not to is no freeze (design V-S5 section 2.2): the measure
                // starts again with the first picture after it.
                ResetFreezeMeasure();
            }

            map = next;
            if (stream is { } current)
            {
                if (next.CanReceive && next.TryGetReceiveFormat(current.Format.PayloadType, out RtpVideoReceiveFormat? format) &&
                    SameFormat(current.Format, format))
                {
                    requester.CanAsk = next.NegotiatesPictureLoss(format.PayloadType);
                }
                else
                {
                    // The next packet starts a new stream under the new map.
                    Leave();
                    requester.Reset();
                    discontinuity = true;
                }
            }

            VideoPipelineLog.MediaMapUpdated(logger, next.CanReceive);
        }

        wake();
    }

    /// <summary>Gets the packets with media taken so far; padding is none.</summary>
    public long MediaPackets
    {
        get
        {
            lock (gate)
            {
                return mediaPackets;
            }
        }
    }

    public VideoReceiveStatistics Statistics()
    {
        lock (gate)
        {
            return new VideoReceiveStatistics
            {
                FramesReceived = framesReceived,
                FramesDecoded = framesDecoded,
                KeyFramesDecoded = keyFramesDecoded,
                FramesDropped = framesDropped,
                FramesAssembledFromMultiplePackets = multiPacketFrames,
                FramesRendered = framesRendered,
                FreezeCount = freezes,
                TotalFreezesDuration = freezesDuration,
                TotalDecodeTime = decodeTotal,
                TotalInterFrameDelay = interFrameTotal,
                TotalSquaredInterFrameDelay = interFrameSquared,
                JitterBufferDelay = jitterDelay,
                JitterBufferTargetDelay = jitterTarget,
                JitterBufferEmittedCount = emitted,
                Encoding = stream?.Format.Format.Encoding ?? (paused ? leftEncoding : null),
                FrameWidth = width,
                FrameHeight = height,
                KeyFrameRequestCounts = [.. requests],
            };
        }
    }

    // The decode thread ------------------------------------------------------------------------------------------

    /// <summary>Decodes at most one frame that is due, delivers it, and sends the keyframe request that is due.</summary>
    public long? Step()
    {
        if (stopped)
        {
            return null;
        }

        Volatile.Write(ref inStep, true);
        try
        {
            return StepOnce();
        }
        finally
        {
            Volatile.Write(ref inStep, false);

            // Without a thread nobody else closes a pipeline that was disposed from its sink.
            if (stopped && stepped)
            {
                Close();
            }
        }
    }

    private long? StepOnce()
    {
        bool ask;
        lock (gate)
        {
            if (paused)
            {
                return null;
            }

            ask = resumed;
            resumed = false;
        }

        // Calls to the transport are made outside the lock, here and below.
        if (ask)
        {
            AskAtResume();
        }

        TimeSpan? roundTrip = receiver.RoundTripTime;
        PrepareDecoder();

        VideoAssembledFrame? frame = null;
        InboundStream current;
        TimeSpan? playAt = null;
        long keyFrameFrom = -1;
        TimeSpan now = Now();
        lock (gate)
        {
            if (stream is not { } active)
            {
                return null;
            }

            current = active;
            if (pending is not null && !IsCurrent(pendingStream!, pending.Epoch))
            {
                pendingStream!.Assembler.Recycle(pending);
                pending = null;
                Drop(pendingStream.Forgotten ? 0 : 1);
            }

            VideoFrameAssembler assembler = current.Assembler;
            if (requester.IsOversize || current.NoDecoder)
            {
                assembler.DiscardDeltaFrames();
            }

            if (pending is null)
            {
                // A picture waits for a larger layer of it as long as one waits for repair at all, and then goes on without.
                TimeSpan repair = KeyFrameRequester.RepairWait(roundTrip);
                if (assembler.TryTakeDecodable(time.GetUtcNow() - repair, out VideoAssembledFrame taken))
                {
                    pending = taken;
                    pendingStream = current;
                    Observe(current, taken, roundTrip);
                    if (taken.IsKeyFrame)
                    {
                        if (assembler.IsOfNewestKeyFrame(taken.Timestamp))
                        {
                            requester.KeyFrameEnded();
                        }

                        keyFrameFrom = taken.FirstSequenceNumber;
                    }
                }
                else
                {
                    behindSince = null;
                    if (assembler.HeldForLayersSince is { } since)
                    {
                        playAt = since + repair - startTime;
                    }
                }

                Absorb(assembler.TakeKeyFrameNeeds());
            }

            if (pending is not null)
            {
                TimeSpan at = clock.PlayoutTime(current.RtpTime(pending.Timestamp), now);
                if (clock.IsSmoothed)
                {
                    at -= clock.DecodeTime;
                }

                if (at <= now || at - now > MaxHold || current.NoDecoder)
                {
                    FallingBehind(current, pending, now);
                    frame = pending;
                    pending = null;
                }
                else
                {
                    playAt = at;
                }
            }

            Count(current);
        }

        // Design section 3.6: nothing before a whole keyframe is needed any more.
        if (keyFrameFrom >= 0)
        {
            receiver.StopRepairBefore(current.Ssrc, (ushort)keyFrameFrom);
        }

        if (frame is not null)
        {
            if (current.NoDecoder)
            {
                lock (gate)
                {
                    current.Assembler.Recycle(frame);
                    Drop(1);
                }
            }
            else
            {
                Decode(current, frame);
            }
        }

        long? next = AskForKeyFrame(current, roundTrip, playAt);

        // Another frame may be waiting behind the one that was decoded.
        return frame is not null ? time.GetTimestamp() : next;
    }

    private void PrepareDecoder()
    {
        InboundStream? current;
        lock (gate)
        {
            current = stream;
        }

        if (current is null || current.NoDecoder || (decoder is not null && decoderFormat.Equals(current.Format.Format)))
        {
            return;
        }

        DisposeDecoder();
        EncodedVideoFormat format = current.Format.Format;
        string? reason;
        try
        {
            if (codecs.TryCreateDecoder(format, out IVideoDecoder? created, out reason))
            {
                decoder = created;
                decoderFormat = format;
                decoderMade = true;
                return;
            }
        }
        catch (Exception exception)
        {
            reason = exception.GetType().Name;
        }

        lock (gate)
        {
            current.NoDecoder = true;
            requester.CanAsk = false;
        }

        VideoPipelineLog.NoDecoder(logger, format.Encoding, reason);
        if (!decoderMade)
        {
            failed?.Invoke();
        }
    }

    private void DisposeDecoder()
    {
        if (decoder is { } old)
        {
            decoder = null;
            old.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    // A whole frame left the assembler. Called with the lock held.
    private void Observe(InboundStream current, VideoAssembledFrame frame, TimeSpan? roundTrip)
    {
        if (frame.PlayoutDelay is { } bounds)
        {
            clock.SetPeerDelay(bounds);
        }

        clock.Observe(current.RtpTime(frame.Timestamp), frame.LastArrival - startTime, frame.Reordered, roundTrip);
    }

    // Design section 5.4: the frames that could be decoded now and wait for the decoder. Frames held for their playout time
    // do not count. Called with the lock held.
    private void FallingBehind(InboundStream current, VideoAssembledFrame frame, TimeSpan now)
    {
        VideoFrameAssembler assembler = current.Assembler;
        long last = frame.LastSequenceNumber;
        uint newest = frame.Timestamp;
        for (int i = 0; i < assembler.WaitingFrames; i++)
        {
            VideoAssembledFrame next = assembler.WaitingFrame(i);
            if (next.FirstSequenceNumber <= last)
            {
                continue;
            }

            if (!assembler.Follows(last, next.FirstSequenceNumber) ||
                (clock.IsSmoothed && clock.PlayoutTime(current.RtpTime(next.Timestamp), now) > now))
            {
                break;
            }

            newest = next.Timestamp;
            last = next.LastSequenceNumber;
        }

        var backlog = TimeSpan.FromTicks((int)(newest - frame.Timestamp) * TimeSpan.TicksPerSecond / ClockRate);
        if (backlog <= BehindBacklog)
        {
            behindSince = null;
            return;
        }

        behindSince ??= now;
        if (now - behindSince >= BehindTime && (behindAsked is null || now - behindAsked >= BehindInterval))
        {
            behindAsked = now;
            requester.Need(VideoKeyFrameRequestReason.DecoderBehind);
        }
    }

    private void Decode(InboundStream current, VideoAssembledFrame frame)
    {
        ReadOnlyMemory<byte> data;
        if (frame.PrefixLength == 0)
        {
            data = frame.Buffer.AsMemory(0, frame.Length);
        }
        else
        {
            if (scratch.Length < frame.DataLength)
            {
                scratch = new byte[System.Numerics.BitOperations.RoundUpToPowerOf2((uint)frame.DataLength)];
            }

            frame.TryWriteData(scratch, out int written);
            data = scratch.AsMemory(0, written);
        }

        bool moved = false;
        TimeSpan? captureTime = current.Capture?.Map(frame.Timestamp, (int)ClockRate, out moved);
        if (moved)
        {
            lock (gate)
            {
                discontinuity = true;
            }
        }

        Vp8RtpDescriptor? vp8 = frame.Vp8;
        var encoded = new EncodedVideoFrame
        {
            Format = current.Format.Format,
            Data = data,
            IsKeyFrame = frame.IsKeyFrame,
            Width = frame.Width,
            Height = frame.Height,
            RtpTimestamp = frame.Timestamp,
            CaptureTime = captureTime,
            Layers = new VideoLayerIds((byte)frame.SpatialId, (byte)frame.TemporalId, vp8?.LayerSync ?? false),
        };

        long before = time.GetTimestamp();
        VideoCodecStatus status;
        try
        {
            status = decoder!.Decode(encoded, output);
        }
        catch (Exception exception)
        {
            status = VideoCodecStatus.InvalidInput;
            if (!decoderThrowLogged)
            {
                decoderThrowLogged = true;
                VideoPipelineLog.DecoderThrew(logger, exception.GetType().Name);
            }
        }

        TimeSpan took = time.GetElapsedTime(before);
        metrics.Decode(took);

        // SinkBackpressure says the frame was decoded and its picture not taken: it stays a reference.
        bool decoded = status is VideoCodecStatus.Success or VideoCodecStatus.SinkBackpressure;
        bool keyFrame = frame.IsKeyFrame;
        bool refused = false;
        long lastSequence = frame.LastSequenceNumber;
        int refusedWidth = frame.Width;
        int refusedHeight = frame.Height;
        DateTimeOffset lastArrival = frame.LastArrival;
        VideoRotation rotation = frame.Rotation;
        uint timestamp = frame.Timestamp;
        int epoch = frame.Epoch;
        bool live;
        TimeSpan now = Now();
        lock (gate)
        {
            decodeTotal += took;
            emitted++;
            TimeSpan held = time.GetUtcNow() - frame.FirstArrival;
            jitterDelay += held > TimeSpan.Zero ? held : TimeSpan.Zero;
            jitterTarget += clock.CurrentDelay;
            clock.ObserveDecode(took);
            live = IsCurrent(current, epoch);
            VideoFrameAssembler assembler = current.Assembler;
            if (decoded)
            {
                // A keyframe that skips over frames is a jump.
                if (live && keyFrame && assembler.Tracker.LastDecodedSequenceNumber is { } previous &&
                    !assembler.Follows(previous, frame.FirstSequenceNumber))
                {
                    discontinuity = true;
                }

                assembler.Tracker.Decoded(frame);
                framesDecoded++;
                keyFramesDecoded += keyFrame ? 1 : 0;
                multiPacketFrames += frame.PacketCount > 1 ? 1 : 0;
                metrics.FrameDecoded();
                if (live)
                {
                    requester.OnDecoded(keyFrame);
                }
            }
            else
            {
                assembler.Tracker.RequireKeyFrame();
                Drop(1);
                if (live)
                {
                    if (status == VideoCodecStatus.UnsupportedFormat && keyFrame)
                    {
                        requester.RefuseSize(refusedWidth, refusedHeight);
                        refused = true;
                    }
                    else
                    {
                        if (keyFrame)
                        {
                            requester.OnKeyFrameUndecodable();
                        }

                        requester.Need(VideoKeyFrameRequestReason.DecodeFailure);
                    }
                }
            }

            assembler.Recycle(frame);
        }

        if (refused && !sizeLogged)
        {
            sizeLogged = true;
            VideoPipelineLog.SizeRefused(logger, refusedWidth, refusedHeight);
        }

        OwnedVideoFrame picture = output.Take(out int extra);
        if (extra > 0)
        {
            lock (gate)
            {
                Drop(extra);
            }
        }

        if (!decoded)
        {
            picture.Lease?.Dispose();
            return;
        }

        decoderThrowLogged = false;
        if (live)
        {
            receiver.StopRepairBefore(current.Ssrc, (ushort)(lastSequence + 1));
        }

        if (picture.Lease is null)
        {
            if (status == VideoCodecStatus.SinkBackpressure)
            {
                lock (gate)
                {
                    Drop(1);
                }
            }

            return;
        }

        Deliver(current, epoch, picture, timestamp, captureTime, lastArrival, rotation);
    }

    private void Deliver(
        InboundStream current,
        int epoch,
        OwnedVideoFrame picture,
        uint timestamp,
        TimeSpan? captureTime,
        DateTimeOffset observedAt,
        VideoRotation rotation)
    {
        bool sizeChanged;
        bool skip;
        bool again;
        bool first;
        TimeSpan now = Now();
        VideoFrameFormat format = picture.Frame.Format;
        IOwnedVideoFrameSink? target;
        lock (gate)
        {
            sizeChanged = format.Width != width || format.Height != height;
            width = format.Width;
            height = format.Height;

            // Design section 5.4: a late frame that the next one has overtaken is decoded and not shown.
            skip = clock.IsSmoothed && renderedAt is { } last && now - last < MaxDeliveryGap &&
                current.Assembler.WaitingFrames > 0 &&
                clock.PlayoutTime(current.RtpTime(current.Assembler.WaitingFrame(0).Timestamp), now) <= now;
            again = shownTimestamp == timestamp && !discontinuity;
            target = current.Forgotten || paused || again ? null : sink;

            // The first picture after a gap is shown whatever its time.
            if (target is not null && !skip && maxFrameRate is { } rate)
            {
                skip = !frameRateLimit.Take(current.RtpTime(timestamp), rate, always: discontinuity);
            }

            first = discontinuity && !skip && IsCurrent(current, epoch);
            if (first)
            {
                discontinuity = false;
            }

            if (skip && target is not null)
            {
                Drop(1);
            }

            shownTimestamp = timestamp;
        }

        if (sizeChanged)
        {
            VideoPipelineLog.SizeChanged(logger, format.Width, format.Height);
        }

        if (target is null || skip || stopped)
        {
            picture.Dispose();
            return;
        }

        var delivered = new OwnedVideoFrame
        {
            Frame = picture.Frame with
            {
                RtpTimestamp = timestamp,
                CaptureTime = captureTime,
                ObservedAt = observedAt,
                Rotation = rotation,
                Flags = first ? VideoFrameFlags.Discontinuity : VideoFrameFlags.None,
            },
            Lease = picture.Lease,
        };

        bool taken = false;
        try
        {
            taken = target.TryWrite(delivered);
            if (taken)
            {
                sinkThrowLogged = false;
            }
        }
        catch (Exception exception)
        {
            if (!sinkThrowLogged)
            {
                sinkThrowLogged = true;
                VideoPipelineLog.SinkThrew(logger, exception.GetType().Name);
            }
        }

        if (!taken)
        {
            delivered.Dispose();
        }

        lock (gate)
        {
            if (current.Forgotten)
            {
                // This side paused as it was handed over.
            }
            else if (taken)
            {
                Rendered(now);
            }
            else
            {
                Drop(1);

                // The next frame delivered is still the first after the gap.
                discontinuity |= first;
            }
        }
    }

    // W3C's inter-frame delays and freezes, over delivered frames. Called with the lock held.
    private void Rendered(TimeSpan now)
    {
        framesRendered++;
        metrics.FrameRendered();
        if (renderedAt is { } last)
        {
            TimeSpan gap = now - last;
            interFrameTotal += gap;
            interFrameSquared += gap.TotalSeconds * gap.TotalSeconds;
            long held = Math.Min(frameDurationCount, FreezeFrames);
            if (held >= MinFreezeFrames)
            {
                long average = frameDurationSum / held;
                if (gap.Ticks >= Math.Max(3 * average, average + (150 * TimeSpan.TicksPerMillisecond)))
                {
                    freezes++;
                    freezesDuration += gap;
                    metrics.Freeze(gap);
                }
            }

            ref long slot = ref frameDurations[(int)(frameDurationCount % FreezeFrames)];
            frameDurationSum += gap.Ticks - (frameDurationCount >= FreezeFrames ? slot : 0);
            slot = gap.Ticks;
            frameDurationCount++;
        }

        renderedAt = now;
    }

    // The picture is wanted again: the sender is asked at once, without waiting for a packet of it. A sender that sent nothing
    // yet is asked when its first packets need it.
    private void AskAtResume()
    {
        if (!receiver.RequestKeyFrame(RtpKeyFrameReason.UnrecoveredLoss))
        {
            return;
        }

        lock (gate)
        {
            requester.Sent(Now());
            requests[(int)VideoKeyFrameRequestReason.StreamStart]++;
        }

        metrics.KeyFrameRequested(VideoKeyFrameRequestReason.StreamStart);
    }

    // Design section 5.5: sends the indication that is due, and returns when to look again.
    private long? AskForKeyFrame(InboundStream current, TimeSpan? roundTrip, TimeSpan? playAt)
    {
        TimeSpan now = Now();
        bool due;
        bool stale = false;
        bool noIndication = false;
        bool recovered = false;
        byte payloadType;
        VideoKeyFrameRequestReason reason;
        lock (gate)
        {
            if (!ReferenceEquals(stream, current))
            {
                return time.GetTimestamp();
            }

            VideoFrameAssembler assembler = current.Assembler;
            Span<long> blocking = stackalloc long[1];
            bool waitsForSets = assembler.IsAwaitingParameterSets;
            requester.OnBlocked(
                assembler.CopyBlockingSequenceNumbers(blocking) > 0 ? blocking[0] : waitsForSets ? -1 : null,
                now);
            if (waitsForSets && !staleLogged)
            {
                staleLogged = true;
                stale = true;
            }

            due = requester.IsDue(now, roundTrip, out reason);
            payloadType = current.Format.PayloadType;
            if (requester.IsNeeded && !requester.CanAsk && !current.NoDecoder && !noIndicationLogged)
            {
                noIndicationLogged = true;
                noIndication = true;
            }

            if (!requester.IsNeeded && waitingLogged)
            {
                waitingLogged = false;
                recovered = true;
            }
        }

        if (stale)
        {
            VideoPipelineLog.StaleParameterSets(logger);
        }

        if (noIndication)
        {
            VideoPipelineLog.NoPictureLossIndication(logger, payloadType);
        }

        if (recovered)
        {
            VideoPipelineLog.Recovered(logger);
        }

        bool sent = due && receiver.RequestKeyFrame(reason switch
        {
            VideoKeyFrameRequestReason.DecodeFailure => RtpKeyFrameReason.DecodeFailure,
            VideoKeyFrameRequestReason.RepairOverflow => RtpKeyFrameReason.RepairOverflow,
            _ => RtpKeyFrameReason.UnrecoveredLoss,
        });

        bool waiting = false;
        TimeSpan? next;
        lock (gate)
        {
            if (sent)
            {
                requester.Sent(now);
                requests[(int)reason]++;
                metrics.KeyFrameRequested(reason);
                if (!waitingLogged)
                {
                    waitingLogged = true;
                    waiting = true;
                }
            }
            else if (due)
            {
                requester.NotSent(now);
            }

            next = requester.NextAt(now, roundTrip);
        }

        if (waiting)
        {
            VideoPipelineLog.WaitingForKeyFrame(logger, reason);
        }

        if (playAt is { } play && (next is null || play < next))
        {
            next = play;
        }

        return next is { } at ? Timestamp(at) : null;
    }

    private TimeSpan Now() => time.GetElapsedTime(startTimestamp);

    // Rounded up, so that a step at the returned time finds it reached.
    private long Timestamp(TimeSpan at)
    {
        Int128 scaled = (Int128)at.Ticks * time.TimestampFrequency;
        return startTimestamp + (long)((scaled + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond);
    }

    // Ending -----------------------------------------------------------------------------------------------------

    /// <summary>No packet is taken and no sink is called from now on, except for a call that is under way.</summary>
    public void Stop()
    {
        lock (gate)
        {
            stopped = true;
        }
    }

    /// <summary>Releases what the decode thread owns. It runs on that thread, after its last step.</summary>
    public void Close()
    {
        lock (gate)
        {
            if (closed)
            {
                return;
            }

            closed = true;
            if (pending is not null)
            {
                pendingStream!.Assembler.Recycle(pending);
                pending = null;
            }
        }

        DisposeDecoder();
        VideoPipelineLog.ReceiveStopped(logger, framesReceived, framesRendered);
    }

    // One SSRC with one format: what is decoded, and how its numbers are extended.
    private sealed class InboundStream
    {
        // Extended numbers start here, so that reordering at the start never makes one negative.
        private const long Base = 1L << 32;

        private bool hasSequence;
        private bool hasTimestamp;
        private long newestTimestamp;

        public InboundStream(uint ssrc, RtpVideoReceiveFormat format)
        {
            Ssrc = ssrc;
            Format = format;
            Assembler = new VideoFrameAssembler(format.Format, format.RequiresSpsPpsIdrInKeyFrame, format.ParameterSets);
        }

        public uint Ssrc { get; }

        public RtpVideoReceiveFormat Format { get; }

        public VideoFrameAssembler Assembler { get; }

        // The stream's place on the call's timeline, once a sender report arrived.
        public RtpCaptureStream? Capture { get; set; }

        public long HighestSequence { get; private set; }

        public TimeSpan LastPacketAt { get; set; }

        public bool HasMedia { get; set; }

        public bool NoDecoder { get; set; }

        /// <summary>Gets or sets whether this side paused since the stream was received.</summary>
        public bool Forgotten { get; set; }

        public long Completed { get; set; }

        public long Dropped { get; set; }

        public long UndecodableKeyFrames { get; set; }

        public long ExtendSequence(ushort sequenceNumber)
        {
            if (!hasSequence)
            {
                hasSequence = true;
                return HighestSequence = Base + sequenceNumber;
            }

            long extended = HighestSequence + (short)(sequenceNumber - (ushort)HighestSequence);
            HighestSequence = Math.Max(HighestSequence, extended);
            return extended;
        }

        public void ObserveTimestamp(uint timestamp)
        {
            if (!hasTimestamp)
            {
                hasTimestamp = true;
                newestTimestamp = Base + timestamp;
                return;
            }

            newestTimestamp = Math.Max(newestTimestamp, Extend(timestamp));
        }

        public long Extend(uint timestamp) => newestTimestamp + (int)(timestamp - (uint)newestTimestamp);

        public TimeSpan RtpTime(uint timestamp) =>
            TimeSpan.FromTicks((long)((Int128)Extend(timestamp) * TimeSpan.TicksPerSecond / ClockRate));

        // The sender started again: its numbers and its clock are new ones.
        public void Restart(long sequence, uint timestamp)
        {
            HighestSequence = sequence;
            newestTimestamp = Base + timestamp;
            Capture?.Restart();
        }
    }

    // What the decoder writes, held until the reference is recorded and the picture can be delivered without a lock.
    private sealed class DecodedPicture : IOwnedVideoFrameSink
    {
        private OwnedVideoFrame held;
        private int replaced;

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            if (held.Lease is not null)
            {
                held.Dispose();
                replaced++;
            }

            held = frame;
            return true;
        }

        public OwnedVideoFrame Take(out int dropped)
        {
            OwnedVideoFrame taken = held;
            held = default;
            dropped = replaced;
            replaced = 0;
            return taken;
        }
    }
}
