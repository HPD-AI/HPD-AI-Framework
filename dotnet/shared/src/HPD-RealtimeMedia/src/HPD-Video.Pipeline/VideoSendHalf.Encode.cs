#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline;

// Sizes, rates, the encoders and the packets (design V-S4 sections 6.3 to 6.6, V-S6 sections 3.3 and 3.4). Only the stepping thread is here.
internal sealed partial class VideoSendHalf : IEncodedVideoFrameSink
{
    private readonly VideoSizeLadder ladder;
    private readonly VideoSendLayer[] layers;
    private readonly VideoCpuRule? processor;

    // The layers from the largest picture to the smallest, for the frame being encoded.
    private readonly int[] bySize;
    private readonly RtpLayerBitrates[] askedEncodings;
    private long? askedMaximum;
    private byte[] payload = [];
    private double targetFrameRate = 30;
    private bool failing;
    private bool tooSmall;
    private bool configured;

    // Of the frame and the size being encoded.
    private VideoSendLayer current = null!;
    private VideoRotation headerRotation;
    private bool writeRotation;
    private bool wrote;
    private long encodeStarted;
    private uint frameTimestamp;

    // The source's frames are counted here; what was made of them is counted for each layer.
    private readonly VideoSendStatistics statistics = new();

    private bool Several => layers.Length > 1;

    private void ApplyMap()
    {
        RtpVideoMediaMap? next;
        lock (gate)
        {
            next = pendingMap;
            pendingMap = null;
        }

        if (next is null)
        {
            return;
        }

        bool changed = next.SendFormat != map.SendFormat;
        map = next;
        foreach (VideoSendLayer layer in layers)
        {
            layer.Refused = null;
            lock (gate)
            {
                layer.Unusable = false;
            }
        }

        if (changed)
        {
            foreach (VideoSendLayer layer in layers)
            {
                layer.Packetizer = packetizers(next.SendFormat);
                lock (gate)
                {
                    layer.Broken = true;
                }
            }

            // Last, so that an encoder that throws as it goes leaves the new map in force.
            ReleaseEncoders();
        }
    }

    private void ReleaseEncoders()
    {
        foreach (VideoSendLayer layer in layers)
        {
            ReleaseEncoder(layer);
        }
    }

    private static void ReleaseEncoder(VideoSendLayer layer)
    {
        if (layer.Encoder is { } last)
        {
            layer.Encoder = null;
            ValueTask disposal = last.DisposeAsync();
            if (!disposal.IsCompletedSuccessfully)
            {
                disposal.AsTask().GetAwaiter().GetResult();
            }
        }
    }

    // What the sender asks of the allocator: the picture's maximum for a lone encoding, or the range of each size.
    private void AskAllocation(long? maximum, IReadOnlyList<RtpLayerBitrates>? sizes) => sender.SetAllocationParameters(new RtpAllocationParameters
    {
        MinBitrate = VideoSendRate.MinBitrate,
        EnforceMinimum = false,
        Elastic = true,
        MaxBitrate = maximum,
        Layers = sizes,
        ScreenContent = options.IsScreenContent,
    });

    // A size the source is too small for is off (design V-S6 section 3.3), except the largest, which is all that is left of a small source.
    private void SuspendTooSmall(int width, int height)
    {
        int largest = sender.LargestEncoding;
        foreach (VideoSendLayer layer in layers)
        {
            bool small = layer.Index != largest && VideoSendSizes.IsTooSmall(width, height, ScaleOf(sender.CurrentEncoding(layer.Index), layer.Index));
            if (small != layer.OffTooSmall)
            {
                layer.OffTooSmall = small;
                sender.SetSuspended(new(layer.Index), RtpSuspendReason.SourceTooSmall, small);
                VideoPipelineLog.SizeTooSmall(logger, layer.Index, small);
            }
        }
    }

    // What the application set, or the default of W3C's sendEncodings: each encoding half the next one.
    private double ScaleOf(RtpEncodingParameters encoding, int index) => encoding.ScaleResolutionDownBy ?? (1 << (layers.Length - 1 - index));

