#nullable enable

using HPD.Media.RtpTransport;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>Keyframes and the repair from this side (design sections 6.4 and 10, "Sending").</summary>
public sealed class SendKeyFrameTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(300)]
    [InlineData(500)]
    public async Task APliStorm_GivesOneKeyFrameForEachLossThePeerAsksAbout(int roundTrip)
    {
        await using SendRig rig = await SendRig.CreateAsync();
        if (roundTrip > 0)
        {
            rig.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(roundTrip));
        }

        await rig.SourceAsync(1);
        TimeSpan half = TimeSpan.FromMilliseconds(roundTrip / 2.0);

        for (int episode = 0; episode < 3; episode++)
        {
            int before = rig.KeyFramesSent;
            var inFlight = new Queue<TimeSpan>();                 // PLIs on their way to this side
            TimeSpan? seen = null;                                // when the peer has the keyframe
            TimeSpan nextPli = rig.Now;
            TimeSpan nextFrame = rig.Now;
            TimeSpan end = rig.Now + TimeSpan.FromSeconds(2);
            int frames = rig.Frames.Count;
            while (rig.Now < end)
            {
                // The peer asks until it has the keyframe, every 40 ms.
                if (rig.Now >= nextPli && !(seen <= rig.Now))
                {
                    inFlight.Enqueue(rig.Now + half);
                    nextPli = rig.Now + TimeSpan.FromMilliseconds(40);
                }

                while (inFlight.Count > 0 && inFlight.Peek() <= rig.Now)
                {
                    inFlight.Dequeue();
                    await rig.PliAsync();
                }

                if (rig.Now >= nextFrame)
                {
                    nextFrame += TimeSpan.FromMilliseconds(33);
                    await rig.WriteAsync();
                }

                await rig.RunAsync(5);
                for (; seen is null && frames < rig.Frames.Count; frames++)
                {
                    if (rig.IsKeyFrame(rig.Frames[frames]))
                    {
                        seen = rig.Frames[frames].At + half;
                    }
                }
            }

            Assert.Equal(before + 1, rig.KeyFramesSent);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(500)]
    public async Task APli_OnAStillSource_IsAnsweredWithin150Milliseconds(int afterTheWrite)
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.WriteAsync();
        await rig.RunAsync(2500);
        await rig.WriteAsync();
        await rig.RunAsync(afterTheWrite);
        int before = rig.KeyFramesSent;
        TimeSpan asked = rig.Now;

        await rig.PliAsync();
        await rig.RunAsync(150, tick: 1);

        Assert.Equal(before + 1, rig.KeyFramesSent);
        WireFrame answer = rig.Frames.Last(rig.IsKeyFrame);
        Assert.InRange((answer.At - asked).TotalMilliseconds, 0, 150);
    }

    [Fact]
    public async Task AKeyFrameIsMadeFromTheKeptFrame_OnlyWhenNoNewFrameCameFor100Milliseconds()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.WriteAsync();

        // Past the window of the first keyframe, inside which a request waits.
        await rig.RunAsync(600);
        int sent = rig.Frames.Count;
        TimeSpan written = rig.Now;
        await rig.WriteAsync();
        await rig.RunAsync(10, tick: 1);
        await rig.FirAsync();
        await rig.RunAsync(150, tick: 1);

        Assert.Equal(sent + 2, rig.Frames.Count);
        Assert.InRange((rig.Frames[sent + 1].At - written).TotalMilliseconds, 100, 102);

        // A source that keeps running gives the frame for the keyframe itself.
        await rig.RunAsync(600);
        await rig.WriteAsync(level: 1);
        await rig.RunAsync(40);
        await rig.FirAsync();
        await rig.RunAsync(20);
        int encoded = rig.Codecs.Inputs.Count;
        await rig.WriteAsync(level: 2);

        Assert.Equal(encoded + 1, rig.Codecs.Inputs.Count);
        Assert.True(rig.Codecs.Inputs[^1].KeyFrame);
        Assert.Equal(2, rig.Codecs.Inputs[^1].FirstSample);
    }

    [Fact]
    public async Task AFrameSuppressedWhole_IsFollowedByAKeyFrame()
    {
        SendRig? built = null;
        bool take = false;
        await using SendRig rig = built = await SendRig.CreateAsync(new RigOptions
        {
            BeforePacket = index =>
            {
                if (take && index == 0)
                {
                    built!.Active(false);
                }
            },
        });
        await rig.SourceAsync(0.2);
        int sent = rig.Frames.Count;

        take = true;
        await rig.WriteAsync();
        take = false;
        rig.Active(true);
        await rig.RunAsync(40);

        // Nothing of it left, so the peer sees no gap: only this side knows.
        await rig.WriteAsync();

        Assert.Equal(sent + 1, rig.Frames.Count);
        Assert.True(rig.IsKeyFrame(rig.Frames[^1]));
    }

    [Fact]
    public async Task AFrameThatCannotBePacketised_IsFollowedByAKeyFrame()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Encoding = VideoEncoding.H264, Mode = H264PacketizationMode.SingleNal });
        rig.Codecs.Size = _ => 600;
        await rig.SourceAsync(0.2);
        int sent = rig.Frames.Count;

        // One unit longer than a packet, in the mode that has no fragments.
        rig.Codecs.Size = _ => 3_000;
        rig.Codecs.OneSlice = true;
        await rig.WriteAsync();
        rig.Codecs.OneSlice = false;
        rig.Codecs.Size = _ => 600;
        await rig.RunAsync(40);
        Assert.Equal(sent, rig.Frames.Count);
        await rig.WriteAsync();

        Assert.Equal(sent + 1, rig.Frames.Count);
        Assert.True(rig.IsKeyFrame(rig.Frames[^1]));
    }

    [Fact]
    public async Task AFrameSuppressedInPart_IsNotFinished_AndIsFollowedByAKeyFrame()
    {
        SendRig? built = null;
        bool take = false;
        await using SendRig rig = built = await SendRig.CreateAsync(new RigOptions
        {
            BeforePacket = index =>
            {
                if (take && index is 2 or 3)
                {
                    built!.Active(index == 3);       // away for the third packet only
                }
            },
        });
        rig.Codecs.Size = key => 5000;
        await rig.SourceAsync(0.2);
        int sent = rig.Frames.Count;
        int packets = rig.Packets.Count;

        take = true;
        await rig.WriteAsync();
        take = false;
        rig.Active(true);
        await rig.RunAsync(40);
        await rig.WriteAsync();

        // Two packets of the cut frame left, none after the hole, and a keyframe follows.
        Assert.Equal(2, rig.Frames[sent].Packets.Count);
        Assert.False(rig.Frames[sent].Marked);
        Assert.True(rig.IsKeyFrame(rig.Frames[sent + 1]));
        Assert.True(rig.Frames[sent + 1].Marked);
        Assert.Equal((ushort)(rig.Packets[packets + 1].Sequence + 1), rig.Packets[packets + 2].Sequence);
    }

    [Fact]
    public async Task EveryPacketOfAKeyFrame_IsMarkedAsOne_SoThatASecondRequestFindsItQueued()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { FixedRate = 500_000 });
        rig.Codecs.Size = key => key ? 40_000 : 600;
        await rig.WriteAsync();
        await rig.RunAsync(5);
        int queued = rig.Sender.QueuedKeyFramePacketsForTesting;
        Assert.True(queued > 10);

        await rig.PliAsync();

        Assert.Equal(1, rig.Sender.GetStatistics(0).KeyFrameRequestsCoalesced);
        Assert.False(rig.Sender.DiscardQueued(0));
    }

    [Fact]
    public async Task WhileAKeyFrameIsQueued_AFirWaits_AndIsServedOnceAfterItsWindow()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { FixedRate = 500_000 });
        rig.Codecs.Size = key => key ? 40_000 : 600;
        await rig.WriteAsync();
        await rig.RunAsync(5);
        Assert.True(rig.Sender.QueuedKeyFramePacketsForTesting > 0);

        await rig.FirAsync();
        await rig.FirAsync();
        await rig.RunAsync(150);
        Assert.Equal(1, rig.Codecs.Inputs.Count(input => input.KeyFrame));

        // The queue drains at 500 kbit/s, then the window of 500 ms passes: one keyframe for both requests.
        await rig.RunAsync(3000);
        Assert.Equal(2, rig.Codecs.Inputs.Count(input => input.KeyFrame));
    }

    [Fact]
    public async Task WhileAKeyFrameIsQueued_AConfigurationChangeMakesAnother()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { FixedRate = 500_000 });
        rig.Codecs.Size = key => key ? 10_000 : 600;
        await rig.WriteAsync();
        await rig.RunAsync(40);
        Assert.True(rig.Sender.QueuedKeyFramePacketsForTesting > 0);

        // Another size of the source, with less than MaxSendQueue waiting.
        Assert.InRange(rig.Sender.QueuedDuration(0).TotalMilliseconds, 1, 250);
        await rig.WriteAsync(480, 270);

        Assert.Equal(2, rig.Codecs.Inputs.Count);
        Assert.True(rig.Codecs.Inputs[1].KeyFrame);
    }

    [Fact]
    public async Task AKeyFrameOwedWhileOneIsQueued_WaitsForIt_AndSendsNoDeltaMeanwhile()
    {
        SendRig? built = null;
        bool take = false;
        await using SendRig rig = built = await SendRig.CreateAsync(new RigOptions
        {
            FixedRate = 500_000,
            BeforePacket = index =>
            {
                if (take)
                {
                    built!.Active(false);
                }
            },
        });
        rig.Codecs.Size = key => key ? 10_000 : 600;
        await rig.WriteAsync();
        await rig.RunAsync(40);
        Assert.True(rig.Sender.QueuedKeyFramePacketsForTesting > 0);

        // A delta is suppressed while the keyframe is still in the pacer: another is owed, but not forced.
        take = true;
        await rig.WriteAsync();
        take = false;
        rig.Active(true);
        Assert.Equal(2, rig.Codecs.Inputs.Count);
        await rig.RunAsync(20);
        await rig.WriteAsync();
        Assert.True(rig.Sender.QueuedKeyFramePacketsForTesting > 0);
        Assert.Equal(2, rig.Codecs.Inputs.Count);

        await rig.RunAsync(1000);

        Assert.True(rig.Codecs.Inputs[2].KeyFrame);
        Assert.True(rig.IsKeyFrame(rig.Frames[1]));
    }

    [Fact]
    public async Task ARequestThatArrivesWhilePaused_Waits()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(0.6);              // past the window of the first keyframe
        int before = rig.KeyFramesSent;

        // The PLI is delivered while the sender can send; the half sees the sender taken away before it acts.
        await rig.PliWithoutStepAsync();
        rig.Active(false);
        await rig.RunAsync(2000);
        Assert.Equal(before, rig.KeyFramesSent);

        rig.Active(true);
        await rig.RunAsync(300);

        Assert.Equal(before + 1, rig.KeyFramesSent);
    }

    [Fact]
    public async Task AReplacedSsrc_IsFollowedByAKeyFrame()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(0.2);
        int sent = rig.Frames.Count;

        rig.Sender.ReplaceSsrc(0);
        await rig.WriteAsync();

        Assert.True(rig.IsKeyFrame(rig.Frames[sent]));
        Assert.Equal(rig.Sender.CurrentEncoding(0).Ssrc.GetValueOrDefault(), rig.Frames[sent].Packets[0].Ssrc);
    }

    [Fact]
    public async Task APeriodicKeyFrame_ComesFromTheEncoder()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Send = new VideoSendOptions { KeyFrameInterval = 10 } });
        await rig.SourceAsync(1);

        Assert.Equal(3, rig.KeyFramesSent);
        Assert.Equal(10, rig.Codecs.Configurations[0].KeyFrameInterval);
    }

    [Fact]
    public async Task WhenThePacketsGrowSmaller_TheEncoderIsConfiguredAgain_AndNotWhenTheyGrow()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Encoding = VideoEncoding.H264, Mode = H264PacketizationMode.SingleNal });
        await rig.SourceAsync(0.2);
        int first = rig.Codecs.Configurations.Single().MaxEncodedUnitSize!.Value;
        Assert.Equal(rig.Sender.MaxPayloadSize, first);
        int sent = rig.Frames.Count;

        rig.Apply(orientation: true, rtx: true, mid: "1");         // RTX takes 2 bytes of each payload
        await rig.SourceAsync(0.2);

        Assert.Equal(first - 2, rig.Codecs.Configurations[^1].MaxEncodedUnitSize);
        Assert.Equal(2, rig.Codecs.Configurations.Count);
        Assert.True(rig.IsKeyFrame(rig.Frames[sent]));

        rig.Apply(orientation: true, rtx: false, mid: "1");
        await rig.SourceAsync(0.2);
        Assert.Equal(2, rig.Codecs.Configurations.Count);
    }

    [Fact]
    public async Task ARenegotiatedCodec_MakesANewEncoderAndPacketiser_AndStartsWithAKeyFrame()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(0.2);
        int sent = rig.Frames.Count;
        var options = new RigOptions { Encoding = VideoEncoding.H264 };

        rig.Half.Update(SendRig.Map(options));
        await rig.SourceAsync(0.2);

        Assert.Equal(2, rig.Codecs.Created);
        Assert.Equal(1, rig.Codecs.Disposed);
        Assert.Equal(VideoEncoding.H264, rig.Codecs.Configurations[^1].Format.Encoding);
        Assert.True(rig.IsKeyFrame(rig.Frames[sent]));
    }

    [Fact]
    public async Task AMapThatDoesNotSend_EncodesNothing()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        rig.Half.Update(SendRig.Map(new RigOptions(), Media.Sdp.SdpMediaDirection.RecvOnly));
        await rig.SourceAsync(0.5);

        Assert.Empty(rig.Codecs.Inputs);
    }

    [Fact]
    public async Task ARefusedEncoder_DropsItsFrames_AndIsAskedOnce()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        int asked = 0;
        rig.Codecs.Refuses = _ => ++asked > 0;
        await rig.SourceAsync(0.5);

        Assert.Equal(1, asked);
        Assert.Empty(rig.Frames);
        Assert.Equal(15, rig.Half.Statistics.FramesSkippedEncoder);
    }

    // Design section 3.7: orientation on the last packet of a keyframe, of a frame whose rotation changed, and of every
    // frame while the rotation is not 0.
    [Fact]
    public async Task Orientation_IsWrittenOnTheLastPacket_OfTheFramesThatNeedIt()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        rig.Codecs.Size = key => 3000;
        VideoRotation[] rotations = [VideoRotation.None, VideoRotation.None, VideoRotation.Clockwise90, VideoRotation.Clockwise90, VideoRotation.None, VideoRotation.None];
        foreach (VideoRotation rotation in rotations)
        {
            await rig.WriteAsync(rotation: rotation);
            await rig.RunAsync(40);
        }

        int?[] written = [.. rig.Frames.Take(6).Select(frame => frame.Packets[^1].Rotation)];
        Assert.Equal([0, null, 90, 90, 0, null], written);
        Assert.All(rig.Frames, frame => Assert.All(frame.Packets.SkipLast(1), packet => Assert.Null(packet.Rotation)));
        Assert.All(rig.Codecs.Inputs, input => Assert.Equal((640, 360), (input.Width, input.Height)));
    }

    [Fact]
    public async Task WithoutTheOrientationExtension_ThePixelsAreTurned()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Orientation = false });
        await rig.WriteAsync(rotation: VideoRotation.Clockwise90);
        await rig.RunAsync(40);
        await rig.WriteAsync(rotation: VideoRotation.Clockwise180);

        Assert.Equal((360, 640), (rig.Codecs.Inputs[0].Width, rig.Codecs.Inputs[0].Height));
        Assert.Equal((640, 360), (rig.Codecs.Inputs[1].Width, rig.Codecs.Inputs[1].Height));
        Assert.All(rig.Packets, packet => Assert.Null(packet.Rotation));
    }

    [Fact]
    public async Task PlayoutDelay_IsWrittenOnEveryPacketOfEveryKeyFrame_AndOnDeltasOnlyUntilOneKeyFrameLeft()
    {
        var delay = new RtpPlayoutDelay(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200));
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Send = new VideoSendOptions { PlayoutDelay = delay, KeyFrameInterval = 3 } });
        rig.Codecs.Size = key => 3000;
        await rig.SourceAsync(0.3);

        foreach (WireFrame frame in rig.Frames)
        {
            bool key = rig.IsKeyFrame(frame);
            Assert.All(frame.Packets, packet => Assert.Equal(key, packet.PlayoutDelay is not null));
        }

        // 100 ms and 200 ms in units of 10 ms, 12 bits each.
        Assert.Equal([0x00, 0xA0, 0x14], rig.Frames[0].Packets[0].PlayoutDelay!);
    }
}
