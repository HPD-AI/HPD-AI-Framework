#nullable enable

using System.Diagnostics.Metrics;
using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>A meter of one test's own, so that other tests' measurements stay out of it.</summary>
internal sealed class OwnMeters : IMeterFactory
{
    private readonly List<Meter> meters = [];
    private readonly MeterListener listener = new();
    private readonly List<(string Name, double Value, string Tags)> measurements = [];

    public OwnMeters()
    {
        listener.InstrumentPublished = (instrument, listening) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, this))
            {
                listening.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        listener.Start();
    }

    public Meter Create(MeterOptions options)
    {
        lock (meters)
        {
            if (meters.Count == 0)
            {
                meters.Add(new Meter(options.Name, options.Version, options.Tags, this));
            }

            return meters[0];
        }
    }

    public double Sum(string name, string tags)
    {
        lock (measurements)
        {
            return measurements.Where(m => m.Name == name && m.Tags == tags).Sum(static m => m.Value);
        }
    }

    public int Count(string name)
    {
        lock (measurements)
        {
            return measurements.Count(m => m.Name == name);
        }
    }

    public void Dispose()
    {
        listener.Dispose();
        foreach (Meter meter in meters)
        {
            meter.Dispose();
        }
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        lock (measurements)
        {
            measurements.Add((instrument.Name, value, string.Join(",", tags.ToArray().Select(static tag => $"{tag.Key}={tag.Value}"))));
        }
    }
}