    private Outcome Encode(in VideoFrame source, bool first, long rtp, RtpSenderAllocation allocation, long now)
    {
        long started = time.GetTimestamp();
        RtpPeerVideoRequest peer = sender.PeerRequest;
        VideoEncoderLimits limits = map.PeerLimits;
        double peerScale = peer.ScaleResolutionDownBy ?? 1;
        double fastest = 0;
        int onCount = 0;
        bool fits = false;
        bool askChanged = false;
        foreach (VideoSendLayer layer in layers)
        {
            RtpEncodingParameters encoding = sender.CurrentEncoding(layer.Index);
            double scale = ScaleOf(encoding, layer.Index);
            layer.Scale = scale;
            layer.AskedFrameRate = Math.Min(options.MaxFrameRate, Math.Min(encoding.MaxFramerate ?? double.MaxValue, peer.MaxFramerate ?? double.MaxValue));
            layer.FrameRate = Math.Min(layer.AskedFrameRate, limits.MaxFrameRate ?? double.MaxValue);
            bool can = VideoSizeLadder.TryFit(
                source.Format.Width, source.Format.Height, scale * peerScale, map.SendFormat, limits, layer.FrameRate, out layer.Scaled, out layer.Fitted);
            fits |= can;
            lock (gate)
            {
                layer.Unusable = !can;
                layer.Encode = layer.On && can;
                onCount += layer.On ? 1 : 0;
            }

            if (layer.Encode)
            {
                fastest = Math.Max(fastest, layer.FrameRate);
            }

            // Each size's range follows its picture, whether it is on or not: the allocator has to know what turns it on.
            if (Several && can)
            {
                (long min, long target, long max) = VideoSendSizes.Bitrates(layer.Fitted.Pixels);
                var range = new RtpLayerBitrates(new(layer.Index), min, target, max);
                askChanged |= askedEncodings[layer.Index] != range;
                askedEncodings[layer.Index] = range;
            }
            else if (!Several && can)
            {
                long maximum = VideoSendRate.DefaultMaximum(layer.Fitted.Pixels);
                if (maximum != askedMaximum)
                {
                    askedMaximum = maximum;
                    AskAllocation(maximum, null);
                }
            }
        }

        if (!fits)
        {
            if (!tooSmall)
            {
                tooSmall = true;
                VideoPipelineLog.SourceTooSmall(logger, source.Format.Width, source.Format.Height);
            }

            return Skipped(Outcome.Unusable);
        }

        if (askChanged)
        {
            // The allocator keeps the list, so it gets its own.
            AskAllocation(null, [.. askedEncodings]);
        }

        int maxPayload = sender.MaxPayloadSize;
        if (maxPayload <= 0)
        {
            return Skipped(Outcome.Unusable);
        }

        if (fastest == 0)
        {
            // Every size was turned off since the step looked, or none that is on can be received: the allocation catches up.
            holdUntil = now + Ticks(PausedPoll);
            return Outcome.Deferred;
        }

        double measured = takenInterval is { Ticks: > 0 } interval ? 1 / interval.TotalSeconds : fastest;
        measured = Math.Clamp(measured, Math.Min(1, fastest), fastest);

        VideoRotation rotation = source.Rotation;
        bool sendRotation = sender.SendsVideoOrientation;
        VideoRotation turn = sendRotation ? VideoRotation.None : rotation;

        // Too little for several sizes removes the largest, which the allocator does; the ladder applies to the last one left.
        bool ladderApplies = onCount == 1;
        if (!ladderApplies)
        {
            ladder.Reset();
        }

        ladderTarget = fastest;
        limitedByRate = false;
        int deferred = 0;
        int candidates = 0;
        foreach (VideoSendLayer layer in layers)
        {
            if (!layer.Encode)
            {
                continue;
            }

            candidates++;
            Plan(layer, source, first, allocation, maxPayload, measured, limits, turn, ladderApplies, now, out bool waits);
            deferred += waits ? 1 : 0;
        }

        targetFrameRate = ladderTarget;

        int ready = 0;
        foreach (VideoSendLayer layer in layers)
        {
            ready += layer.Encode ? 1 : 0;
        }

        if (ready == 0)
        {
            if (deferred > 0)
            {
                holdUntil = now + Ticks(QueuedKeyFramePoll);
                return Outcome.Deferred;
            }

            return Skipped(candidates == 0 ? Outcome.Encoded : Outcome.Unusable);
        }

        uint timestamp;
        lock (gate)
        {
            timestamp = first || !clock.HasSent ? clock.Assign(rtp) : clock.AssignRepeat();
        }

        headerRotation = rotation;
        writeRotation = sendRotation;
        frameTimestamp = timestamp;
        ScaleSizes(source);

        bool anyWrote = false;
        bool anyKeyFrame = false;

        // The smallest first: it is what everybody can fall back to.
        for (int at = bySize.Length - 1; at >= 0; at--)
        {
            VideoSendLayer layer = layers[bySize[at]];
            if (!layer.Encode)
            {
                continue;
            }

            anyKeyFrame |= layer.Needed;
            anyWrote |= EncodeSize(layer, source, turn, timestamp);
        }

        attemptedAt = now;
        repeatAt = now + Ticks(RepeatAfter(first || anyKeyFrame || !anyWrote));
        TimeSpan took = time.GetElapsedTime(started);
        WatchProcessor(took, PlannedFrameRate(measured, targetFrameRate), now);
        Limit(now);
        return anyWrote ? Outcome.Encoded : Skipped(Outcome.Encoded);
    }

