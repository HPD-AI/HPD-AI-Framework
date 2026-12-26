#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline;

// Size, rate, the encoder and the packets (design sections 6.3 to 6.6). Only the stepping thread is here.
internal sealed partial class VideoSendHalf : IEncodedVideoFrameSink
{
    private readonly VideoSizeLadder ladder;
    private readonly VideoFramePreparer preparer = new();
    private readonly long[] layerBitrates = new long[1];
    private IRtpVideoPacketizer packetizer;
    private IVideoEncoder? encoder;
    private EncoderSetting setting;
    private EncoderSetting? refused;
    private byte[] payload = [];
    private double targetFrameRate = 30;
    private long givenBitrate;
    private double givenFrameRate;
    private long? askedMaximum;
    private bool failing;
    private bool tooSmall;
    private VideoRotation sentRotation;

    // Of the frame being encoded.
    private VideoRotation headerRotation;
    private bool writeRotation;
    private bool wrote;
    private long encodeStarted;
    private uint frameTimestamp;
    private TimeSpan? encodeTime;

    private readonly VideoSendStatistics statistics = new();
    private VideoQualityLimitationReason limitation;
    private long limitationSince;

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
        refused = null;
        if (changed)
        {
            packetizer = packetizers(next.SendFormat);
            lock (gate)
            {
                broken = true;
            }

            // Last, so that an encoder that throws as it goes leaves the new map in force.
            ReleaseEncoder();
        }
    }

    private bool configured;

    private void ReleaseEncoder()
    {
        if (encoder is { } last)
        {
            encoder = null;
            ValueTask disposal = last.DisposeAsync();
            if (!disposal.IsCompletedSuccessfully)
            {
                disposal.AsTask().GetAwaiter().GetResult();
            }
        }
    }

    private void AskAllocation(long? maximum) => sender.SetAllocationParameters(new RtpAllocationParameters
    {
        MinBitrate = VideoSendRate.MinBitrate,
        EnforceMinimum = false,
        Elastic = true,
        MaxBitrate = maximum,
    });

    private Outcome Encode(in VideoFrame source, bool first, long rtp, RtpSenderAllocation allocation, long now)
    {
        RtpEncodingParameters encoding = sender.CurrentEncoding(0);
        RtpPeerVideoRequest peer = sender.PeerRequest;
        VideoEncoderLimits limits = map.PeerLimits;
        double asked = Math.Min(options.MaxFrameRate, Math.Min(encoding.MaxFramerate ?? double.MaxValue, peer.MaxFramerate ?? double.MaxValue));
        double frameRate = Math.Min(asked, limits.MaxFrameRate ?? double.MaxValue);
        if (!VideoSizeLadder.TryFit(
                source.Format.Width,
                source.Format.Height,
                (encoding.ScaleResolutionDownBy ?? 1) * (peer.ScaleResolutionDownBy ?? 1),
                map.SendFormat,
                limits,
                frameRate,
                out VideoSize scaled,
                out VideoSize fitted))
        {
            if (!tooSmall)
            {
                tooSmall = true;
                VideoPipelineLog.SourceTooSmall(logger, source.Format.Width, source.Format.Height);
            }

            return Skipped(Outcome.Unusable);
        }

        ladder.SetBase(fitted);
        long maximum = VideoSendRate.DefaultMaximum(fitted.Pixels);
        if (maximum != askedMaximum)
        {
            askedMaximum = maximum;
            AskAllocation(maximum);
        }

        int maxPayload = sender.MaxPayloadSize;
        if (maxPayload <= 0)
        {
            return Skipped(Outcome.Unusable);
        }

        double measured = takenInterval is { Ticks: > 0 } interval ? 1 / interval.TotalSeconds : frameRate;
        measured = Math.Clamp(measured, Math.Min(1, frameRate), frameRate);
        long rate = VideoSendRate.Encoder(
            allocation.Bitrate,
            sender.PacketOverheadBytes,
            maxPayload,
            measured,
            sender.RetransmittedBitrate(0),
            encoder?.Info.MinBitrate ?? 0,
            encoder?.Info.MaxBitrate ?? long.MaxValue,
            Lower(encoding.MaxBitrate, sender.MaxTotalBitrate),
            limits.MaxBitrate);

        VideoSize size = fitted;
        double target = frameRate;
        bool limited = false;
        switch (options.EffectiveDegradation)
        {
            case VideoDegradationPreference.MaintainFrameRate:
                size = ladder.Select(rate, frameRate, now);
                limited = ladder.Lowered;
                break;

            case VideoDegradationPreference.MaintainResolution:
                long least = VideoSizeLadder.LeastBitrate(fitted.Pixels, frameRate);
                if (rate < least)
                {
                    target = Math.Clamp(frameRate * rate / least, Math.Min(5, frameRate), frameRate);
                    limited = true;
                }

                break;
        }

        targetFrameRate = target;

        VideoRotation rotation = source.Rotation;
        bool sendRotation = sender.SendsVideoOrientation;
        VideoRotation turn = sendRotation ? VideoRotation.None : rotation;
        bool quarter = turn is VideoRotation.Clockwise90 or VideoRotation.Clockwise270;
        var wanted = new EncoderSetting(
            map.SendFormat,
            quarter ? size.Height : size.Width,
            quarter ? size.Width : size.Height,
            frameRate,
            limits,
            maxPayload);
        if (!TryConfigure(wanted))
        {
            return Skipped(Outcome.Unusable);
        }

        bool needed;
        bool anyway;
        lock (gate)
        {
            needed = broken || requested || forced;
            anyway = forced;
        }

        if (needed)
        {
            // The queue is emptied first. It cannot be while a keyframe is in it, and then another is made only when forced.
            if (sender.DiscardQueued(0))
            {
                lock (gate)
                {
                    broken = true;
                }
            }
            else if (!anyway)
            {
                lock (gate)
                {
                    if (broken)
                    {
                        holdUntil = now + Ticks(QueuedKeyFramePoll);
                        return Outcome.Deferred;
                    }

                    // The queued keyframe answers the request.
                    requested = false;
                    needed = false;
                }
            }
        }

        uint timestamp;
        lock (gate)
        {
            timestamp = first || !clock.HasSent ? clock.Assign(rtp) : clock.AssignRepeat();
        }

        double planned = Math.Min(measured, target);
        if (rate != givenBitrate || Math.Abs(planned - givenFrameRate) >= 1)
        {
            layerBitrates[0] = rate;
            encoder!.SetRates(new VideoEncoderRates(layerBitrates, planned));
            givenBitrate = rate;
            givenFrameRate = planned;
        }

        if (needed)
        {
            encoder!.RequestKeyFrame();
        }

        headerRotation = rotation;
        writeRotation = sendRotation;
        frameTimestamp = timestamp;
        wrote = false;
        VideoFrame prepared = preparer.Prepare(source, size, turn, timestamp);
        encodeStarted = time.GetTimestamp();
        VideoCodecStatus? status = null;
        try
        {
            status = encoder!.Encode(prepared, this);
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

        attemptedAt = now;
        repeatAt = now + Ticks(first || needed || !wrote ? FirstRepeatAfter : NextRepeatAfter);

        if (status != VideoCodecStatus.Success)
        {
            lock (gate)
            {
                broken = true;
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

        if (!wrote)
        {
            return Skipped(Outcome.Encoded);
        }

        VideoQualityLimitationReason reason = limited ? VideoQualityLimitationReason.Bandwidth
            : encodeTime > sourceInterval ? VideoQualityLimitationReason.Cpu
            : fitted != scaled || frameRate < asked ? VideoQualityLimitationReason.Other
            : VideoQualityLimitationReason.None;
        lock (gate)
        {
            statistics.FrameWidth = wanted.Width;
            statistics.FrameHeight = wanted.Height;
            statistics.TargetBitrate = rate;
            if (reason != limitation)
            {
                AddLimitationTime(statistics, limitation, time.GetElapsedTime(limitationSince, now));
                limitation = reason;
                limitationSince = now;
            }
        }

        return Outcome.Encoded;
    }

    // The encoding's own maximum and the limit on the sender's encodings together both bound the one encoding.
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
    private bool TryConfigure(in EncoderSetting wanted)
    {
        if (encoder is not null && wanted.Unit >= setting.Unit && wanted with { Unit = setting.Unit } == setting)
        {
            return true;
        }

        if (wanted == refused)
        {
            return false;
        }

        var configuration = new VideoEncoderConfiguration
        {
            Format = wanted.Format,
            Width = wanted.Width,
            Height = wanted.Height,
            MaxFrameRate = wanted.FrameRate,
            ContentHint = options.EffectiveContentHint,
            KeyFrameInterval = options.KeyFrameInterval,
            MaxEncodedUnitSize = wanted.Unit,
            PeerLimits = wanted.Limits,
        };
        string? reason = null;
        if (encoder is null)
        {
            codecs.TryCreateEncoder(wanted.Format, configuration, out encoder, out reason);
        }
        else
        {
            VideoCodecStatus status = encoder.Configure(configuration);
            if (status != VideoCodecStatus.Success)
            {
                reason = status.ToString();
                ReleaseEncoder();
            }
        }

        if (encoder is null)
        {
            refused = wanted;
            VideoPipelineLog.EncoderRefused(logger, wanted.Width, wanted.Height, reason ?? string.Empty);
            if (!configured)
            {
                // Not one encoder was ever made: this side cannot send the format at all.
                failed?.Invoke();
            }

            return false;
        }

        configured = true;
        setting = wanted;
        givenBitrate = 0;
        lock (gate)
        {
            broken = true;
            forced = true;
        }

        VideoPipelineLog.SendConfigured(logger, wanted.Format.Encoding, wanted.Width, wanted.Height, wanted.FrameRate);
        return true;
    }

    bool IEncodedVideoFrameSink.TryWrite(in EncodedVideoFrame frame)
    {
        TimeSpan took = time.GetElapsedTime(encodeStarted);
        encodeTime = Smooth(encodeTime, took);
        wrote = true;
        bool key = frame.IsKeyFrame;
        bool unusable;
        long targetBitrate;
        lock (gate)
        {
            statistics.FramesEncoded++;
            statistics.KeyFramesEncoded += key ? 1 : 0;
            statistics.TotalEncodeTime += took;

            // A delta of a broken stream refers to something the peer does not have.
            unusable = broken && !key;
            targetBitrate = givenBitrate;
        }

        metrics.FrameEncoded();
        metrics.Encode(took);
        bool whole = !unusable && TrySend(frame);
        lock (gate)
        {
            if (!whole)
            {
                broken = true;
            }
            else
            {
                bool huge = frame.Data.Length >= 2.5 * targetBitrate / 8 / givenFrameRate;
                statistics.FramesSent++;
                statistics.HugeFramesSent += huge ? 1 : 0;

                // A queued keyframe answers every request that came while it was encoded.
                if (key)
                {
                    broken = requested = forced = false;
                }

                sentRotation = headerRotation;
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
    private bool TrySend(in EncodedVideoFrame frame)
    {
        int maxPayload = sender.MaxPayloadSize;
        if (maxPayload <= 0 ||
            packetizer.Begin(frame, new RtpVideoPayloadLimits { MaxPayloadLength = maxPayload }) != VideoCodecStatus.Success)
        {
            return false;
        }

        if (payload.Length < maxPayload)
        {
            payload = new byte[maxPayload];
        }

        bool key = frame.IsKeyFrame;
        RtpPlayoutDelay? delay = key ? options.PlayoutDelay : null;
        bool orientation = writeRotation && (key || headerRotation != sentRotation || headerRotation != VideoRotation.None);
        while (packetizer.TryNext(payload, out int length, out bool marker))
        {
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
                },
            };
            try
            {
                lock (sending)
                {
                    if (closed || sender.Send(0, packet) != RtpSendResult.Queued)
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

    private static void AddLimitationTime(VideoSendStatistics into, VideoQualityLimitationReason reason, TimeSpan duration)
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

    private readonly record struct EncoderSetting(
        EncodedVideoFormat Format,
        int Width,
        int Height,
        double FrameRate,
        VideoEncoderLimits Limits,
        int Unit);
}