/// <summary>One pipeline sending to another, stepped, over real transports on fake time.</summary>
public sealed class DuplexTests
{
    private static OwnedVideoFrame Picture(RecyclingVideoFramePool pool, byte level)
    {
        OwnedVideoFrame frame = pool.Rent(new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 320, Height = 180 });
        frame.Frame.Y.Data.Span.Fill(level);
        return frame;
    }

    private static void Write(VideoPipeline pipeline, RecyclingVideoFramePool pool, int number)
    {
        OwnedVideoFrame frame = Picture(pool, (byte)number);
        Assert.True(pipeline.OutboundVideo!.TryWrite(frame));
    }

    [Fact]
    public async Task ALossIsAnsweredWithAKeyFrame_AndNothingIsDecodedWrongly()
    {
        using var meters = new OwnMeters();
        using var pool = new RecyclingVideoFramePool();
        SendTestCodecs[] encoders = [new(), new()];
        FakeDecoder[] decoders = [new(), new()];
        CheckingDecoder[] checks = [new(VideoEncoding.Vp8, encoders[1].Frames), new(VideoEncoding.Vp8, encoders[0].Frames)];
        foreach (SendTestCodecs codecs in encoders)
        {
            codecs.Size = static key => key ? 6000 : 2500;
        }

        Exception? wrong = null;
        for (int i = 0; i < 2; i++)
        {
            CheckingDecoder check = checks[i];
            decoders[i].OnDecode = (data, key, width) =>
            {
                try
                {
                    check.Decode(data.ToArray(), key, width);
                }
                catch (Exception exception)
                {
                    wrong ??= exception;
                }

                return VideoCodecStatus.Success;
            };
        }

        var time = TimeProvider.System;
        RecordingSink[] sinks = [new(time) { Records = false }, new(time) { Records = false }];

        // Without NACK a loss can only be answered by a keyframe.
        await using var kit = new DuplexKit(i => new DuplexCodecs(encoders[i], decoders[i]), sinks, nack: false, meters);
        var random = new Random(7);
        int number = 0;
        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
            {
                Write(kit.Ends[0].Pipeline, pool, number);
                Write(kit.Ends[1].Pipeline, pool, number++);
                kit.Run(34);
            }
        }

        // The transports' first allocation is made.
        kit.Run(50);
        Frames(30);
        Assert.Equal(30, sinks[1].Count);
        Assert.Equal(1, encoders[0].Inputs.Count(static input => input.KeyFrame));

        // One side loses packets for a while; the other direction loses nothing.
        kit.Lose = from => from == 0 && random.Next(10) == 0;
        Frames(90);
        kit.Lose = null;
        Frames(90);

        Assert.Null(wrong);
        Assert.True(kit.Lost > 5, $"{kit.Lost} packets were lost.");
        VideoPipelineStatistics sending = kit.Ends[0].Pipeline.Statistics;
        VideoPipelineStatistics receiving = kit.Ends[1].Pipeline.Statistics;
        Assert.True(kit.Ends[1].Receiver.Statistics.PictureLossIndicationsSent > 0);
        Assert.True(kit.Ends[0].Pipeline.Send!.KeyFrameRequestsReceived > 0);
        Assert.InRange(sending.Send!.Encodings[0].KeyFramesEncoded, 2, 30);
        Assert.Equal(210, sending.Send.FramesCaptured);
        Assert.Equal(sending.Send.Encodings[0].FramesEncoded, sending.Send.Encodings[0].FramesSent);

        // The picture is back and stays: the last frame sent is the last decoded.
        Assert.Equal(encoders[0].Inputs[^1].Id, checks[1].LastId);
        Assert.InRange(receiving.Receive!.FramesDecoded, 100, 209);
        Assert.Equal(1, encoders[1].Inputs.Count(static input => input.KeyFrame));
        Assert.Equal(210, sinks[0].Count);
        Assert.Equal((320, 180), (sending.Send.Encodings[0].FrameWidth, sending.Send.Encodings[0].FrameHeight));

        // Both directions count into the same instruments.
        const string Frame = "hpd.video.frames";
        long encoded = sending.Send.Encodings[0].FramesEncoded + receiving.Send!.Encodings[0].FramesEncoded;
        Assert.Equal(420, meters.Sum(Frame, "hpd.video.direction=send,hpd.video.outcome=captured"));
        Assert.Equal(encoded, meters.Sum(Frame, "hpd.video.direction=send,hpd.video.outcome=encoded"));
        Assert.Equal(encoded, meters.Sum(Frame, "hpd.video.direction=send,hpd.video.outcome=sent"));
        Assert.Equal(0, meters.Sum(Frame, "hpd.video.direction=send,hpd.video.outcome=dropped"));
        Assert.Equal(encoded, meters.Count("hpd.video.encode.duration"));
        Assert.Equal(
            kit.Ends[0].Pipeline.Send!.KeyFrameRequestsReceived,
            meters.Sum("hpd.video.keyframe.requests", "hpd.video.direction=send,hpd.video.keyframe.reason=picture_loss"));
    }

    [Fact]
    public async Task DroppedAndUnsentFramesAreCounted()
    {
        using var meters = new OwnMeters();
        using var pool = new RecyclingVideoFramePool();
        SendTestCodecs[] encoders = [new(), new()];
        RecordingSink[] sinks = [new(TimeProvider.System), new(TimeProvider.System)];
        await using var kit = new DuplexKit(i => new DuplexCodecs(encoders[i], new FakeDecoder()), sinks, meters: meters);
        VideoPipeline pipeline = kit.Ends[0].Pipeline;
        kit.Run(50);

        // Replaced before the encoder could take it; then one the encoder drops.
        Write(pipeline, pool, 1);
        kit.Time.Advance(TimeSpan.FromMilliseconds(1));
        Write(pipeline, pool, 2);
        kit.Run(100);
        encoders[0].Drops = static () => true;
        Write(pipeline, pool, 3);
        kit.Run(34);

        VideoSendStatistics statistics = pipeline.Statistics.Send!;
        Assert.Equal(1, statistics.FramesSkippedReplaced);
        Assert.True(statistics.FramesSkippedEncoder >= 1);
        Assert.Equal(
            statistics.FramesSkippedReplaced + statistics.FramesSkippedEncoder,
            meters.Sum("hpd.video.frames", "hpd.video.direction=send,hpd.video.outcome=dropped"));
    }

    [Fact]
    public async Task UpdateReachesBothDirections()
    {
        using var pool = new RecyclingVideoFramePool();
        SendTestCodecs[] encoders = [new(), new()];
        RecordingSink[] sinks = [new(TimeProvider.System), new(TimeProvider.System)];
        await using var kit = new DuplexKit(i => new DuplexCodecs(encoders[i], new FakeDecoder()), sinks);
        VideoPipeline pipeline = kit.Ends[0].Pipeline;
        kit.Run(50);
        int number = 0;
        void Frames()
        {
            for (int i = 0; i < 10; i++)
            {
                Write(pipeline, pool, number);
                Write(kit.Ends[1].Pipeline, pool, number++);
                kit.Run(34);
            }
        }

        Frames();
        Assert.Equal((10, 10), (sinks[0].Count, sinks[1].Count));

        RtpVideoMediaMap inactive = Maps.Create([Maps.Vp8()], HPD.Media.Sdp.SdpMediaDirection.Inactive, kit.Ends[0].Map);
        pipeline.Update(inactive);
        Assert.Same(inactive, pipeline.MediaMap);
        Frames();

        // It neither sends nor takes what still arrives.
        Assert.Equal((10, 10), (sinks[0].Count, sinks[1].Count));

        pipeline.Update(kit.Ends[0].Map);
        Frames();
        Assert.True(sinks[0].Count > 10 && sinks[1].Count > 10, $"{sinks[0].Count} and {sinks[1].Count}.");
    }

    [Fact]
    public async Task DisposingTheOutboundSinkEndsSendingOnly()
    {
        using var pool = new RecyclingVideoFramePool();
        SendTestCodecs[] encoders = [new(), new()];
        RecordingSink[] sinks = [new(TimeProvider.System), new(TimeProvider.System)];
        await using var kit = new DuplexKit(i => new DuplexCodecs(encoders[i], new FakeDecoder()), sinks);
        VideoPipeline pipeline = kit.Ends[0].Pipeline;
        kit.Run(50);
        Write(pipeline, pool, 1);
        kit.Run(34);

        // Audio enforces a minimum that takes the whole rate, so the video, which enforces none, gets nothing.
        DuplexEnd end = kit.Ends[0];
        RtpSender audio = end.Transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio });
        var opus = new RtpCodecParameters { PayloadType = 111, MimeType = "audio/opus", ClockRate = 48000, Channels = 2 };
        RtpTransportParameters applied = end.Map.CreateTransportParameters(end.Sender, end.Receiver);
        end.Transport.Apply(applied with { Senders = [.. applied.Senders, new RtpSenderParameters { Sender = audio, Codec = opus }] });
        audio.SetAllocationParameters(new RtpAllocationParameters { MinBitrate = 20_000_000, EnforceMinimum = true, MaxBitrate = 20_000_000 });
        kit.Run(200);
        Assert.True(pipeline.IsSendPaused);
        OwnedVideoFrame waiting = Picture(pool, 2);
        Assert.True(pipeline.OutboundVideo!.TryWrite(waiting));

        await pipeline.OutboundVideo.DisposeAsync();
        await pipeline.OutboundVideo.DisposeAsync();

        Assert.Equal(1, encoders[0].Disposed);
        Assert.Throws<ObjectDisposedException>(() => _ = waiting.Lease.Memory);
        Assert.False(pipeline.IsSendPaused);
        OwnedVideoFrame refused = Picture(pool, 3);
        Assert.False(pipeline.OutboundVideo.TryWrite(refused));
        refused.Dispose();
        uint packets = kit.Ends[0].Sender.GetStatistics(0).PacketCount;
        for (int i = 0; i < 5; i++)
        {
            Write(kit.Ends[1].Pipeline, pool, i);
            kit.Run(34);
        }

        Assert.Equal(packets, kit.Ends[0].Sender.GetStatistics(0).PacketCount);
        Assert.Equal(5, sinks[0].Count);
        Assert.Equal(1, pipeline.Statistics.Send!.Encodings[0].FramesEncoded);
        pipeline.Update(kit.Ends[0].Map);
        pipeline.RequestKeyFrame();
    }

    [Fact]
    public async Task DisposingFromTheEncodersCallSendsNothingMore()
    {
        using var pool = new RecyclingVideoFramePool();
        SendTestCodecs[] encoders = [new(), new()];
        RecordingSink[] sinks = [new(TimeProvider.System), new(TimeProvider.System)];
        await using var kit = new DuplexKit(i => new DuplexCodecs(encoders[i], new FakeDecoder()), sinks);
        VideoPipeline pipeline = kit.Ends[0].Pipeline;
        kit.Run(50);
        bool returnedAtOnce = false;
        int disposedInside = -1;
        encoders[0].BeforeEncode = () =>
        {
            returnedAtOnce = pipeline.DisposeAsync().IsCompletedSuccessfully;
            disposedInside = encoders[0].Disposed;
        };

        Write(pipeline, pool, 1);
        kit.Run(100);

        Assert.True(returnedAtOnce);
        Assert.Equal(0, disposedInside);
        Assert.Equal(1, encoders[0].Disposed);
        Assert.Equal(0u, kit.Ends[0].Sender.GetStatistics(0).PacketCount);
        await pipeline.DisposeAsync();
    }
}