    // Of the one size the ladder applies to: its frame rate, and whether the bit rate lowers it.
    private double ladderTarget;
    private bool limitedByRate;

    // Decides the size, the rate and the keyframe of one size, and configures its encoder. Encode stays set when it is to be encoded.
    private void Plan(
        VideoSendLayer layer,
        in VideoFrame source,
        bool first,
        RtpSenderAllocation allocation,
        int maxPayload,
        double measured,
        in VideoEncoderLimits limits,
        VideoRotation turn,
        bool ladderApplies,
        long now,
        out bool waits)
    {
        waits = false;
        bool needed;
        bool anyway;
        lock (gate)
        {
            needed = layer.NeedsKeyFrame;
            anyway = layer.Forced;
        }

        // A size whose packets still fill the pacer is left out of this frame; its encoder refers only to what it encoded.
        if (Several && !needed && sender.QueuedDuration(layer.Index) > options.MaxSendQueue)
        {
            layer.Encode = false;
            return;
        }

        // A size asked for fewer frames than another skips some of those taken.
        if (Several && first && !needed && !TakeAtSizeRate(layer))
        {
            layer.Encode = false;
            return;
        }

        RtpEncodingParameters encoding = sender.CurrentEncoding(layer.Index);
        long? maximum = Several
            ? Lower(encoding.MaxBitrate, askedEncodings[layer.Index].MaxBitrate)
            : Lower(encoding.MaxBitrate, sender.MaxTotalBitrate);
        long rate = VideoSendRate.Encoder(
            allocation.GetLayer(new(layer.Index)).Bitrate,
            sender.PacketOverheadBytes,
            maxPayload,
            measured,
            sender.RetransmittedBitrate(layer.Index),
            layer.Encoder?.Info.MinBitrate ?? 0,
            layer.Encoder?.Info.MaxBitrate ?? long.MaxValue,
            maximum,
            limits.MaxBitrate);

        double frameRate = layer.FrameRate;
        VideoSize size = layer.Fitted;
        double target = frameRate;
        bool limited = false;
        if (ladderApplies)
        {
            ladder.SetBase(layer.Fitted);
            switch (options.EffectiveDegradation)
            {
                case VideoDegradationPreference.MaintainFrameRate:
                    size = ladder.Select(rate, frameRate, now);
                    limited = ladder.Lowered;
                    break;

                case VideoDegradationPreference.MaintainResolution:
                    long least = VideoSizeLadder.LeastBitrate(layer.Fitted.Pixels, frameRate);
                    if (rate < least)
                    {
                        target = Math.Clamp(frameRate * rate / least, Math.Min(5, frameRate), frameRate);
                        limited = true;
                    }

                    break;
            }
        }

        if (ladderApplies)
        {
            limitedByRate = limited;
            ladderTarget = target;
        }

        layer.Fitted = size;
        bool quarter = turn is VideoRotation.Clockwise90 or VideoRotation.Clockwise270;
        var wanted = new VideoEncoderSetting(
            map.SendFormat,
            quarter ? size.Height : size.Width,
            quarter ? size.Width : size.Height,
            frameRate,
            ModeOf(encoding),
            limits,
            maxPayload);
        if (!TryConfigure(layer, wanted))
        {
            lock (gate)
            {
                layer.Unusable = true;
            }

            layer.Encode = false;
            return;
        }

        lock (gate)
        {
            needed = layer.NeedsKeyFrame;
            anyway = layer.Forced;
        }

        if (needed)
        {
            // The queue is emptied first. It cannot be while a keyframe is in it, and then another is made only when forced.
            if (sender.DiscardQueued(layer.Index))
            {
                lock (gate)
                {
                    layer.Broken = true;
                }
            }
            else if (!anyway)
            {
                lock (gate)
                {
                    if (layer.Broken)
                    {
                        layer.Encode = false;
                        waits = true;
                        return;
                    }

                    // The queued keyframe answers the request.
                    layer.Requested = false;
                    needed = false;
                }
            }
        }

        double planned = PlannedFrameRate(measured, target);
        if (rate != layer.GivenBitrate || Math.Abs(planned - layer.GivenFrameRate) >= 1)
        {
            layer.Encoder!.SetRates(VideoEncoderRates.Divide(layer.Mode, rate, planned));
            layer.GivenBitrate = rate;
            layer.GivenFrameRate = planned;
        }

        layer.Needed = needed;
    }

