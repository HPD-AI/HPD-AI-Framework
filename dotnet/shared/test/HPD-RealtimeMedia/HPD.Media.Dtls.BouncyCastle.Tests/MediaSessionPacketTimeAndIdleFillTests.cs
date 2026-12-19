#nullable enable

using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Sdp;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Outbound packet time and idle fill (design T-S5 2.6): regrouping written PCM to the remote <c>a=ptime</c> or the
/// configured packet time, clamped to <c>a=maxptime</c>; encoded silence while the application is quiet, paced and
/// unpaced; and RFC 3389 comfort noise when negotiated.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class MediaSessionPacketTimeAndIdleFillTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemotePacketTime30_RegroupsTwentyMillisecondFramesInto240BytePcmuPackets(bool paced)
    {
        SdpMediaSection local = InboundKit.Section([0], [InboundKit.Map(0, "PCMU", 8000)]);
        SdpMediaSection remote = WithAttributes(local, ("ptime", "30"));
        await using OutboundPair pair = await OutboundPair.StartAsync(
            InboundKit.MapOf(local, remote, RtpAudioNegotiationRole.Offerer),
            InboundKit.MapOf(remote, local, RtpAudioNegotiationRole.Answerer),
            RtpAudioCodec.Pcmu().Factory,
            spec => spec.Scheduling = paced ? new AudioSendScheduling() : null);
        Assert.Equal(TimeSpan.FromMilliseconds(30), pair.Offerer.Session.SendPacketTime);
        Assert.Null(pair.Answerer.Session.SendPacketTime);

        await Tone.StreamAsync(pair.Offerer.Session.OutboundAudio!, 440, 60);
        await InboundKit.WaitUntilAsync(() => pair.Answerer.Received.Of(0).Length >= 40, $"Packets: {pair.Answerer.Received.Of(0).Length}.");

        WirePacket[] audio = pair.Answerer.Received.Of(0);
        Assert.Equal(40, audio.Length);
        Assert.All(audio, packet => Assert.Equal(240, packet.Payload.Length));
        for (int i = 1; i < audio.Length; i++)
        {
            Assert.Equal(240u, unchecked(audio[i].Timestamp - audio[i - 1].Timestamp));
            Assert.Equal(unchecked((ushort)(audio[i - 1].Sequence + 1)), audio[i].Sequence);
        }

        // The regrouped audio decodes to the continuous tone.
        short[] samples = pair.Answerer.Sink.Snapshot().Samples;
        Assert.Equal(40 * 240, samples.Length);
        Assert.Equal(0, InboundKit.CountSilentRuns(samples.AsSpan(240, samples.Length - 480), 200, 1, 80));
    }

    [Fact]
    public async Task ConfiguredPacketTime_IsClampedToTheRemoteMaxPacketTime()
    {
        SdpMediaSection local = InboundKit.Section([0], [InboundKit.Map(0, "PCMU", 8000)]);
        SdpMediaSection remote = WithAttributes(local, ("maxptime", "30"));
        await using SessionToPeer harness = await SessionToPeer.StartAsync(
            InboundKit.MapOf(local, remote, RtpAudioNegotiationRole.Offerer),
            RtpAudioCodec.Pcmu().Factory,
            spec => spec.SendPacketTime = TimeSpan.FromMilliseconds(40));
        Assert.Equal(TimeSpan.FromMilliseconds(30), harness.Session.SendPacketTime);

        // Ten 10 ms frames make three full packets; the partial fourth is completed with silence on flush.
        AudioFormat pcm = harness.Session.OutboundAudio!.PreferredFormat!.Value;
        byte[] tenMilliseconds = new byte[80 * 2];
        for (int i = 0; i < 10; i++)
        {
            await harness.Session.OutboundAudio.WriteAsync(new AudioFrame { Data = tenMilliseconds, Format = pcm, SamplesPerChannel = 80 });
        }

        await harness.Session.OutboundAudio.FlushAsync();
        await harness.WaitForAsync(packets => packets.Length == 4, "Four packets did not arrive.");
        Assert.All(harness.Packets, packet => Assert.Equal(240, packet.Payload.Length));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SilenceIdleFill_KeepsRtpFlowing_BeforeBetweenAndAfterAudio(bool paced)
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using SessionToPeer harness = await SessionToPeer.StartAsync(
            InboundKit.MapOf(section, section),
            RtpAudioCodec.Pcmu().Factory,
            spec =>
            {
                spec.Scheduling = paced ? new AudioSendScheduling() : null;
                spec.IdleFill = RtpIdleFill.Silence;
            });

        await Task.Delay(1000);
        WirePacket[] silent = harness.Packets;
        output.WriteLine($"{silent.Length} packets in the first second.");
        Assert.InRange(silent.Length, 40, 55);
        Assert.All(silent, packet => Assert.Equal(0, packet.PayloadType));
        Assert.All(silent, packet => Assert.All(packet.Payload, value => Assert.Equal(0xFF, value)));
        if (paced)
        {
            // The paced stream starts as a talkspurt; unpaced streams never set the marker.
            Assert.True(silent[0].Marker);
        }

        // Audio, then quiet again: one continuous stream, with no marker and no timestamp jump.
        await Tone.StreamAsync(harness.Session.OutboundAudio!, 440, 25);
        await Task.Delay(1000);
        WirePacket[] all = harness.Packets;
        output.WriteLine($"{all.Length} packets in 2.5 s.");
        Assert.InRange(all.Length, 110, 135);
        Assert.Contains(all, packet => packet.Payload.Any(value => value != 0xFF));
        Assert.All(all[1..], packet => Assert.False(packet.Marker));
        for (int i = 1; i < all.Length; i++)
        {
            Assert.Equal(unchecked((ushort)(all[i - 1].Sequence + 1)), all[i].Sequence);
            Assert.Equal(160u, unchecked(all[i].Timestamp - all[i - 1].Timestamp));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ComfortNoiseIdleFill_SendsCnAtIdleStartAndEverySecond_ThenAudioResumesAsATalkspurt(bool paced)
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents(13);
        await using SessionToPeer harness = await SessionToPeer.StartAsync(
            InboundKit.MapOf(section, section),
            RtpAudioCodec.Pcmu().Factory,
            spec =>
            {
                spec.Scheduling = paced ? new AudioSendScheduling() : null;
                spec.IdleFill = RtpIdleFill.ComfortNoise;
            });

        // Idle from the start: one CN packet, at digital silence (127 -dBov) since nothing was written yet.
        await Task.Delay(300);
        WirePacket[] start = harness.Packets;
        Assert.Single(start);
        Assert.Equal(13, start[0].PayloadType);
        Assert.Equal(new byte[] { 127 }, start[0].Payload);

        // A quiet tone (RMS 707: -33 dBov), then 2.3 s of nothing: CN at idle start and about every second after.
        AudioFormat pcm = harness.Session.OutboundAudio!.PreferredFormat!.Value;
        using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20)))
        {
            for (int i = 0; i < 25; i++)
            {
                await timer.WaitForNextTickAsync();
                Assert.True(harness.Session.OutboundAudio.TryWrite(Tone.Frame(pcm, 440, i, amplitude: 1000)));
            }
        }

        await Task.Delay(2300);
        WirePacket[] idle = [.. harness.Packets.Skip(1)];
        WirePacket[] audio = [.. idle.Where(packet => packet.PayloadType == 0)];
        WirePacket[] noise = [.. idle.Where(packet => packet.PayloadType == 13)];
        output.WriteLine($"{audio.Length} audio, {noise.Length} CN: {string.Join(", ", noise.Select(packet => packet.Payload[0]))}.");
        Assert.Equal(25, audio.Length);
        Assert.Equal(3, noise.Length);
        Assert.All(noise, packet => Assert.InRange(packet.Payload[0], 32, 34));
        Assert.True(noise[0].MillisecondsSince(audio[^1]) < 80, $"The first CN came {noise[0].MillisecondsSince(audio[^1]):F0} ms after the audio.");
        Assert.InRange(noise[1].MillisecondsSince(noise[0]), 900, 1150);
        Assert.InRange(noise[2].MillisecondsSince(noise[1]), 900, 1150);

        // CN timestamps follow the clock; the audio after the pause is a talkspurt whose timestamp carries the pause.
        AssertTimestampFollowsClock(audio[^1], noise[1]);
        Assert.True(harness.Session.OutboundAudio.TryWrite(Tone.Frame(pcm, 440, 0, amplitude: 1000)));
        await harness.WaitForAsync(packets => packets.Count(packet => packet.PayloadType == 0) == 26, "The resumed audio did not arrive.");
        WirePacket resumed = harness.Of(0)[^1];
        Assert.True(resumed.Marker);
        AssertTimestampFollowsClock(audio[^1], resumed);
    }

    [Fact]
    public async Task ComfortNoiseIdleFill_WithoutNegotiatedComfortNoise_SendsNothing()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using SessionToPeer harness = await SessionToPeer.StartAsync(
            InboundKit.MapOf(section, section),
            RtpAudioCodec.Pcmu().Factory,
            spec => spec.IdleFill = RtpIdleFill.ComfortNoise);

        await Task.Delay(500);
        Assert.Empty(harness.Packets);
    }

    private void AssertTimestampFollowsClock(WirePacket earlier, WirePacket later)
    {
        double elapsedUnits = later.MillisecondsSince(earlier) * 8;
        double timestampUnits = unchecked(later.Timestamp - earlier.Timestamp);
        output.WriteLine($"Timestamp moved {timestampUnits} units over {elapsedUnits:F0} units of wall clock.");
        Assert.InRange(timestampUnits - elapsedUnits, -400, 400);
    }

    private static SdpMediaSection WithAttributes(SdpMediaSection section, params (string Name, string Value)[] attributes) =>
        section with { Attributes = attributes.Select(attribute => new SdpAttribute { Name = attribute.Name, Value = attribute.Value }).ToArray() };
}
