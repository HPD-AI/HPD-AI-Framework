#nullable enable

using System.Diagnostics.Metrics;
using HPD.Media.Rtp.Video;
using HPD.Media.Sdp;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>The receive half behind a real transport, on fake time: what it asks for, when, and what it delivers.</summary>
public sealed class PipelineTests
{
    private static long Requests(PipelineKit kit, VideoKeyFrameRequestReason reason) =>
        kit.Pipeline.Statistics.Receive!.GetKeyFrameRequests(reason);

    private static void OnKeyFrames(PipelineKit kit, VideoCodecStatus status) =>
        kit.Decoder.OnDecode = (_, key, _) => key ? status : VideoCodecStatus.Success;

    // Design section 5.5, a row at a time.

    [Fact]
    public void AStreamThatStartsWithADeltaFrameIsAskedForAKeyFrameAtOnce()
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: 40);
        var peer = new Vp8Peer(kit) { KeyFrameAt = null, Answers = false };
        peer.RunUntil(25);

        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.StreamStart));
        Assert.InRange(peer.Requests[0], 20, 21);
        Assert.Equal(1, kit.Logs.Count(7204));
    }

    [Theory]
    [InlineData(0, 300)]
    [InlineData(10, 100)]
    [InlineData(100, 300)]
    [InlineData(200, 600)]
    [InlineData(800, 1000)]
    public void AMissingPacketIsWaitedForThreeRoundTripsWithinItsBounds(int roundTrip, int wait)
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: roundTrip);
        var peer = new Vp8Peer(kit) { Answers = false, Lost = sequence => sequence == 1003 };
        peer.RunUntil(1500);

        // Frame 4 is the first behind the hole: the wait starts when its packet arrives.
        double blocked = (4 * Vp8Peer.Interval) + peer.Delay;
        Assert.InRange(peer.Requests[0], blocked + wait - 0.01, blocked + wait + 2);
        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.MissingPackets) is > 0 ? 1 : 0);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(450)]
    public void AMissingPacketThatComesEndsTheWait(int after)
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: 100);
        var peer = new Vp8Peer(kit) { Answers = false, Lost = sequence => sequence == 1003 };
        double blocked = (4 * Vp8Peer.Interval) + peer.Delay;
        peer.RunUntil(blocked + after);
        long asked = kit.PictureLossIndications;

        // The repair: PictureID 4, the frame of sequence number 1003.
        kit.Deliver(kit.Now, 1003, 90_000 + (3 * 3000), true, Vp8Peer.Payload(4, true, TestCodec.Vp8(4, [], false, 40)));
        peer.RunUntil(3000);

        // A request that left before the repair is the last: the repair is all that was wanted.
        Assert.Equal(asked, kit.PictureLossIndications);
        Assert.Equal(after < 300 ? 0 : 1, asked);
        Assert.InRange(kit.Sink.Count, peer.Sent - 2, peer.Sent);
    }

    [Fact]
    public void AMissingPictureIdIsAskedForAtOnce()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit) { Answers = false };
        peer.RunUntil(100);
        peer.PictureId += 1;
        peer.RunUntil(160);

        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.MissingReference));
    }

    [Fact]
    public void AParameterSetNeverSeenIsAskedForAtOnce()
    {
        using PipelineKit kit = PipelineKit.Create([Maps.H264(1)]);
        kit.Deliver(10, 1, 3000, true, Feed.Stap(TestCodec.Sps(0), TestCodec.Pps(0), Feed.Idr()), payloadType: Maps.H264PayloadType);
        kit.RunUntil(100);
        Assert.Equal(0, kit.PictureLossIndications);
        kit.Deliver(110, 2, 6000, true, Feed.Idr(ppsId: 3), payloadType: Maps.H264PayloadType);

        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.UnknownParameterSet));
    }

    [Fact]
    public void MediaAfterAMarkerUnderItsTimestampIsAskedForAtOnce()
    {
        using PipelineKit kit = PipelineKit.Create([Maps.H264(1)]);
        kit.Deliver(10, 1, 3000, true, Feed.Stap(TestCodec.Sps(0), TestCodec.Pps(0), Feed.Idr()), payloadType: Maps.H264PayloadType);
        kit.Deliver(40, 2, 6000, true, Feed.P(), payloadType: Maps.H264PayloadType);
        kit.Deliver(50, 3, 6000, true, Feed.P(), payloadType: Maps.H264PayloadType);

        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.BrokenFrame));
    }

    [Theory]
    [InlineData(VideoCodecStatus.InvalidInput)]
    [InlineData(VideoCodecStatus.NeedsKeyFrame)]
    [InlineData(null)]
    public void ADecoderThatFailsIsAskedAKeyFrameFor(VideoCodecStatus? status)
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit) { Answers = false };
        peer.RunUntil(100);
        int delivered = kit.Sink.Count;
        kit.Decoder.OnDecode = (_, _, _) => status ?? throw new InvalidOperationException("secret");
        peer.RunUntil(160);

        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.DecodeFailure));
        Assert.Equal(delivered, kit.Sink.Count);
        Assert.Equal(status is null ? 1 : 0, kit.Logs.Count(7210));
        Assert.DoesNotContain(kit.Logs.Entries, static entry => entry.Message.Contains("secret"));
    }

    [Fact]
    public void TheApplicationsRequestStandsUntilAKeyFrameIsDecoded()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit) { RequestLost = static count => count <= 2 };
        peer.RunUntil(500);
        kit.Pipeline.RequestKeyFrame();
        peer.RunUntil(3000);

        // Two are lost, the third is answered; nothing is asked for after the keyframe.
        Assert.Equal(3, Requests(kit, VideoKeyFrameRequestReason.Application));
        Assert.InRange(peer.Requests[1] - peer.Requests[0], 199, 202);
        Assert.Equal(1, kit.Logs.Count(7204));
        Assert.Equal(1, kit.Logs.Count(7205));
        Assert.Equal(2, kit.Pipeline.Statistics.Receive!.KeyFramesDecoded);
    }

    [Fact]
    public void MediaThatNeverMakesAFrameIsAskedForAfterThreeSeconds()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit) { Answers = false };
        peer.RunUntil(130);

        // A frame that never ends: no marker, no other timestamp.
        long sequence = peer.NextSequence;
        for (double at = 150; at < 5000; at += 50)
        {
            kit.Deliver(at, sequence, peer.Timestamp, false, Vp8Peer.Payload(peer.PictureId, sequence == peer.NextSequence, new byte[20]));
            sequence++;
        }

        kit.RunUntil(5000);
        Assert.True(Requests(kit, VideoKeyFrameRequestReason.Stalled) > 0);

    }

    [Theory]
    [InlineData(0, 200)]
    [InlineData(500, 500)]
    public void TheRequestIsRepeatedEveryRoundTripButNoOftenerThanEveryFifthOfASecond(int roundTrip, int interval)
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: roundTrip);
        var peer = new Vp8Peer(kit) { KeyFrameAt = null, Answers = false };
        peer.RunUntil(3000);

        double[] gaps = [.. peer.Requests.Zip(peer.Requests.Skip(1), static (a, b) => b - a)];
        Assert.True(gaps.Length >= (3000 / interval) - 2);
        Assert.All(gaps, gap => Assert.InRange(gap, interval - 1, interval + 2));
    }

    [Fact]
    public void NothingIsAskedWhileAKeyFrameIsArrivingForUpToThreeSeconds()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit) { KeyFrameAt = null, Answers = false };
        peer.RunUntil(100);
        long sequence = peer.NextSequence;
        byte[] body = TestCodec.Vp8(9, [], true, 80);
        var asked = new List<double>();
        long seen = kit.PictureLossIndications;
        for (int i = 0; i < 50; i++)
        {
            double at = 130 + (i * 100);
            kit.Deliver(at, sequence + i, peer.Timestamp, false, Vp8Peer.Payload(peer.PictureId, i == 0, i == 0 ? body : new byte[20]));
            if (kit.PictureLossIndications != seen)
            {
                seen = kit.PictureLossIndications;
                asked.Add(kit.Now);
            }
        }

        Assert.NotEmpty(asked);
        Assert.InRange(asked[0], 3100, 3300);
    }

    [Fact]
    public void ASilentPeerIsNotAskedAndIsAskedAgainWhenItReturns()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit) { KeyFrameAt = null, Answers = false };
        peer.RunUntil(1000);
        peer.RunUntil(30_000, sending: false);
        Assert.InRange(peer.Requests[^1], 5000, 6100);
        long asked = kit.PictureLossIndications;

        peer.Answers = true;
        peer.RunUntil(31_000);

        Assert.True(kit.PictureLossIndications > asked);
        Assert.True(kit.Pipeline.Statistics.Receive!.KeyFramesDecoded > 0);
        Assert.Equal(1, kit.Logs.Count(7205));
    }

    [Fact]
    public void KeyFramesThatCannotBeDecodedAreAskedForLessAndLessOften()
    {
        using PipelineKit kit = PipelineKit.Create();
        OnKeyFrames(kit, VideoCodecStatus.InvalidInput);
        var peer = new Vp8Peer(kit);
        peer.RunUntil(120_000);

        // Steady state: at most one request every ten seconds.
        double[] late = [.. peer.Requests.Where(static at => at > 40_000)];
        Assert.InRange(late.Length, 6, 8);
        Assert.All(late.Zip(late.Skip(1), static (a, b) => b - a), static gap => Assert.True(gap >= 10_000, $"{gap}"));

        // A decodable one ends it, and the interval starts over.
        kit.Decoder.OnDecode = null;
        peer.RunUntil(135_000);
        Assert.True(kit.Pipeline.Statistics.Receive!.KeyFramesDecoded > 0);
    }

    [Fact]
    public void AStreamBeyondTheDecodersLimitsIsNotAskedFor()
    {
        using PipelineKit kit = PipelineKit.Create();
        OnKeyFrames(kit, VideoCodecStatus.UnsupportedFormat);
        var peer = new Vp8Peer(kit);
        peer.RunUntil(30_000);

        Assert.Empty(peer.Requests);
        Assert.Equal(1, kit.Logs.Count(7207));
        Assert.Equal(1, kit.Decoder.Calls);
    }

    [Fact]
    public void APeerWithoutPictureLossIndicationIsNeverAskedAndThatIsSaidOnce()
    {
        using PipelineKit kit = PipelineKit.Create([Maps.Vp8(pli: false)]);
        var peer = new Vp8Peer(kit) { KeyFrameAt = null };
        peer.RunUntil(10_000);
        kit.Pipeline.RequestKeyFrame();
        peer.RunUntil(12_000);

        Assert.Empty(peer.Requests);
        Assert.Equal(1, kit.Logs.Count(7206));
        Assert.Equal(0, kit.Pipeline.Statistics.Receive!.KeyFrameRequests);
    }

    [Fact]
    public void AFormatWithoutADecoderIsSaidOnceAndNotAskedFor()
    {
        using PipelineKit kit = PipelineKit.Create(configure: static kit => kit.Codecs.Refuses = true);
        var peer = new Vp8Peer(kit);
        peer.RunUntil(3000);

        Assert.Equal(1, kit.Codecs.Created);
        Assert.Equal(1, kit.Logs.Count(7209));
        Assert.Empty(peer.Requests);
        Assert.Equal(0, kit.Sink.Count);
    }

    [Fact]
    public void AKeyFrameWhoseSetsMayBeStaleIsWaitedForAndThenAskedFor()
    {
        using PipelineKit kit = PipelineKit.Create([Maps.H264(1)]);
        void Unit(double at, long sequence, byte[] payload) =>
            kit.Deliver(at, sequence, (uint)sequence * 3000, true, payload, payloadType: Maps.H264PayloadType);
        Unit(10, 1, Feed.Stap(TestCodec.Sps(0), TestCodec.Pps(0), Feed.Idr()));
        Unit(40, 2, Feed.P());

        // Sequence number 3 may have carried new sets, and the keyframe behind it has none of its own.
        Unit(100, 4, Feed.P(version: 1));
        Unit(130, 5, Feed.Idr(version: 1));
        kit.RunUntil(399);
        Assert.Equal(0, kit.PictureLossIndications);
        kit.RunUntil(500);

        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.MissingPackets));
        Assert.Equal(1, kit.Logs.Count(7208));
        Assert.Equal(2, kit.Decoder.Calls);
    }

    [Fact]
    public void ABufferThatOverflowsIsAskedForAKeyFrame()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit) { Answers = false, Lost = static sequence => sequence == 1003 };
        peer.RunUntil(12_000);

        Assert.True(Requests(kit, VideoKeyFrameRequestReason.BufferCleared) > 0);
    }

    [Fact]
    public void RepairThatTheTransportGivesUpIsAskedForAKeyFrame()
    {
        // The transport says it from the thread pool, which could be before the pipeline has seen the packet after the
        // jump, and that packet's own reason would then be the newer one. So a handler ahead of the pipeline's holds it.
        using var seen = new ManualResetEventSlim();
        using var told = new ManualResetEventSlim();
        using PipelineKit kit = PipelineKit.Create(configure: kit => kit.Receiver.KeyFrameNeeded += _ => seen.Wait(TimeSpan.FromSeconds(20)));
        var peer = new Vp8Peer(kit) { Answers = false };
        peer.RunUntil(100);
        kit.Receiver.KeyFrameNeeded += _ => told.Set();         // after the pipeline's
        peer.NextSequence += 20_000;
        peer.RunUntil(200);
        seen.Set();
        Assert.True(told.Wait(TimeSpan.FromSeconds(20)), "The transport did not give up.");

        // The jump empties the buffer too, which is asked for at once; the next request carries the newest reason, and goes
        // before the wait for the missing packets has run out.
        peer.RunUntil(400);

        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.RepairOverflow));
    }

    [Fact]
    public void RepairOfWhatAWholeKeyFrameMadeUselessStopsThoughItDoesNotDecode()
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: 100);
        var peer = new Vp8Peer(kit) { Delay = 50, Lost = static sequence => sequence == 1003 };
        peer.RunUntil(200);
        OnKeyFrames(kit, VideoCodecStatus.InvalidInput);
        peer.RunUntil(1000);
        Assert.Equal(1, kit.Decoder.Calls - kit.Pipeline.Statistics.Receive!.FramesDecoded);
        long asked = kit.Receiver.Statistics.NacksSent;
        Assert.True(asked > 0);
        peer.RunUntil(2500);

        Assert.Equal(asked, kit.Receiver.Statistics.NacksSent);
    }

    [Fact]
    public void RepairOfAnUpperLayerThatADecodedFramePassedStops()
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: 100);
        byte[] Frame(int picture, int layer, int tl0, bool key)
        {
            var descriptor = new Vp8RtpDescriptor
            {
                StartOfPartition = true,
                PictureId = (ushort)picture,
                HasLongPictureId = true,
                TemporalId = (byte)layer,
                Tl0PicIdx = (byte)tl0,
            };
            byte[] body = TestCodec.Vp8(picture, [], key, 40);
            byte[] payload = new byte[descriptor.Length + body.Length];
            Assert.True(descriptor.TryWrite(payload, out int length));
            body.CopyTo(payload.AsSpan(length));
            return payload;
        }

        kit.Deliver(10, 1, 3000, true, Frame(1, 0, 5, true));

        // Sequence number 2, a frame of layer 1, is lost; the base layer goes on without it.
        kit.Deliver(70, 3, 9000, true, Frame(3, 0, 6, false));
        // The loss is asked for as it is seen, and never again once the frame behind it is decoded.
        long asked = kit.Receiver.Statistics.NacksSent;
        kit.RunUntil(2500);

        Assert.Equal(2, kit.Pipeline.Statistics.Receive!.FramesDecoded);
        Assert.Equal(asked, kit.Receiver.Statistics.NacksSent);
    }

    [Fact]
    public void ADecoderThatDisposesThePipelineLeavesTheSinkUncalled()
    {
        using PipelineKit kit = PipelineKit.Create();
        bool atOnce = false;
        kit.Decoder.OnDecode = (_, _, _) =>
        {
            atOnce = kit.Pipeline.DisposeAsync().IsCompletedSuccessfully;
            return VideoCodecStatus.Success;
        };
        var peer = new Vp8Peer(kit);
        peer.RunUntil(100);

        Assert.True(atOnce);
        Assert.Equal(0, kit.Sink.Count);
        Assert.True(kit.Decoder.Disposed);
        Assert.Equal(1, kit.Logs.Count(7201));
    }

    [Fact]
    public void RepairOfWhatADecodedKeyFrameMadeUselessStops()
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: 100);
        var peer = new Vp8Peer(kit) { Delay = 50, Lost = static sequence => sequence == 1003 };
        peer.RunUntil(1000);
        Assert.Equal(2, kit.Pipeline.Statistics.Receive!.KeyFramesDecoded);
        long asked = kit.Receiver.Statistics.NacksSent;
        Assert.True(asked > 0);
        peer.RunUntil(3000);

        Assert.Equal(asked, kit.Receiver.Statistics.NacksSent);
        Assert.Equal(TimeSpan.FromSeconds(3), kit.Receiver.RepairHorizon);
    }

    [Fact]
    public void AKeyFrameThatFitsEndsTheSilenceOverOneThatDidNot()
    {
        using PipelineKit kit = PipelineKit.Create([Maps.H264(1)]);
        kit.Decoder.OnDecode = static (_, _, width) => width > 400 ? VideoCodecStatus.UnsupportedFormat : VideoCodecStatus.Success;
        long sequence = 0;
        double at = 0;
        void Unit(byte[] payload) => kit.Deliver(at += 33, ++sequence, (uint)sequence * 3000, true, payload, payloadType: Maps.H264PayloadType);
        byte[] KeyFrame(int version) => Feed.Stap(TestCodec.Sps(version), TestCodec.Pps(version), Feed.Idr(version));

        Unit(KeyFrame(10));
        for (int i = 0; i < 60; i++)
        {
            Unit(Feed.P(version: 10));
        }

        Unit(KeyFrame(20));
        Unit(Feed.P(version: 20));
        Assert.Equal(0, kit.PictureLossIndications);

        // One that fits begins and then fails for another reason: the usual rules are back.
        kit.Decoder.OnDecode = static (_, _, _) => VideoCodecStatus.InvalidInput;
        Unit(KeyFrame(1));
        kit.RunUntil(at + 10);
        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.DecodeFailure));
        Assert.Equal(1, kit.Logs.Count(7207));
    }

    // Design section 10: recovery, and no storm.

    [Theory]
    [InlineData(50, 0)]
    [InlineData(300, 0)]
    [InlineData(50, 1)]
    [InlineData(300, 2)]
    public void ThePictureReturnsWithinTheRecoveryBound(int roundTrip, int requestsLost)
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: roundTrip);
        var peer = new Vp8Peer(kit)
        {
            Delay = roundTrip / 2.0,
            KeyFramePackets = 20,
            PacketSpacing = 5,
            Lost = static sequence => sequence == 1040,
            RequestLost = count => count <= requestsLost,
        };
        peer.RunUntil(8000);

        // Frames 0 (20 packets) then one each: sequence number 1040 is frame 21.
        double blocked = (22 * Vp8Peer.Interval) + peer.Delay;
        double wait = Math.Clamp(3 * roundTrip, 100, 1000);
        double keyFrame = 20 * peer.PacketSpacing;
        double repeat = Math.Max(200, roundTrip);
        double bound = blocked + wait + roundTrip + keyFrame + (2 * Vp8Peer.Interval) + (requestsLost * repeat);
        double back = kit.Sink.Frames.First(frame => frame.At.TotalMilliseconds > blocked).At.TotalMilliseconds;
        Assert.True(back <= bound, $"The picture returned at {back}, the bound is {bound}.");
        // One more falls between the request that is answered and its keyframe when the round trip is longer than the repeat.
        Assert.InRange(peer.Requests.Count, requestsLost + 1, requestsLost + (roundTrip > 200 ? 2 : 1));
        Assert.Equal(VideoFrameFlags.Discontinuity, kit.Sink.Frames.First(frame => frame.At.TotalMilliseconds > blocked).Frame.Flags);
        Assert.Single(kit.Sink.Frames, static frame => frame.Frame.Flags == VideoFrameFlags.Discontinuity);
    }

    [Fact]
    public void ADecoderSlowerThanTheStreamKeepsMostOfThePictureWithoutAStorm()
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: 40);
        kit.DecodeTime = TimeSpan.FromMilliseconds(1.2 * Vp8Peer.Interval);
        var peer = new Vp8Peer(kit);
        peer.RunUntil(60_000);

        Assert.True(kit.Sink.Count >= 20 * 60, $"{kit.Sink.Count} frames in 60 s.");
        Assert.InRange(peer.Requests.Count, 1, 6);
        Assert.Equal(peer.Requests.Count, Requests(kit, VideoKeyFrameRequestReason.DecoderBehind));
    }

    // Design section 5.4.

    [Fact]
    public void SmoothedPlayoutGivesTheSourcesSpacingBackFromAJitteredNetwork()
    {
        using PipelineKit kit = PipelineKit.Create(playout: VideoPlayout.Smoothed);
        var random = new Random(1);
        var peer = new Vp8Peer(kit) { Jitter = () => random.NextDouble() * 80 };
        peer.RunUntil(60_000);

        double[] gaps = Gaps(kit, after: 10_000);
        double[] off = [.. gaps.Select(static gap => Math.Abs(gap - Vp8Peer.Interval)).Order()];
        double p95 = off[(int)(off.Length * 0.95)];
        Assert.True(p95 <= 10, $"Delivery intervals are {p95:F1} ms off at the 95th percentile.");
        Assert.True(kit.Sink.Count >= peer.Sent - 40, $"{kit.Sink.Count} of {peer.Sent}.");
        VideoReceiveStatistics statistics = kit.Pipeline.Statistics.Receive!;
        Assert.InRange((statistics.JitterBufferTargetDelay / statistics.JitterBufferEmittedCount).TotalMilliseconds, 50, 110);
    }

    [Fact]
    public void AFrameThatTheNextHasOvertakenIsDecodedAndNotShown()
    {
        using PipelineKit kit = PipelineKit.Create(playout: VideoPlayout.Smoothed);
        var peer = new Vp8Peer(kit);
        peer.RunUntil(5000);
        int rendered = kit.Sink.Count;

        // The network holds everything for a second and then lets it all through at once, faster than it can be decoded.
        kit.DecodeTime = TimeSpan.FromMilliseconds(2);
        double held = kit.Now;
        peer.Jitter = () => Math.Max(0, held + 1000 - kit.Now - peer.Delay);
        peer.RunUntil(held + 1000);
        peer.Jitter = null;
        peer.RunUntil(held + 3000);
        peer.RunUntil(held + 4000, sending: false);

        VideoReceiveStatistics statistics = kit.Pipeline.Statistics.Receive!;
        Assert.Equal(statistics.FramesReceived, statistics.FramesDecoded);
        Assert.InRange(statistics.FramesDecoded - statistics.FramesRendered, 10, 30);
        Assert.True(kit.Sink.Count > rendered + 40);
        Assert.Empty(peer.Requests);
    }

    [Fact]
    public void ImmediatePlayoutDeliversAsSoonAsAFrameIsWhole()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit);
        peer.RunUntil(1000);

        Assert.All(kit.Sink.Frames.Select(static (frame, index) => frame.At.TotalMilliseconds - (index * Vp8Peer.Interval)),
            static late => Assert.InRange(late, 19.9, 20.1));
    }

    [Theory]
    [InlineData(200, 400, 200)]
    [InlineData(800, 900, 500)]
    [InlineData(0, 0, 0)]
    public void ThePeersPlayoutDelayNarrowsTheApplications(int minimum, int maximum, int expected)
    {
        using PipelineKit kit = PipelineKit.Create(playout: VideoPlayout.Smoothed);
        var peer = new Vp8Peer(kit);
        for (int i = 0; i < 90; i++)
        {
            double at = 20 + (i * Vp8Peer.Interval);
            kit.Deliver(at, 1000 + i, 90_000 + ((uint)i * 3000), true, Vp8Peer.Payload(i + 1, true, TestCodec.Vp8(i, [], i == 0, 40)), playoutDelay: (minimum, maximum));
        }

        kit.RunUntil(5000);
        double held = kit.Sink.Frames[60].At.TotalMilliseconds - (20 + (60 * Vp8Peer.Interval));
        // The decode time is estimated in steps of 5 ms, and decoding starts that much before the playout time.
        Assert.InRange(held, expected - 5.01, expected + 0.01);
    }

    // Design section 5.6, and what a sink or decoder does.

    [Fact]
    public void AFrameCarriesItsTimesRotationAndDiscontinuity()
    {
        using PipelineKit kit = PipelineKit.Create();
        byte[] Frame(int picture, bool key) => Vp8Peer.Payload(picture, true, TestCodec.Vp8(picture, [], key, 40));
        kit.Deliver(10, 1, uint.MaxValue - 1000, true, Frame(1, true), orientation: 1);
        kit.Deliver(50, 2, 1999, true, Frame(2, false));
        kit.Deliver(90, 3, 4999, true, Frame(3, false), orientation: 2);

        VideoFrame[] frames = [.. kit.Sink.Frames.Select(static frame => frame.Frame)];
        Assert.Equal([uint.MaxValue - 1000, 1999u, 4999u], frames.Select(static frame => frame.RtpTimestamp!.Value));
        Assert.All(frames, static frame => Assert.Null(frame.CaptureTime));                  // no call timeline was given
        Assert.Equal([VideoRotation.Clockwise90, VideoRotation.None, VideoRotation.Clockwise180], frames.Select(static frame => frame.Rotation));
        Assert.Equal(kit.Time.GetUtcNow() - TimeSpan.FromMilliseconds(40), frames[1].ObservedAt);
        Assert.All(frames, static frame => Assert.Equal(VideoFrameFlags.None, frame.Flags));
    }

    // Design section 5.3: with a call's timeline, a frame's capture time is time since the call connected, by the sender's
    // clock, and null until a report of its stream.
    [Fact]
    public void WithACallsTimeline_AFramesCaptureTimeComesFromTheSenderReports()
    {
        using PipelineKit kit = PipelineKit.Create(timeline: true);
        byte[] Frame(int picture, bool key) => Vp8Peer.Payload(picture, true, TestCodec.Vp8(picture, [], key, 40));
        kit.Deliver(10, 1, uint.MaxValue - 1000, true, Frame(1, true));
        kit.RunUntil(20);

        // At 20 ms of the call the sender's clock reads 500 s, and its RTP clock the timestamp of the first frame and 900.
        kit.SenderReport(500, unchecked(uint.MaxValue - 1000 + 900));
        kit.Deliver(50, 2, 1999, true, Frame(2, false));
        kit.Deliver(90, 3, 4999, true, Frame(3, false));

        TimeSpan?[] times = [.. kit.Sink.Frames.Select(static frame => frame.Frame.CaptureTime)];
        Assert.Null(times[0]);
        Assert.Equal(20 - 10 + (3000 / 90.0), times[1]!.Value.TotalMilliseconds, 2);
        Assert.Equal(20 - 10 + (6000 / 90.0), times[2]!.Value.TotalMilliseconds, 2);
        Assert.All(kit.Sink.Frames, static frame => Assert.Equal(VideoFrameFlags.None, frame.Frame.Flags));
    }

    [Fact]
    public void WhenTheSendersClockIsReset_TheFirstFrameOnTheNewClockIsADiscontinuity()
    {
        using PipelineKit kit = PipelineKit.Create(timeline: true);
        byte[] Frame(int picture, bool key) => Vp8Peer.Payload(picture, true, TestCodec.Vp8(picture, [], key, 40));
        kit.Deliver(10, 1, 3000, true, Frame(1, true));
        kit.SenderReport(500, 3000);
        kit.Deliver(50, 2, 6000, true, Frame(2, false));
        kit.RunUntil(5010);
        kit.SenderReport(9000, 3000 + (5 * 90_000));
        kit.Deliver(5050, 3, 3000 + (5 * 90_000) + 3000, true, Frame(3, false));
        kit.RunUntil(10_010);
        kit.SenderReport(9005, 3000 + (10 * 90_000));
        kit.Deliver(10_050, 4, 3000 + (10 * 90_000) + 3000, true, Frame(4, false));
        kit.Deliver(10_090, 5, 3000 + (10 * 90_000) + 6000, true, Frame(5, false));

        RecordingSink sink = kit.Sink;
        Assert.Equal(
            [VideoFrameFlags.None, VideoFrameFlags.None, VideoFrameFlags.None, VideoFrameFlags.Discontinuity, VideoFrameFlags.None],
            sink.Frames.Select(static frame => frame.Frame.Flags));
        TimeSpan?[] times = [.. sink.Frames.Skip(1).Select(static frame => frame.Frame.CaptureTime)];
        Assert.All(times.Zip(times.Skip(1)), static pair => Assert.True(pair.Second > pair.First));
        Assert.InRange(times[^1]!.Value.TotalSeconds, 10, 10.1);
    }

    [Fact]
    public void APictureNotTakenIsStillAReference()
    {
        using PipelineKit kit = PipelineKit.Create();
        kit.Decoder.OnDecode = static (_, key, _) => key ? VideoCodecStatus.Success : VideoCodecStatus.SinkBackpressure;
        var peer = new Vp8Peer(kit);
        peer.RunUntil(1000);

        VideoReceiveStatistics statistics = kit.Pipeline.Statistics.Receive!;
        Assert.Equal(peer.Sent, statistics.FramesDecoded);
        Assert.Equal(1, statistics.FramesRendered);
        Assert.Equal(peer.Sent - 1, statistics.FramesDropped);
        Assert.Empty(peer.Requests);
    }

    [Fact]
    public void ASinkThatThrowsOrRefusesDoesNotStopThePipeline()
    {
        using PipelineKit kit = PipelineKit.Create();
        int calls = 0;
        kit.Sink.OnWrite = () => ++calls switch
        {
            2 or 3 => throw new InvalidOperationException("secret"),
            4 => false,
            _ => true,
        };
        var peer = new Vp8Peer(kit);
        peer.RunUntil(1000);

        Assert.Equal(peer.Sent - 3, kit.Sink.Count);
        Assert.Equal(1, kit.Logs.Count(7211));
        Assert.DoesNotContain(kit.Logs.Entries, static entry => entry.Message.Contains("secret"));
        Assert.Equal(3, kit.Pipeline.Statistics.Receive!.FramesDropped);
        Assert.Empty(peer.Requests);
    }

    // Design section 4.3.

    [Fact]
    public void AStrayPacketOfAnotherSourceRestartsNothing()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit);
        peer.RunUntil(500);
        byte[] stray = Vp8Peer.Payload(1, true, TestCodec.Vp8(1, [], true, 40));
        kit.Deliver(501, 1, 3000, true, stray, ssrc: 7);
        kit.Deliver(502, 2, 6000, true, stray, ssrc: 7);
        kit.Deliver(503, 3, 9000, true, stray, ssrc: 7);
        peer.RunUntil(1000);

        Assert.Equal(1, kit.Logs.Count(7202));
        Assert.Equal(peer.Sent, kit.Sink.Count);

        // One alone takes nothing over however long the first has been silent.
        peer.RunUntil(1500, sending: false);
        kit.Deliver(1600, 4, 12_000, true, stray, ssrc: 8);
        Assert.Equal(1, kit.Logs.Count(7202));
    }

    [Fact]
    public void PaddingThatArrivesFirstIsPartOfTheFirstFrame()
    {
        using PipelineKit kit = PipelineKit.Create();
        byte[] body = TestCodec.Vp8(1, [], true, 80);

        // The keyframe is sequence numbers 1 to 3, the second of them padding, which overtakes the others.
        kit.Deliver(10, 2, 3000, false, []);
        kit.Deliver(20, 1, 3000, false, Vp8Peer.Payload(1, true, body[..40]));
        kit.Deliver(30, 3, 3000, true, Vp8Peer.Payload(1, false, body[40..]));

        Assert.Equal(1, kit.Sink.Count);
        Assert.All(kit.Sink.Frames, static frame => Assert.Equal(VideoFrameFlags.None, frame.Frame.Flags));
    }

    [Fact]
    public void ReceivedMediaPackets_CountsMedia_AlsoOfAPictureNotYetWhole_AndNoPadding()
    {
        using PipelineKit kit = PipelineKit.Create();
        byte[] body = TestCodec.Vp8(1, [], true, 80);

        kit.Deliver(10, 1, 3000, false, []);
        Assert.Equal(0, kit.Pipeline.ReceivedMediaPackets);

        kit.Deliver(20, 2, 3000, false, Vp8Peer.Payload(1, true, body[..40]));
        kit.Deliver(30, 3, 3000, false, []);
        Assert.Equal(1, kit.Pipeline.ReceivedMediaPackets);
        Assert.Equal(0, kit.Pipeline.Statistics.Receive!.FramesReceived);
    }

    [Fact]
    public void ASourceThatHasSentOnlyPaddingGivesWayAtOnce()
    {
        using PipelineKit kit = PipelineKit.Create();
        kit.Deliver(10, 500, 3000, false, [], ssrc: 7);
        var peer = new Vp8Peer(kit);
        peer.RunUntil(100);

        Assert.Equal(peer.Sent - 1, kit.Sink.Count);
        Assert.All(kit.Sink.Frames, static frame => Assert.Equal(VideoFrameFlags.None, frame.Frame.Flags));
        Assert.Empty(peer.Requests);
    }

    [Fact]
    public void AnotherSourceTakesOverOnceTheFirstIsSilent()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit);
        peer.RunUntil(500);
        peer.RunUntil(800, sending: false);
        int first = kit.Sink.Count;
        peer.Ssrc = 7;
        peer.NextSequence = 30;
        peer.RunUntil(2000);

        // The third packet takes over; the keyframe it starts with is asked for.
        Assert.Equal(2, kit.Logs.Count(7202));
        Assert.True(kit.Sink.Count > first + 25);
        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.StreamStart));
        Assert.Equal(VideoFrameFlags.Discontinuity, kit.Sink.Frames[first].Frame.Flags);
    }

    [Fact]
    public void ANewSourceOwesNothingToWhatTheOldOneWas()
    {
        using PipelineKit kit = PipelineKit.Create();
        OnKeyFrames(kit, VideoCodecStatus.UnsupportedFormat);
        var peer = new Vp8Peer(kit);
        peer.RunUntil(500);
        Assert.Empty(peer.Requests);
        peer.RunUntil(800, sending: false);

        // Another sender, met in the middle of its stream: the old one's size says nothing about it.
        kit.Decoder.OnDecode = null;
        peer.Ssrc = 7;
        peer.NextSequence = 30;
        peer.RunUntil(1500);

        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.StreamStart));
        Assert.True(kit.Pipeline.Statistics.Receive!.FramesDecoded > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFrameDecodedWhileTheSenderStartsAgainSaysNothingAboutTheNewStream(bool newSource)
    {
        using PipelineKit kit = PipelineKit.Create();
        uint ssrc = newSource ? 7u : Maps.Ssrc;
        kit.Deliver(10, 30_000, 900_000, true, Vp8Peer.Payload(1, true, TestCodec.Vp8(1, [], true, 40)));
        int calls = 0;
        kit.Decoder.OnDecode = (_, _, _) =>
        {
            if (++calls == 1)
            {
                // Three packets of the new numbering, all delta frames, while the old keyframe is decoded.
                if (newSource)
                {
                    kit.Time.Advance(TimeSpan.FromMilliseconds(300));
                }

                for (int i = 0; i < 3; i++)
                {
                    kit.Arrive(100 + i, 2_000_000 + (uint)(i * 3000), true, Vp8Peer.Payload(50 + i, true, TestCodec.Vp8(50 + i, [], false, 40)), ssrc);
                }
            }

            return VideoCodecStatus.Success;
        };
        kit.Deliver(20, 30_001, 903_000, true, Vp8Peer.Payload(2, true, TestCodec.Vp8(2, [], true, 40)));
        kit.RunUntil(kit.Now + 60);

        Assert.Equal(1, Requests(kit, VideoKeyFrameRequestReason.StreamStart));

        kit.Deliver(kit.Now + 1, 103, 2_009_000, true, Vp8Peer.Payload(53, true, TestCodec.Vp8(53, [], true, 40)), ssrc);
        Assert.Equal(
            [VideoFrameFlags.None, VideoFrameFlags.None, VideoFrameFlags.Discontinuity],
            kit.Sink.Frames.Select(static frame => frame.Frame.Flags));
    }

    [Fact]
    public void AnUpdateThatKeepsTheFormatKeepsTheStreamAndOneThatDoesNotStartsAgain()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit);
        peer.RunUntil(500);
        kit.Pipeline.Update(Maps.Create([Maps.Vp8()]));
        peer.RunUntil(1000);
        Assert.Equal(1, kit.Logs.Count(7202));

        kit.Pipeline.Update(Maps.Create([Maps.Vp8()], SdpMediaDirection.Inactive));
        int delivered = kit.Sink.Count;
        peer.RunUntil(1500);
        Assert.Equal(delivered, kit.Sink.Count);
        Assert.Empty(peer.Requests);

        kit.Pipeline.Update(Maps.Create([Maps.Vp8()]));
        peer.RunUntil(2500);
        Assert.Equal(2, kit.Logs.Count(7202));
        Assert.True(kit.Sink.Count > delivered + 20);
        Assert.Equal(VideoFrameFlags.Discontinuity, kit.Sink.Frames[delivered].Frame.Flags);
    }

    [Fact]
    public void TheTimeReceivingWasOffIsNotAFreeze()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit);
        peer.RunUntil(1000);

        kit.Pipeline.Update(Maps.Create([Maps.Vp8()], SdpMediaDirection.Inactive));
        peer.RunUntil(3000, sending: false);
        kit.Pipeline.Update(Maps.Create([Maps.Vp8()]));
        int delivered = kit.Sink.Count;
        peer.RunUntil(4000);

        Assert.True(kit.Sink.Count > delivered + 20);
        VideoReceiveStatistics statistics = kit.Pipeline.Statistics.Receive!;
        Assert.Equal(0, statistics.FreezeCount);
        Assert.Equal(TimeSpan.Zero, statistics.TotalFreezesDuration);
    }

    // A pause of this side (design V-S6 section 2.1).

    [Fact]
    public void APauseOfAMinuteDecodesNothing_AsksForNothing_AndIsNoFreezeAndNoDrop()
    {
        using PipelineKit kit = PipelineKit.Create(roundTrip: 40);
        var peer = new Vp8Peer(kit);
        peer.RunUntil(1000);
        kit.Pipeline.SetReceiving(true);
        long decoded = kit.Decoder.Calls;
        long asked = kit.PictureLossIndications;
        VideoReceiveStatistics before = kit.Pipeline.Statistics.Receive!;

        // The peer goes on sending, with a hole in what it sends: nothing is made of either.
        peer.Lost = static sequence => sequence % 100 == 0;
        kit.Pipeline.RequestKeyFrame();
        peer.RunUntil(61_000);

        Assert.Equal(decoded, kit.Decoder.Calls);
        Assert.Equal(asked, kit.PictureLossIndications);
        VideoReceiveStatistics paused = kit.Pipeline.Statistics.Receive!;
        Assert.Equal(before.FramesDropped, paused.FramesDropped);
        Assert.Equal(before.FramesReceived, paused.FramesReceived);
        Assert.Equal(before.KeyFrameRequests, paused.KeyFrameRequests);
        Assert.Equal(VideoEncoding.Vp8, paused.Encoding);

        // Resumed, a keyframe is asked for at once, before a packet or a timer.
        peer.Lost = null;
        int delivered = kit.Sink.Count;
        kit.Pipeline.SetReceiving(false);
        kit.RunUntil(kit.Now);
        Assert.Equal(asked + 1, kit.PictureLossIndications);
        peer.RunUntil(62_000);

        Assert.InRange(kit.Sink.Count - delivered, 20, 30);
        Assert.Equal(VideoFrameFlags.Discontinuity, kit.Sink.Frames[delivered].Frame.Flags);
        VideoReceiveStatistics after = kit.Pipeline.Statistics.Receive!;
        Assert.Equal(0, after.FreezeCount);

        // This peer went on sending, so a delta frame or two may arrive ahead of the keyframe and be dropped.
        Assert.InRange(after.FramesDropped - before.FramesDropped, 0, 2);
    }

    [Fact]
    public void WhatArrivedBeforeAPauseIsNeverDelivered_AndANewSinkSaysThereWasOne()
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit);
        peer.RunUntil(500);
        peer.RunUntil(600, sending: false);
        var later = new RecordingSink(kit.Time);
        int delivered = kit.Sink.Count;

        // A frame that could be decoded waits; this side pauses and resumes before the pipeline hears of it.
        kit.Arrive(peer.NextSequence, peer.Timestamp, true, Vp8Peer.Payload(peer.PictureId, true, TestCodec.Vp8(99, [], false, 40)));
        kit.Pipeline.SetReceiving(false, null, later);
        kit.RunUntil(700);

        Assert.Equal(delivered, kit.Sink.Count);
        Assert.Equal(0, later.Count);
        Assert.Equal(0, kit.Pipeline.Statistics.Receive!.FramesDropped);
    }

    [Fact]
    public void APipelineThatStartsPausedDecodesNothingUntilItResumes()
    {
        using PipelineKit kit = PipelineKit.Create();
        kit.Pipeline.SetReceiving(true);
        var peer = new Vp8Peer(kit);
        peer.RunUntil(2000);
        Assert.Equal(0, kit.Decoder.Calls);
        Assert.Equal(0, kit.PictureLossIndications);

        kit.Pipeline.SetReceiving(false);
        peer.RunUntil(3000);
        Assert.InRange(kit.Sink.Count, 20, 30);
    }

    [Theory]
    [InlineData(15.0, 15)]
    [InlineData(10.0, 10)]
    [InlineData(20.0, 20)]
    [InlineData(1.0, 1)]
    [InlineData(60.0, 30)]
    [InlineData(null, 30)]
    public void FramesAboveTheRateAskedForAreDroppedAfterDecoding(double? rate, int perSecond)
    {
        using PipelineKit kit = PipelineKit.Create();
        var peer = new Vp8Peer(kit);
        peer.RunUntil(1000);
        kit.Pipeline.SetReceiving(false, rate);
        peer.RunUntil(2000);
        int delivered = kit.Sink.Count;
        long decoded = kit.Decoder.Calls;
        peer.RunUntil(12_000);

        Assert.InRange(kit.Sink.Count - delivered, (perSecond * 10) - 1, (perSecond * 10) + 1);
        Assert.InRange(kit.Decoder.Calls - decoded, 299, 301);
        Assert.Equal(0, kit.Pipeline.Statistics.Receive!.FreezeCount);
    }

    // Statistics and metrics.

    [Fact]
    public void StatisticsAndMetricsCountWhatHappened()
    {
        var measurements = new List<(string Name, double Value, string Tags)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == "HPD.RealtimeMedia" && instrument.Name.StartsWith("hpd.video.", StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        int thread = Environment.CurrentManagedThreadId;
        void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            // Other tests of this assembly measure into the same process.
            if (Environment.CurrentManagedThreadId == thread)
            {
                measurements.Add((instrument.Name, value, string.Join(",", tags.ToArray().Select(static tag => $"{tag.Key}={tag.Value}"))));
            }
        }

        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        listener.Start();

        using PipelineKit kit = PipelineKit.Create();
        kit.DecodeTime = TimeSpan.FromMilliseconds(5);
        var peer = new Vp8Peer(kit) { PacketsPerFrame = 2 };
        peer.RunUntil(1000);
        peer.RunUntil(2000, sending: false);
        peer.RunUntil(2500);
        kit.Pipeline.RequestKeyFrame();
        peer.RunUntil(3000);
        peer.RunUntil(3100, sending: false);

        VideoReceiveStatistics statistics = kit.Pipeline.Statistics.Receive!;
        Assert.Equal(peer.Sent, statistics.FramesReceived);
        Assert.Equal(peer.Sent, statistics.FramesDecoded);
        Assert.Equal(peer.Sent, statistics.FramesRendered);
        Assert.Equal(peer.Sent - 2, statistics.FramesAssembledFromMultiplePackets);
        Assert.Equal(2, statistics.KeyFramesDecoded);
        Assert.Equal((32, 16), (statistics.FrameWidth, statistics.FrameHeight));
        Assert.Equal(1, statistics.FreezeCount);
        Assert.InRange(statistics.TotalFreezesDuration.TotalMilliseconds, 990, 1100);
        Assert.Equal(kit.Sink.Frames[^1].At - kit.Sink.Frames[0].At, statistics.TotalInterFrameDelay);
        Assert.Equal(statistics.FramesDecoded, statistics.JitterBufferEmittedCount);
        Assert.Equal(1, statistics.KeyFrameRequests);
        double Sum(string name, string tags) => measurements.Where(m => m.Name == name && m.Tags == tags).Sum(static m => m.Value);
        Assert.Equal(peer.Sent, Sum("hpd.video.frames", "hpd.video.direction=receive,hpd.video.outcome=decoded"));
        Assert.Equal(peer.Sent, Sum("hpd.video.frames", "hpd.video.direction=receive,hpd.video.outcome=rendered"));
        Assert.Equal(1, Sum("hpd.video.keyframe.requests", "hpd.video.direction=receive,hpd.video.keyframe.reason=application"));
        Assert.Contains(measurements, static m => m.Name == "hpd.video.freeze.duration");
        Assert.Contains(measurements, static m => m.Name == "hpd.video.decode.duration");
    }

    private static double[] Gaps(PipelineKit kit, double after)
    {
        double[] at = [.. kit.Sink.Frames.Select(static frame => frame.At.TotalMilliseconds).Where(at => at > after)];
        return [.. at.Zip(at.Skip(1), static (a, b) => b - a)];
    }
}