    // The pictures a second the encoder is to plan for. The rate control counts the repeats, or each picture of a slow source would be
    // given several times its share.
    private double PlannedFrameRate(double measured, double target) =>
        KeepingSizesAlive(out TimeSpan repeat) ? Math.Max(Math.Min(measured, target), 1 / repeat.TotalSeconds) : Math.Min(measured, target);

    private bool TakeAtSizeRate(VideoSendLayer layer)
    {
        if (takenCapture is not { } capture || layer.FrameRate >= targetFrameRate)
        {
            layer.FrameDue = null;
            return true;
        }

        TimeSpan interval = TimeSpan.FromSeconds(1 / layer.FrameRate);
        if (layer.FrameDue is { } due && capture + (interval / 4) < due)
        {
            return false;
        }

        layer.FrameDue = (layer.FrameDue is { } planned && capture - planned < interval ? planned : capture) + interval;
        return true;
    }

    // Each size is scaled from the next larger one, so each step is made once; one that is off is made only when a smaller one needs it.
    private void ScaleSizes(in VideoFrame source)
    {
        // Insertion sort, the largest picture first; of equal ones the later encoding, which the order makes the larger.
        for (int i = 0; i < bySize.Length; i++)
        {
            int at = i;
            while (at > 0 && layers[bySize[at - 1]].Scale >= layers[i].Scale)
            {
                bySize[at] = bySize[at - 1];
                at--;
            }

            bySize[at] = i;
        }

        int last = -1;
        for (int at = 0; at < bySize.Length; at++)
        {
            if (layers[bySize[at]].Encode)
            {
                last = at;
            }
        }

        VideoFrame picture = source;
        for (int at = 0; at <= last; at++)
        {
            VideoSendLayer layer = layers[bySize[at]];
            if (layer.Unusable)
            {
                continue;
            }

            long started = time.GetTimestamp();
            layer.Picture = picture = layer.Preparer.Scale(picture, layer.Fitted);
            layer.ScaleTook = time.GetElapsedTime(started);
        }
    }

