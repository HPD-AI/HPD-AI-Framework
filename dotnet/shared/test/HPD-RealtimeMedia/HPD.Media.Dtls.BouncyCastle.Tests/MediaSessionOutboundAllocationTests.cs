#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Allocation of the outbound additions (design T-S5 8): DTMF digits stay within 1 KB each, and steady audio with
/// packet-time regrouping and idle fill keeps the 160 B/frame gate. Measured process-wide, so the collection runs
/// alone; Release only.
/// </summary>
[Collection(AllocationCollection.Name)]
public sealed class MediaSessionOutboundAllocationTests(ITestOutputHelper output)
{
    [ReleaseOnlyFact]
    public async Task Rfc4733Digits_AllocateAtMostOneKilobyteEach()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        RtpAudioMediaMap map = InboundKit.MapOf(section, section);
        int received = 0;
        MediaSessionOptions Options(MediaSessionOptions options, Action<RtpTelephoneEventObservation> events) => new()
        {
            Path = options.Path,
            Keying = options.Keying,
            MediaMap = map,
            Codecs = options.Codecs,
            InboundAudioSink = new CountingFrameSink(),
            RtcpInterval = TimeSpan.FromSeconds(30),
            Scheduling = new AudioSendScheduling(),
            TelephoneEventReceived = events
        };

        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            RtpAudioCodec.Pcmu(),
            offerer: options => Options(options, static _ => { }),
            answerer: options => Options(options, _ => Interlocked.Increment(ref received)));
        HPD.Calls.DtmfDigit[] warmup = MediaSessionOutboundDtmfTests.Parse("0123456789");
        HPD.Calls.DtmfDigit[] digits = MediaSessionOutboundDtmfTests.Parse("0123456789");
        await pair.Offerer.SendDtmfAsync(warmup, TimeSpan.FromMilliseconds(60));
        await InboundKit.WaitUntilAsync(() => Volatile.Read(ref received) == 10, "The warm-up digits did not arrive.");
        await Task.Delay(300);

        // The digits and their reception, measured without polling: one wait after the call returns.
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await pair.Offerer.SendDtmfAsync(digits, TimeSpan.FromMilliseconds(60));
        await Task.Delay(300);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(20, Volatile.Read(ref received));
        double perDigit = allocated / (double)digits.Length;
        output.WriteLine($"{allocated} bytes over {digits.Length} digits, sent and received: {perDigit:F0} bytes per digit.");
        Assert.True(perDigit <= 1024, $"{perDigit:F0} bytes per digit.");
    }

    [ReleaseOnlyFact]
    public async Task SteadyAudio_RegroupedTo30MillisecondsWithSilenceFill_AllocatesNothingPerFrame()
    {
        const int Warmup = 50;
        const int Measured = 500;
        SdpMediaSection local = InboundKit.PcmuWithEvents();
        SdpMediaSection remote = local with { Attributes = new[] { new SdpAttribute { Name = "ptime", Value = "30" } } };
        RtpAudioMediaMap senderMap = InboundKit.MapOf(local, remote, RtpAudioNegotiationRole.Offerer);
        RtpAudioMediaMap receiverMap = InboundKit.MapOf(remote, local, RtpAudioNegotiationRole.Answerer);
        var received = new CountingFrameSink();
        await using PlainRtpPair pair = await PlainRtpPair.StartAsync(
            RtpAudioCodec.Pcmu(),
            offerer: options => new MediaSessionOptions
            {
                Path = options.Path,
                Keying = options.Keying,
                MediaMap = senderMap,
                Codecs = options.Codecs,
                InboundAudioSink = new CountingFrameSink(),
                RtcpInterval = options.RtcpInterval,
                Scheduling = new AudioSendScheduling(),
                IdleFill = RtpIdleFill.Silence,
                TelephoneEventReceived = static _ => { }
            },
            answerer: options => new MediaSessionOptions
            {
                Path = options.Path,
                Keying = options.Keying,
                MediaMap = receiverMap,
                Codecs = options.Codecs,
                InboundAudioSink = received,
                RtcpInterval = options.RtcpInterval,
                TelephoneEventReceived = static _ => { }
            });
        Assert.Equal(TimeSpan.FromMilliseconds(30), pair.Offerer.SendPacketTime);

        await StreamAsync(pair.Offerer.OutboundAudio!, Warmup);
        await Task.Delay(100);
        long start = GC.GetTotalAllocatedBytes(precise: true);
        await StreamAsync(pair.Offerer.OutboundAudio!, Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - start;

        double perFrame = allocated / (double)Measured;
        output.WriteLine($"{allocated} bytes over {Measured} frames ({received.Frames} 30 ms packets decoded): {perFrame:F1} bytes per frame.");
        Assert.True(perFrame < 160, $"{perFrame:F1} bytes per frame.");
        Assert.True(received.Frames >= (Warmup + Measured) * 2 / 3 - 5, $"Only {received.Frames} packets were decoded.");
        Assert.Equal(0, pair.Answerer.DroppedRtpPackets);
    }

    private static async Task StreamAsync(IAudioSink sink, int frames)
    {
        const int Samples = 160;
        byte[] pcm = new byte[Samples * 2];
        for (int i = 0; i < Samples; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(Math.Sin(2 * Math.PI * 440 * i / 8000) * 10000));
        }

        var frame = new AudioFrame { Data = pcm, Format = sink.PreferredFormat!.Value, SamplesPerChannel = Samples };
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int i = 0; i < frames; i++)
        {
            await timer.WaitForNextTickAsync();
            Assert.True(sink.TryWrite(frame));
        }
    }
}
