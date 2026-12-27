#nullable enable

using System.Diagnostics;
using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The session's inbound path after the payload-type demux (design T-S5 2.2, 2.3): RFC 4733 events and comfort
/// noise share the audio stream's SSRC and sequence space without interrupting it, codec switches on one SSRC,
/// unknown payload types, renumbered payload types, and SRTP replay protection across the demux. A hand-built
/// sender writes every packet.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class MediaSessionInboundTests(ITestOutputHelper output)
{
    private const string Digits = "1234#*0";

    [Fact]
    public async Task Rfc4733MidStream_WithJitterBuffer_DoesNotInterruptAudio_AndReportsEachDigitOnce()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using InboundHarness harness = await InboundHarness.StartAsync(
            InboundKit.MapOf(section, section),
            RtpAudioCodec.Pcmu().Factory,
            jitterBuffer: new RtpJitterBufferOptions());
        List<byte[]> audio = InboundKit.EncodeTone(RtpAudioCodec.Pcmu().Factory, harness.Session.MediaMap.PrimaryFormat.EncodedFormat, 440, 50);

        await InboundKit.StreamWithDigitsAsync(harness.Peer, 0, audio, 160, 101, 8000, Digits, TimeSpan.FromMilliseconds(100), leadFrames: 25, gapFrames: 3, tailFrames: 25);
        await InboundKit.WaitUntilAsync(() => harness.Events.Count == Digits.Length, $"Digits received: {harness.Events.Count}.");
        await Task.Delay(300);

        AssertDigits(harness, TimeSpan.FromMilliseconds(100));
        AssertContinuous(harness, sampleRate: 8000);
    }

    [OpusFact]
    public async Task Rfc4733MidStream_WithOpusAndTelephoneEvent48000_DoesNotInterruptAudio()
    {
        await RunOpusDigits(eventClockRate: 48000);
    }

    [OpusFact]
    public async Task Rfc4733MidStream_FromAMixedClockSender_IsDecodedInTheEventClock()
    {
        // Opus audio with telephone-event/8000, as older Asterisk sends: durations count in the 8 kHz event clock.
        await RunOpusDigits(eventClockRate: 8000);
    }

    [Fact]
    public async Task UnknownPayloadTypeMidStream_IsDroppedWithoutConcealment_AndWithoutARestart()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using InboundHarness harness = await InboundHarness.StartAsync(InboundKit.MapOf(section, section), RtpAudioCodec.Pcmu().Factory, jitterBuffer: new RtpJitterBufferOptions());
        List<byte[]> audio = InboundKit.EncodeTone(RtpAudioCodec.Pcmu().Factory, harness.Session.MediaMap.PrimaryFormat.EncodedFormat, 440, 50);

        using (var pacer = new InboundKit.Pacer())
        {
            for (int frame = 0; frame < 100; frame++)
            {
                await pacer.NextAsync();
                if (frame is 40 or 41 or 60)
                {
                    // RED (RFC 2198) on a payload type nobody negotiated, sharing the stream's sequence space; the
                    // audio it would have carried is missing, as a sender that switched to it would leave it.
                    harness.Peer.SendAudio(100, [0x80, 0x00, 0x01, 0x02], 160);
                    continue;
                }

                harness.Peer.SendAudio(0, audio[frame % audio.Count], 160, marker: frame == 0);
            }
        }

        await InboundKit.WaitUntilAsync(() => harness.Session.DroppedRtpPackets == 3, "The unknown packets were not counted.");
        await Task.Delay(300);
        RtpJitterBufferStatistics statistics = harness.Session.JitterBufferStatistics!.Value;
        output.WriteLine(statistics.ToString());
        Assert.Equal(0, statistics.Restarts);

        // The transport drops a payload type no section takes (RFC 3550 section 5.1 asks to ignore it) but tells the receiver's reader
        // the sequence numbers were skipped, so playout steps over them: no concealment, no underrun, no restart.
        Assert.Equal(0, statistics.Underruns);
        Assert.Equal(0, statistics.ConcealedFrames);
        Assert.Equal(97, harness.Session.ReceivedRtpPackets);
        Assert.Equal(3, harness.Session.DroppedRtpPackets);
        Assert.True(harness.Sink.Snapshot().Frames.Skip(1).All(frame => (frame.Flags & AudioFrameFlags.Discontinuity) == 0), "A frame after the first was a discontinuity.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PcmuToPcmaOnOneSsrc_SwapsTheDecoder_WithoutRestartingTheStream(bool jitterBuffer)
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents(8);

        // Real time: a machine that stalls for longer than the default 200 ms makes the buffer resynchronize, which has its own tests.
        RtpJitterBufferOptions? buffer = jitterBuffer ? new() { MaxDelay = TimeSpan.FromSeconds(1), IdleTimeout = TimeSpan.FromSeconds(5) } : null;
        await using InboundHarness harness = await InboundHarness.StartAsync(InboundKit.MapOf(section, section), RtpAudioCodec.Pcmu().Factory, buffer);
        await using var machine = new StallMonitor();
        EncodedAudioFormat pcmu = harness.Session.MediaMap.PrimaryFormat.EncodedFormat;
        Assert.True(harness.Session.MediaMap.ReceiveFormats.TryGetFormat(8, out RtpAudioFormatBinding pcmaBinding));
        List<byte[]> ulaw = InboundKit.EncodeTone(RtpAudioCodec.Pcmu().Factory, pcmu, 440, 100);
        List<byte[]> alaw = InboundKit.EncodeTone(RtpAudioCodec.Pcma().Factory, pcmaBinding.EncodedFormat, 440, 100);

        TimeSpan longestSendGap = TimeSpan.Zero;
        using (var pacer = new InboundKit.Pacer())
        {
            long sent = Stopwatch.GetTimestamp();
            for (int frame = 0; frame < 100; frame++)
            {
                await pacer.NextAsync();
                TimeSpan gap = Stopwatch.GetElapsedTime(sent);
                longestSendGap = gap > longestSendGap ? gap : longestSendGap;
                sent = Stopwatch.GetTimestamp();
                harness.Peer.SendAudio(frame < 50 ? (byte)0 : (byte)8, frame < 50 ? ulaw[frame] : alaw[frame], 160, marker: frame == 0);
            }
        }

        await InboundKit.WaitUntilAsync(() => harness.Sink.FrameCount >= 95, $"Frames played: {harness.Sink.FrameCount}.");
        await Task.Delay(200);
        Assert.Equal(100, harness.Session.ReceivedRtpPackets);
        Assert.Equal(0, harness.Session.DroppedRtpPackets);
        (short[] samples, var frames) = harness.Sink.Snapshot();
        int[] discontinuities = [.. Enumerable.Range(1, frames.Length - 1).Where(i => (frames[i].Flags & AudioFrameFlags.Discontinuity) != 0)];
        Assert.True(
            discontinuities.Length == 0,
            $"Discontinuities at frames {string.Join(", ", discontinuities)} of {frames.Length}; longest gap between packets sent {longestSendGap.TotalMilliseconds:F0} ms; {harness.Session.JitterBufferStatistics}.");
        if (jitterBuffer)
        {
            RtpJitterBufferStatistics statistics = harness.Session.JitterBufferStatistics!.Value;
            Assert.Equal(0, statistics.Restarts);
            Assert.Equal(statistics.Underruns, statistics.ConcealedFrames);
        }

        // Both halves carry the tone: the A-law half decoded with its own decoder.
        short[] tail = samples[^4000..];
        Assert.True(InboundKit.Goertzel(tail, 8000, 440) > 100 * InboundKit.Goertzel(tail, 8000, 1000), "The A-law half did not decode to the tone.");
        int silences = InboundKit.CountSilentRuns(samples.AsSpan(800, samples.Length - 1600), 200, 3, 80);
        Assert.True(silences <= machine.Count, $"{silences} silences; {machine}; longest gap between packets sent {longestSendGap.TotalMilliseconds:F0} ms.");
    }

    [Fact]
    public async Task ComfortNoise_WithAJitterBuffer_FillsTheSilenceAtTheSignaledLevel()
    {
        const byte Level = 40;
        SdpMediaSection section = InboundKit.PcmuWithEvents(13);
        await using InboundHarness harness = await InboundHarness.StartAsync(InboundKit.MapOf(section, section), RtpAudioCodec.Pcmu().Factory, jitterBuffer: new RtpJitterBufferOptions());
        List<byte[]> audio = InboundKit.EncodeTone(RtpAudioCodec.Pcmu().Factory, harness.Session.MediaMap.PrimaryFormat.EncodedFormat, 440, 25);

        await SendAudioThenComfortNoiseAsync(harness.Peer, audio, Level);
        await Task.Delay(300);

        (short[] samples, var frames) = harness.Sink.Snapshot();
        output.WriteLine(harness.Session.JitterBufferStatistics!.Value.ToString());

        // Audio, then comfort noise: skip the tone and the 10 ms fade, measure 400 ms of noise.
        int noiseStart = (25 * 160) + 800;
        Assert.True(samples.Length > noiseStart + 3200, $"Only {samples.Length} samples were played.");
        double rms = InboundKit.Rms(samples.AsSpan(noiseStart, 3200));
        double expected = ComfortNoiseGenerator.LevelToRms(Level);
        double errorDb = 20 * Math.Log10(rms / expected);
        output.WriteLine($"Comfort noise RMS {rms:F1}, expected {expected:F1} ({errorDb:+0.00;-0.00} dB).");
        Assert.InRange(errorDb, -1.0, 1.0);
        Assert.Equal(0, harness.Session.UnknownPayloadPackets);
        Assert.Equal(0, harness.Session.DroppedRtpPackets);
    }

    [Fact]
    public async Task ComfortNoise_WithoutAJitterBuffer_IsRecordedButNothingIsPlayed()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents(13);
        await using InboundHarness harness = await InboundHarness.StartAsync(InboundKit.MapOf(section, section), RtpAudioCodec.Pcmu().Factory, jitterBuffer: null);
        List<byte[]> audio = InboundKit.EncodeTone(RtpAudioCodec.Pcmu().Factory, harness.Session.MediaMap.PrimaryFormat.EncodedFormat, 440, 25);

        await SendAudioThenComfortNoiseAsync(harness.Peer, audio, 40);
        await InboundKit.WaitUntilAsync(() => harness.Session.ReceivedRtpPackets == 25 + 10, $"Packets accepted: {harness.Session.ReceivedRtpPackets}.");

        Assert.Equal(25, harness.Sink.FrameCount);
        Assert.Equal(0, harness.Session.DroppedRtpPackets);
    }

    [Fact]
    public async Task Offerer_WhosePeerAnswersWithOtherPayloadTypeNumbers_DecodesAndSendsWithTheAnswersNumbers()
    {
        RtpAudioCodec l16 = RtpAudioCodec.L16(16000, payloadType: 96);
        SdpMediaSection offer = InboundKit.Section(
            [96, 101],
            [InboundKit.Map(96, "L16", 16000), InboundKit.Map(101, "telephone-event", 16000)],
            [new SdpFmtp { PayloadType = 101, Parameters = "0-15" }]);
        SdpMediaSection answer = InboundKit.Section(
            [98, 100],
            [InboundKit.Map(98, "L16", 16000), InboundKit.Map(100, "telephone-event", 16000)],
            [new SdpFmtp { PayloadType = 100, Parameters = "0-15" }]);
        RtpAudioMediaMap map = InboundKit.MapOf(offer, answer, RtpAudioNegotiationRole.Offerer);
        await using InboundHarness harness = await InboundHarness.StartAsync(map, l16.Factory, jitterBuffer: null);
        List<byte[]> audio = InboundKit.EncodeTone(l16.Factory, map.PrimaryFormat.EncodedFormat, 1000, 10);

        // The peer sends with its own numbers: 98 for audio, 100 for an event.
        for (int frame = 0; frame < 10; frame++)
        {
            harness.Peer.SendAudio(98, audio[frame], 320);
        }

        harness.Peer.Send(100, harness.Peer.Timestamp, InboundKit.Event(5, true, 1600));
        await InboundKit.WaitUntilAsync(() => harness.Sink.FrameCount == 10 && harness.Session.ReceivedRtpPackets == 11, $"Frames: {harness.Sink.FrameCount}.");
        Assert.Equal(0, harness.Session.UnknownPayloadPackets);
        short[] samples = harness.Sink.Snapshot().Samples;
        Assert.True(InboundKit.Goertzel(samples, 16000, 1000) > 100 * InboundKit.Goertzel(samples, 16000, 3000), "The renumbered audio did not decode.");

        // And the session sends with the answer's number.
        Assert.True(harness.Session.OutboundAudio!.TryWrite(Tone.Frame(harness.Session.OutboundAudio.PreferredFormat!.Value, 440, 0)));
        await harness.Peer.WaitForReceivedAsync(1, InboundKit.Timeout);
        Assert.Contains(harness.Peer.Received(), datagram => (datagram.Datagram[1] & 0x7F) == 98);
    }

    [Fact]
    public async Task SrtpReplayProtection_HoldsAcrossThePayloadTypeDemux()
    {
        SrtpProtectionMaterial material = InboundKit.Material();
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using InboundHarness harness = await InboundHarness.StartAsync(
            InboundKit.MapOf(section, section),
            RtpAudioCodec.Pcmu().Factory,
            jitterBuffer: null,
            keying: RtpKeying.Sdes(material),
            peerSrtp: InboundKit.Swap(material));
        List<byte[]> audio = InboundKit.EncodeTone(RtpAudioCodec.Pcmu().Factory, harness.Session.MediaMap.PrimaryFormat.EncodedFormat, 440, 10);

        var sent = new List<byte[]>();
        for (int frame = 0; frame < 10; frame++)
        {
            sent.Add(harness.Peer.SendAudio(0, audio[frame], 160));
            if (frame == 4)
            {
                sent.Add(harness.Peer.Send(101, harness.Peer.Timestamp, InboundKit.Event(1, true, 800)));
            }

            await Task.Delay(5);
        }

        await InboundKit.WaitUntilAsync(() => harness.Session.ReceivedRtpPackets == 11, $"Accepted: {harness.Session.ReceivedRtpPackets}.");
        await InboundKit.WaitUntilAsync(() => harness.Events.Count == 1, "The event was not reported.");

        // Replays of an audio packet and of the event packet share the SSRC's one replay window.
        harness.Peer.SendRaw(sent[2]);
        harness.Peer.SendRaw(sent[5]);
        harness.Peer.SendRaw(sent[8]);
        await InboundKit.WaitUntilAsync(() => harness.Session.DroppedRtpPackets == 3, $"Dropped: {harness.Session.DroppedRtpPackets}.");
        await Task.Delay(100);
        Assert.Equal(11, harness.Session.ReceivedRtpPackets);
        Assert.Equal(10, harness.Sink.FrameCount);
        Assert.Single(harness.Events);
    }

    private async Task RunOpusDigits(int eventClockRate)
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(
            new LibOpusOptions { LibraryPath = OpusLibrary.Path }, out LibOpusCodecProviderFactory? opus, out string? error), error);
        using (opus)
        {
            var codecs = new OpusCodecFactory(opus!);
            byte eventPayloadType = eventClockRate == 48000 ? (byte)110 : (byte)126;
            SdpMediaSection section = InboundKit.Section(
                [111, eventPayloadType],
                [InboundKit.Map(111, "opus", 48000, 2), InboundKit.Map(eventPayloadType, "telephone-event", eventClockRate)],
                [new SdpFmtp { PayloadType = 111, Parameters = "minptime=10;useinbandfec=1" }, new SdpFmtp { PayloadType = eventPayloadType, Parameters = "0-15" }]);
            RtpAudioMediaMap map = InboundKit.MapOf(section, section);
            await using InboundHarness harness = await InboundHarness.StartAsync(map, codecs, jitterBuffer: new RtpJitterBufferOptions());
            // More frames than the stream sends: Opus is stateful, and replaying the encoder's first packet after
            // its last would decode the encoder's start-up state mid-stream.
            List<byte[]> audio = InboundKit.EncodeTone(codecs, map.PrimaryFormat.EncodedFormat, 440, 100);

            await InboundKit.StreamWithDigitsAsync(harness.Peer, 111, audio, 960, eventPayloadType, eventClockRate, Digits, TimeSpan.FromMilliseconds(100), 25, 3, 25);
            await InboundKit.WaitUntilAsync(() => harness.Events.Count == Digits.Length, $"Digits received: {harness.Events.Count}.");
            await Task.Delay(300);

            AssertDigits(harness, TimeSpan.FromMilliseconds(100));
            RtpJitterBufferStatistics statistics = harness.Session.JitterBufferStatistics!.Value;
            output.WriteLine(statistics.ToString());
            Assert.Equal(0, statistics.Restarts);
            Assert.Equal(statistics.Underruns, statistics.ConcealedFrames);
            Assert.Equal(0, harness.Session.DroppedRtpPackets);
            Assert.Equal(0, harness.Session.UnknownPayloadPackets);
            Assert.True(harness.Sink.Snapshot().Frames.Skip(1).All(frame => (frame.Flags & AudioFrameFlags.Discontinuity) == 0), "A frame after the first was a discontinuity.");
            AssertOpusQuietOnlyInDigitSlots(harness);
        }
    }

    /// <summary>
    /// Every quiet run lies in a digit's gap: it starts inside a stretch of concealed frames (the slots the sender
    /// suppressed audio for) and ends within the first frame decoded after it. So the event packets neither reset nor
    /// recreated the decoder, and the audio between the digits plays without a gap.
    /// </summary>
    /// <remarks>
    /// The sender sends no audio for a digit's seven slots (five event packets and two repeated ends, 140 ms), and
    /// the audio timeline resumes after them. Playout fills the gap with the decoder's concealment, which for these
    /// SILK frames decays to zero within about two frames (silk_PLC attenuation), and libopus then ramps the first
    /// good frame up from the concealed level (silk_PLC_glue_frames). So each digit leaves one quiet run of roughly
    /// 110-125 ms that can reach into that first frame; a steady stream has none (MediaSessionOpusPlayoutTests). The
    /// concealment opening each gap continues the tone, which only the decoder that played before the gap can do: a
    /// decoder reset or recreated on the first event packet would conceal from empty state, in silence. A jitter
    /// buffer reset would flag a discontinuity.
    /// </remarks>
    private void AssertOpusQuietOnlyInDigitSlots(InboundHarness harness)
    {
        const int sampleRate = 48000;
        const int frameSamples = sampleRate / 50;
        (short[] samples, var frames) = harness.Sink.Snapshot();

        // From the first loud sample to the end of the last frame decoded from a packet: after the stream ends the
        // decoder's concealment fades out, which is not a gap in the stream.
        int first = Array.FindIndex(samples, sample => Math.Abs((int)sample) > 1000);
        var lastPacket = frames.Last(frame => frame.Recovery == AudioRecoveryKind.None);
        int last = lastPacket.Start + lastPacket.Length;

        // The concealed stretches: one per digit, seven frames each.
        var gaps = new List<(int Start, int End)>();
        foreach (var frame in frames.Where(frame => frame.Recovery == AudioRecoveryKind.PacketLossConcealment && frame.Start < last))
        {
            if (gaps.Count > 0 && gaps[^1].End == frame.Start)
            {
                gaps[^1] = (gaps[^1].Start, frame.Start + frame.Length);
            }
            else
            {
                gaps.Add((frame.Start, frame.Start + frame.Length));
            }
        }

        // One stretch per digit, of the seven frames the sender suppressed, or six: a buffer holding more delay than it wants takes a
        // frame out where nobody hears it, in a gap, and at most one per gap (it waits 200 ms between two). A loopback underrun next
        // to a gap can lengthen it; a stretch of less than six frames is such an underrun on its own.
        output.WriteLine($"{gaps.Count} concealed stretches: " + string.Join(", ", gaps.Select(gap => $"{gap.Start * 1000.0 / sampleRate:F0} ms +{(gap.End - gap.Start) * 1000.0 / sampleRate:F0} ms")));
        (int Start, int End)[] digitGaps = [.. gaps.Where(gap => gap.End - gap.Start >= 6 * frameSamples)];
        Assert.Equal(Digits.Length, digitGaps.Length);
        Assert.All(digitGaps, gap =>
        {
            int peak = 0;
            foreach (short sample in samples.AsSpan(gap.Start, frameSamples / 4))
            {
                peak = Math.Max(peak, Math.Abs((int)sample));
            }

            Assert.True(peak > 1000, $"The gap at {gap.Start * 1000.0 / sampleRate:F0} ms opens in silence (peak {peak}): the decoder lost its state.");
        });

        List<(int Start, int Length)> runs = MediaSessionOutboundDtmfTests.QuietRuns(samples.AsSpan(first, last - first), 200, 3, 0);
        (int Start, int Length)[] outside = [.. runs.Where(run =>
        {
            int start = first + run.Start;
            int end = start + run.Length;
            return !gaps.Any(gap => start >= gap.Start && end <= gap.End + frameSamples);
        })];
        output.WriteLine($"{runs.Count} quiet runs (unmerged), the longest {runs.Max(run => run.Length) * 1000.0 / sampleRate:F1} ms; {outside.Length} outside the gaps.");
        Assert.True(
            outside.Length == 0,
            "Quiet outside every gap: " + string.Join(", ", outside.Take(5).Select(run => $"{(first + run.Start) * 1000.0 / sampleRate:F1} ms +{run.Length * 1000.0 / sampleRate:F1} ms")));
    }

    private void AssertDigits(InboundHarness harness, TimeSpan tone)
    {
        RtpTelephoneEventObservation[] events = [.. harness.Events];
        string received = new([.. events.Select(observation => observation.Code switch { 10 => '*', 11 => '#', _ => (char)('0' + observation.Code) })]);
        Assert.Equal(Digits, received);
        foreach (RtpTelephoneEventObservation observation in events)
        {
            output.WriteLine($"{observation.Code}: {observation.Duration.TotalMilliseconds} ms, end {observation.EndSeen}");
            Assert.True(observation.EndSeen);
            Assert.InRange(observation.Duration, tone - TimeSpan.FromMilliseconds(20), tone + TimeSpan.FromMilliseconds(20));
        }

        for (int i = 1; i < events.Length; i++)
        {
            Assert.True(events[i].StartedAt > events[i - 1].StartedAt, "Digits were reported out of order.");
        }
    }

    private void AssertContinuous(InboundHarness harness, int sampleRate)
    {
        RtpJitterBufferStatistics statistics = harness.Session.JitterBufferStatistics!.Value;
        output.WriteLine(statistics.ToString());
        Assert.Equal(0, statistics.Restarts);

        // No packet was declared lost: every loss step is an underrun stretch, and on loopback there are none to speak of.
        Assert.Equal(statistics.Underruns, statistics.ConcealedFrames);
        Assert.Equal(0, harness.Session.DroppedRtpPackets);
        Assert.Equal(0, harness.Session.UnknownPayloadPackets);

        (short[] samples, var frames) = harness.Sink.Snapshot();
        Assert.True(frames.Skip(1).All(frame => (frame.Flags & AudioFrameFlags.Discontinuity) == 0), "A frame after the first was a discontinuity.");

        // The tone plays without gaps except where the sender suppressed audio for a digit: at most one quiet run per digit.
        int first = Array.FindIndex(samples, sample => Math.Abs((int)sample) > 1000);
        int last = Array.FindLastIndex(samples, sample => Math.Abs((int)sample) > 1000);
        int runs = InboundKit.CountSilentRuns(samples.AsSpan(first, last - first), 200, 3, sampleRate / 25);
        output.WriteLine($"{runs} quiet runs in {(last - first) / (double)sampleRate:F2} s.");
        Assert.InRange(runs, 0, Digits.Length);
    }

    private static async Task SendAudioThenComfortNoiseAsync(RawRtpPeer peer, List<byte[]> audio, byte level)
    {
        using var pacer = new InboundKit.Pacer();
        for (int frame = 0; frame < audio.Count; frame++)
        {
            await pacer.NextAsync();
            peer.SendAudio(0, audio[frame], 160, marker: frame == 0);
        }

        // RFC 3389: a comfort-noise packet starts the silence and refreshes it every 100 ms; the timestamps follow the
        // audio clock.
        for (int i = 0; i < 10; i++)
        {
            peer.SendAudio(13, [level], 800, marker: false);
            for (int tick = 0; tick < 5; tick++)
            {
                await pacer.NextAsync();
            }
        }
    }
}