    // True when the encoder produced a frame.
    private bool EncodeSize(VideoSendLayer layer, in VideoFrame source, VideoRotation turn, uint timestamp)
    {
        if (layer.Needed)
        {
            layer.Encoder!.RequestKeyFrame();
        }

        current = layer;
        wrote = false;
        encodeStarted = time.GetTimestamp();
        VideoFrame prepared = layer.Preparer.Finish(layer.Picture, turn, timestamp, source.CaptureTime);
        VideoCodecStatus? status = null;
        try
        {
            status = layer.Encoder!.Encode(prepared, this);
        }
        catch (Exception exception)
        {
            // An encoder of the application's: the pipeline goes on, as with one that fails.
            if (!failing)
            {
                failing = true;
                VideoPipelineLog.EncodeThrew(logger, exception);
            }
        }

        TimeSpan took = layer.ScaleTook + time.GetElapsedTime(encodeStarted);
        layer.Took = took;
        processor?.NoteSize(layer.Index, took);
        layer.Picture = default;
        // SinkBackpressure is the answer of TryWrite here: the frame was not sent whole, as when the size is turned off while it is
        // sent. It has said so and broken the stream already, and the encoder has not failed.
        if (status is not (VideoCodecStatus.Success or VideoCodecStatus.SinkBackpressure))
        {
            lock (gate)
            {
                layer.Broken = true;
            }

            if (!failing)
            {
                failing = true;
                VideoPipelineLog.EncodeFailed(logger, status.GetValueOrDefault());
            }
        }
        else
        {
            failing = false;
        }

        if (wrote)
        {
            lock (gate)
            {
                layer.Statistics.FrameWidth = layer.Setting.Width;
                layer.Statistics.FrameHeight = layer.Setting.Height;
                layer.Statistics.TargetBitrate = layer.GivenBitrate;
            }
        }

        return wrote;
    }

    // Design V-S6 section 3.4: with several sizes, the largest that is on goes while encoding takes too long, and comes back.
    private void WatchProcessor(TimeSpan took, double frameRate, long now)
    {
        if (processor is null)
        {
            return;
        }

        processor.Note(took, TimeSpan.FromSeconds(1 / frameRate));
        VideoSendLayer? largest = null;
        int on = 0;
        foreach (VideoSendLayer layer in layers)
        {
            // Those that are on, whether or not this very frame was encoded in that size.
            if (!layer.On || layer.Unusable)
            {
                continue;
            }

            on++;
            if (largest is null || layer.Scale <= largest.Scale)
            {
                largest = layer;
            }
        }

        int changed = processor.Check(now, on > 1 ? largest!.Index : -1, out bool off);
        if (changed < 0)
        {
            return;
        }

        layers[changed].OffForProcessor = off;
        sender.SetSuspended(new(changed), RtpSuspendReason.Processor, off);
        if (off)
        {
            VideoPipelineLog.SizeOffProcessor(logger, changed);
        }
        else
        {
            VideoPipelineLog.SizeBackProcessor(logger, changed);
        }
    }

    // What limits each size now, and for how long it has.
    private void Limit(long now)
    {
        foreach (VideoSendLayer layer in layers)
        {
            VideoQualityLimitationReason reason;
            if (!layer.On)
            {
                reason = layer.OffForProcessor ? VideoQualityLimitationReason.Cpu
                    : layer.OffTooSmall ? VideoQualityLimitationReason.Other
                    : sender.IsSuspended(new(layer.Index)) || !sender.CurrentEncoding(layer.Index).Active ? VideoQualityLimitationReason.None
                    : VideoQualityLimitationReason.Bandwidth;
            }
            else if (!layer.Encode)
            {
                continue;
            }
            else
            {
                reason = limitedByRate ? VideoQualityLimitationReason.Bandwidth
                    : layer.Took > sourceInterval ? VideoQualityLimitationReason.Cpu
                    : layer.Fitted != layer.Scaled || layer.FrameRate < layer.AskedFrameRate ? VideoQualityLimitationReason.Other
                    : VideoQualityLimitationReason.None;
            }

            lock (gate)
            {
                if (reason != layer.Limitation)
                {
                    AddLimitationTime(layer.Statistics, layer.Limitation, time.GetElapsedTime(layer.LimitationSince, now));
                    layer.Limitation = reason;
                    layer.LimitationSince = now;
                }
            }
        }
    }

    // The encoding's own maximum and another limit both bound the one encoding.
    private static long? Lower(long? first, long? second) => first is { } a && second is { } b ? Math.Min(a, b) : first ?? second;

    private Outcome Skipped(Outcome outcome)
    {
        lock (gate)
        {
            statistics.FramesSkippedEncoder++;
        }

        metrics.SendDropped();

        return outcome;
    }

    // Configures again for a new size, format or limit, and when the packets grew too small for the units. A new
    // configuration starts with a keyframe.
    private bool TryConfigure(VideoSendLayer layer, in VideoEncoderSetting wanted)
    {
        VideoEncoderSetting setting = layer.Setting;
        if (layer.Encoder is not null && wanted.Unit >= setting.Unit && wanted with { Unit = setting.Unit } == setting)
        {
            return true;
        }

        if (wanted == layer.Refused)
        {
            return false;
        }

        // An encoder that has fewer temporal layers than were asked for gives those it has: the picture matters more.
        string? reason = null;
        VideoScalabilityMode mode = wanted.Mode;
        while (!TryEncoder(layer, wanted, mode, out reason) && mode != VideoScalabilityMode.L1T1)
        {
            mode--;
        }

        if (layer.Encoder is null)
        {
            layer.Refused = wanted;
            VideoPipelineLog.EncoderRefused(logger, wanted.Width, wanted.Height, reason ?? string.Empty);
            if (!configured)
            {
                // Not one encoder was ever made: this side cannot send the format at all.
                failed?.Invoke();
            }

            return false;
        }

        configured = true;
        layer.Mode = mode;
        layer.Setting = wanted;
        layer.GivenBitrate = 0;
        lock (gate)
        {
            layer.Statistics.ScalabilityMode = mode;
            layer.Broken = true;
            layer.Forced = true;
        }

        VideoPipelineLog.SendConfigured(logger, wanted.Format.Encoding, wanted.Width, wanted.Height, wanted.FrameRate);
        return true;
    }

    // W3C names the modes, and the sender has taken only those there are here.
    private static VideoScalabilityMode ModeOf(RtpEncodingParameters encoding) => encoding.ScalabilityMode switch
    {
        "L1T2" => VideoScalabilityMode.L1T2,
        "L1T3" => VideoScalabilityMode.L1T3,
        _ => VideoScalabilityMode.L1T1,
    };

    private bool TryEncoder(VideoSendLayer layer, in VideoEncoderSetting wanted, VideoScalabilityMode mode, out string? reason)
    {
        var configuration = new VideoEncoderConfiguration
        {
            Format = wanted.Format,
            Width = wanted.Width,
            Height = wanted.Height,
            MaxFrameRate = wanted.FrameRate,
            ScalabilityMode = mode,
            ContentHint = options.EffectiveContentHint,
            KeyFrameInterval = options.KeyFrameInterval,
            MaxEncodedUnitSize = wanted.Unit,
            PeerLimits = wanted.Limits,
        };
        reason = null;
        if (layer.Encoder is null)
        {
            codecs.TryCreateEncoder(wanted.Format, configuration, out layer.Encoder, out reason);
        }
        else
        {
            VideoCodecStatus status = layer.Encoder.Configure(configuration);
            if (status != VideoCodecStatus.Success)
            {
                reason = status.ToString();
                ReleaseEncoder(layer);
            }
        }

        return layer.Encoder is not null;
    }

    bool IEncodedVideoFrameSink.TryWrite(in EncodedVideoFrame frame)
    {
        VideoSendLayer layer = current;
        TimeSpan took = time.GetElapsedTime(encodeStarted);
        wrote = true;
        bool key = frame.IsKeyFrame;
        bool unusable;
        lock (gate)
        {
            layer.Statistics.FramesEncoded++;
            layer.Statistics.KeyFramesEncoded += key ? 1 : 0;
            layer.Statistics.TotalEncodeTime += took;

            // A delta of a broken stream refers to something the peer does not have.
            unusable = layer.Broken && !key;
        }

        metrics.FrameEncoded();
        metrics.Encode(took);
        bool whole = !unusable && TrySend(layer, frame);
        lock (gate)
        {
            if (!whole)
            {
                layer.Broken = true;
            }
            else
            {
                bool huge = frame.Data.Length >= 2.5 * layer.GivenBitrate / 8 / layer.GivenFrameRate;
                layer.Statistics.FramesSent++;
                layer.Statistics.HugeFramesSent += huge ? 1 : 0;

                // A queued keyframe answers every request that came while it was encoded.
                if (key && encodingPicture == picture)
                {
                    layer.Broken = layer.Requested = layer.Forced = false;
                }

                layer.SentRotation = headerRotation;
            }
        }

        if (whole)
        {
            metrics.FrameSent();
        }
        else
        {
            metrics.SendDropped();
            VideoPipelineLog.FrameNotSent(logger);
        }

        return whole;
    }