/// <summary>A session on loopback UDP fed by a <see cref="RawRtpPeer"/>, collecting its decoded audio and RFC 4733 events.</summary>
internal sealed class InboundHarness : IAsyncDisposable
{
    private InboundHarness(MediaSession session, RawRtpPeer peer, CollectingFrameSink sink, IDatagramPath path, List<RtpTelephoneEventObservation> events)
    {
        Session = session;
        Peer = peer;
        Sink = sink;
        Path = path;
        EventsList = events;
    }

    public MediaSession Session { get; }

    public RawRtpPeer Peer { get; }

    public CollectingFrameSink Sink { get; }

    public IDatagramPath Path { get; }

    public IReadOnlyList<RtpTelephoneEventObservation> Events
    {
        get
        {
            lock (EventsList)
            {
                return [.. EventsList];
            }
        }
    }

    private List<RtpTelephoneEventObservation> EventsList { get; }

    public static async Task<InboundHarness> StartAsync(
        RtpAudioMediaMap map,
        IAudioCodecFactory codecs,
        RtpJitterBufferOptions? jitterBuffer,
        RtpKeying? keying = null,
        SrtpProtectionMaterial? peerSrtp = null)
    {
        var peer = new RawRtpPeer(srtp: peerSrtp);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        IDatagramPath path = new UdpDatagramPath(socket, peer.LocalEndPoint);
        peer.Destination = (IPEndPoint)socket.LocalEndPoint!;
        var sink = new CollectingFrameSink();
        var events = new List<RtpTelephoneEventObservation>();
        MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            Keying = keying ?? RtpKeying.None,
            MediaMap = map,
            Codecs = codecs,
            InboundAudioSink = sink,
            JitterBuffer = jitterBuffer,
            RtcpInterval = TimeSpan.FromMilliseconds(500),
            TelephoneEventReceived = observation =>
            {
                lock (events)
                {
                    events.Add(observation);
                }
            }
        }).AsTask().WaitAsync(InboundKit.Timeout);
        return new InboundHarness(session, peer, sink, path, events);
    }

    public async ValueTask DisposeAsync()
    {
        await Session.DisposeAsync();
        await Path.DisposeAsync();
        await Peer.DisposeAsync();
    }
}