    void IEncodedVideoFrameSink.FrameDropped(uint rtpTimestamp)
    {
    }

    // False when any part of the frame did not get queued. Nothing after that part is sent: a later packet that did would
    // close the frame over a hole the peer cannot see, since what is suppressed takes no sequence number.
    private bool TrySend(VideoSendLayer layer, in EncodedVideoFrame frame)
    {
        int maxPayload = sender.MaxPayloadSize;
        IRtpVideoPacketizer packetizer = layer.Packetizer;

        // A server on the way needs it to leave upper layers out. Without layers it would only cost bytes.
        RtpDependencyDescriptorWriter descriptor = layer.Descriptor;
        bool describes = frame.Dependencies is { TemporalLayers: > 1 } && sender.SendsDependencyDescriptor && descriptor.TryBegin(frame);

        // The payload size leaves room for a short descriptor. The first of a keyframe is longer, in steps of the block's padding.
        int longer = describes ? (descriptor.LengthOf(first: true) - RtpDependencyDescriptor.ShortLength + 3) & ~3 : 0;
        var limits = new RtpVideoPayloadLimits { MaxPayloadLength = maxPayload, FirstPacketReduction = longer, SinglePacketReduction = longer };
        if (maxPayload <= 0 || packetizer.Begin(frame, limits) != VideoCodecStatus.Success)
        {
            return false;
        }

        if (payload.Length < maxPayload)
        {
            payload = new byte[maxPayload];
        }

        bool key = frame.IsKeyFrame;
        RtpPlayoutDelay? delay = key ? options.PlayoutDelay : null;
        bool orientation = writeRotation && (key || headerRotation != layer.SentRotation || headerRotation != VideoRotation.None);
        bool first = true;
        Span<byte> described = stackalloc byte[RtpDependencyDescriptorWriter.MaxLength];
        while (packetizer.TryNext(payload, out int length, out bool marker))
        {
            int descriptorLength = describes ? descriptor.Write(first, marker, described) : 0;
            first = false;
            var packet = new RtpOutgoingPayload
            {
                Payload = payload.AsMemory(0, length),
                Timestamp = frameTimestamp,
                Marker = marker,
                IsKeyFrame = key,
                Priority = RtpPacketPriority.Video,
                Extensions = new RtpExtensionValues
                {
                    PlayoutDelay = delay,
                    VideoOrientation = marker && orientation ? new RtpVideoOrientation((int)headerRotation) : null,
                    DependencyDescriptor = new RtpExtensionBytes(described[..descriptorLength]),
                },
            };
            try
            {
                lock (sending)
                {
                    if (closed || sender.Send(layer.Index, packet) != RtpSendResult.Queued)
                    {
                        return false;
                    }
                }
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                // The negotiation changed, or the sender was removed, between the checks and here.
                return false;
            }
        }

        return true;
    }

    private static void AddLimitationTime(VideoSendEncodingStatistics into, VideoQualityLimitationReason reason, TimeSpan duration)
    {
        switch (reason)
        {
            case VideoQualityLimitationReason.Bandwidth:
                into.QualityLimitationBandwidthDuration += duration;
                break;
            case VideoQualityLimitationReason.Cpu:
                into.QualityLimitationCpuDuration += duration;
                break;
            case VideoQualityLimitationReason.Other:
                into.QualityLimitationOtherDuration += duration;
                break;
            default:
                into.QualityLimitationNoneDuration += duration;
                break;
        }
    }
}
