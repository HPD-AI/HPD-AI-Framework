#nullable enable

using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using HPD.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// The session's RFC 4733 sender and in-band fallback (design T-S5 2.6, 3.3, 4): digits mid-stream both ways without
/// interrupting audio, the packet sequence on the wire, long-event segments, mixed clocks, suppression and interleaving,
/// cancellation, dispose, direction changes, concurrency, and in-band tones on G.711.
/// </summary>
[Collection(RealtimeTimingCollection.Name)]
public sealed class MediaSessionOutboundDtmfTests(ITestOutputHelper output)
{
    private const string Digits = "1234#*0";
    private static readonly TimeSpan Tone100 = TimeSpan.FromMilliseconds(100);

    // A floor above the loopback scheduling jitter (timer ticks up to ~40 ms apart), so the buffer never plays out
    // silence while a packet is merely late and every quiet stretch in the output is a digit's slots.
    private static readonly RtpJitterBufferOptions SteadyJitterBuffer = new() { MinDelay = TimeSpan.FromMilliseconds(60) };

    [Fact]
    public async Task Rfc4733MidStream_BothWays_Pcmu_WithJitterBuffer_DoesNotInterruptAudio()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using OutboundPair pair = await OutboundPair.StartAsync(
            InboundKit.MapOf(section, section),
            RtpAudioCodec.Pcmu().Factory,
            spec => spec.JitterBuffer = SteadyJitterBuffer,
            spec => spec.JitterBuffer = SteadyJitterBuffer);

        await StreamWithDigitsBothWaysAsync(pair, seconds: 5);

        AssertDigitsAndContinuity(pair.Answerer, 8000);
        AssertDigitsAndContinuity(pair.Offerer, 8000);
    }

    [OpusFact]
    public async Task Rfc4733MidStream_BothWays_OpusWithTelephoneEvent48000_DoesNotInterruptAudio()
    {
        using LibOpusCodecProviderFactory opus = CreateOpus();
        var codecs = new OpusCodecFactory(opus);
        RtpAudioMediaMap map = InboundKit.MapOf(OpusSection(110, 48000), OpusSection(110, 48000));
        Assert.Equal(48000, map.SendTelephoneEvent!.Value.ClockRate);
        await using OutboundPair pair = await OutboundPair.StartAsync(
            map,
            codecs,
            spec => spec.JitterBuffer = SteadyJitterBuffer,
            spec => spec.JitterBuffer = SteadyJitterBuffer);

        await StreamWithDigitsBothWaysAsync(pair, seconds: 5);

        AssertDigitsAndContinuity(pair.Answerer, 48000);
        AssertDigitsAndContinuity(pair.Offerer, 48000);
    }

    [OpusFact]
    public async Task MixedClockSender_OpusWithTelephoneEvent8000_SuppressesAudioEvenWhenAskedToInterleave()
    {
        using LibOpusCodecProviderFactory opus = CreateOpus();
        var codecs = new OpusCodecFactory(opus);
        RtpAudioMediaMap map = InboundKit.MapOf(OpusSection(126, 8000), OpusSection(126, 8000));
        Assert.Equal(8000, map.SendTelephoneEvent!.Value.ClockRate);
        await using OutboundPair pair = await OutboundPair.StartAsync(
            map,
            codecs,
            spec => spec.Dtmf = new RtpDtmfOptions { SuppressAudioDuringEvents = false });

        Task stream = Tone.StreamAsync(pair.Offerer.Session.OutboundAudio!, 440, 100);
        await Task.Delay(600);
        await pair.Offerer.Session.SendDtmfAsync(Parse("19"), Tone100);
        await stream;
        await InboundKit.WaitUntilAsync(() => pair.Answerer.Events.Length == 2, $"Digits: {pair.Answerer.Digits}.");

        Assert.Equal("19", pair.Answerer.Digits);
        foreach (RtpTelephoneEventObservation observation in pair.Answerer.Events)
        {
            Assert.True(observation.EndSeen);
            Assert.InRange(observation.Duration, Tone100 - TimeSpan.FromMilliseconds(20), Tone100 + TimeSpan.FromMilliseconds(20));
        }

        WirePacket[] wire = pair.Answerer.Received.Packets();
        foreach (byte code in new byte[] { 1, 9 })
        {
            int first = Array.FindIndex(wire, packet => packet.PayloadType == 126 && packet.Event.Event == code);
            int last = Array.FindLastIndex(wire, packet => packet.PayloadType == 126 && packet.Event.Event == code);
            Assert.DoesNotContain(wire[first..last], packet => packet.PayloadType == 111);

            // Durations count in the 8 kHz event clock; the timestamp and the timeline after the event in the 48 kHz audio clock.
            Assert.Equal(160, wire[first].Event.Duration);
            Assert.Equal(800, wire[last].Event.Duration);
            int slots = last - first + 1;
            WirePacket nextAudio = wire[(last + 1)..].First(packet => packet.PayloadType == 111);
            Assert.Equal(unchecked(wire[first].Timestamp + (uint)(slots * 960)), nextAudio.Timestamp);
            Assert.False(nextAudio.Marker);
        }
    }

    [Fact]
    public async Task InterleavingWithMatchingClocks_KeepsAudioFlowingBesideTheEvents()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using OutboundPair pair = await OutboundPair.StartAsync(
            InboundKit.MapOf(section, section),
            RtpAudioCodec.Pcmu().Factory,
            spec => spec.Dtmf = new RtpDtmfOptions { SuppressAudioDuringEvents = false });

        Task stream = Tone.StreamAsync(pair.Offerer.Session.OutboundAudio!, 440, 75);
        await Task.Delay(400);
        await pair.Offerer.Session.SendDtmfAsync(Parse("7"), Tone100);
        await stream;
        await InboundKit.WaitUntilAsync(() => pair.Answerer.Events.Length == 1, "The digit did not arrive.");

        WirePacket[] wire = pair.Answerer.Received.Packets();
        int first = Array.FindIndex(wire, packet => packet.PayloadType == 101);
        int last = Array.FindLastIndex(wire, packet => packet.PayloadType == 101);
        WirePacket[] audioDuring = [.. wire[first..last].Where(packet => packet.PayloadType == 0)];
        output.WriteLine($"{audioDuring.Length} audio packets during the event.");
        Assert.True(audioDuring.Length >= 4, $"Only {audioDuring.Length} audio packets interleaved.");

        // The audio timeline is untouched by the event: every audio packet advances by one frame, unless it starts a
        // talkspurt (a producer stall beyond 30 ms on a loaded machine), which carries a marker.
        WirePacket[] audio = pair.Answerer.Received.Of(0);
        for (int i = 1; i < audio.Length; i++)
        {
            Assert.True(audio[i].Marker || unchecked(audio[i].Timestamp - audio[i - 1].Timestamp) == 160u, $"Audio packet {i} jumped without a marker.");
        }

        Assert.Equal(0, pair.Offerer.Session.SuppressedOutboundFrames);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneDigit_OnTheWire_FollowsRfc4733ByteForByte_AndTheTimelineContinuesAfterIt(bool paced)
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using SessionToPeer harness = await SessionToPeer.StartAsync(
            InboundKit.MapOf(section, section),
            RtpAudioCodec.Pcmu().Factory,
            spec => spec.Scheduling = paced ? new AudioSendScheduling() : null);
        Assert.True(harness.Session.CanSendDtmf);

        await harness.Session.SendDtmfAsync(new[] { DtmfDigit.Five }, Tone100);
        AudioFormat pcm = harness.Session.OutboundAudio!.PreferredFormat!.Value;
        Assert.True(harness.Session.OutboundAudio.TryWrite(Tone.Frame(pcm, 440, 0)));
        await harness.WaitForAsync(packets => packets.Length == 8, "The digit and the audio frame did not arrive.");

        WirePacket[] packets = harness.Packets;
        WirePacket[] events = [.. packets.Where(packet => packet.PayloadType == 101)];
        Assert.Equal(7, events.Length);

        // pjmedia stream.c:894-926 / libre telev.c:282-341: marker and one packet time on the first packet, a packet time
        // more each slot until the tone's 800 units, then three end packets with the final duration.
        Assert.Equal(new byte[] { 5, 0x0A, 0x00, 0xA0 }, events[0].Payload);
        Assert.Equal([160, 320, 480, 640, 800, 800, 800], events.Select(packet => (int)packet.Event.Duration));
        Assert.Equal([false, false, false, false, true, true, true], events.Select(packet => packet.Event.End));
        Assert.Equal([true, false, false, false, false, false, false], events.Select(packet => packet.Marker));
        Assert.All(events, packet => Assert.Equal(events[0].Timestamp, packet.Timestamp));
        Assert.All(events, packet => Assert.Equal(10, packet.Event.Volume));
        for (int i = 1; i < packets.Length; i++)
        {
            Assert.Equal(unchecked((ushort)(packets[0].Sequence + i)), packets[i].Sequence);
        }

        // One packet time apart, end packets included (decision 4).
        for (int i = 1; i < events.Length; i++)
        {
            double gap = events[i].MillisecondsSince(events[i - 1]);
            output.WriteLine($"Slot {i}: {gap:F1} ms.");
            Assert.InRange(gap, 8, 45);
        }

        // The timeline continues after the seven slots, without a marker.
        WirePacket audio = packets[7];
        Assert.Equal(0, audio.PayloadType);
        Assert.Equal(unchecked(events[0].Timestamp + (7 * 160)), audio.Timestamp);
        Assert.False(audio.Marker);
    }

    [Fact]
    public async Task TwoSecondToneAt48Kilohertz_ContinuesInANewSegmentAfter0xFFFF()
    {
        RtpAudioCodec l16 = RtpAudioCodec.L16(48000, payloadType: 96);
        SdpMediaSection section = InboundKit.Section(
            [96, 101],
            [InboundKit.Map(96, "L16", 48000), InboundKit.Map(101, "telephone-event", 48000)],
            [new SdpFmtp { PayloadType = 101, Parameters = "0-15" }]);
        await using OutboundPair pair = await OutboundPair.StartAsync(InboundKit.MapOf(section, section), l16.Factory);

        // The send completes once its last end packet is sent; the receiver reports the digit at the first end packet,
        // so the test waits for all three to arrive rather than reading what arrived by the report.
        await pair.Offerer.Session.SendDtmfAsync(new[] { DtmfDigit.Pound }, TimeSpan.FromSeconds(2));
        await InboundKit.WaitUntilAsync(() => pair.Answerer.Events.Length == 1, "The long digit was not reported.");
        await InboundKit.WaitUntilAsync(() => pair.Answerer.Received.Of(101).Count(packet => packet.Event.End) >= 3, "The end packets did not all arrive.");

        WirePacket[] events = pair.Answerer.Received.Of(101);
        uint start = events[0].Timestamp;
        int step = events[0].Event.Duration;
        output.WriteLine($"{events.Length} packets, packet time {step} units.");
        Assert.True(events[0].Marker);
        int full = Array.FindIndex(events, packet => packet.Event.Duration == ushort.MaxValue);
        Assert.True(full > 0, "No packet reported a full segment.");
        Assert.All(events[..(full + 1)], packet => Assert.Equal(start, packet.Timestamp));

        // RFC 4733 section 2.5.1.3: the next segment starts at start + 0xFFFF, without a marker.
        WirePacket next = events[full + 1];
        Assert.Equal(unchecked(start + ushort.MaxValue), next.Timestamp);
        Assert.False(next.Marker);
        Assert.Equal(((full + 2) * step) - ushort.MaxValue, next.Event.Duration);
        WirePacket[] ends = [.. events.Where(packet => packet.Event.End)];
        Assert.Equal(3, ends.Length);
        Assert.All(ends, packet => Assert.Equal(96000 - ushort.MaxValue, packet.Event.Duration));
        Assert.All(ends, packet => Assert.Equal(unchecked(start + ushort.MaxValue), packet.Timestamp));
        Assert.All(events[1..], packet => Assert.False(packet.Marker));

        RtpTelephoneEventObservation observed = pair.Answerer.Events[0];
        Assert.True(observed.EndSeen);
        Assert.InRange(observed.Duration, TimeSpan.FromMilliseconds(1980), TimeSpan.FromMilliseconds(2020));
    }

    [Fact]
    public async Task Cancellation_LetsTheDigitInProgressFinish_AndDropsTheRest()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using OutboundPair pair = await OutboundPair.StartAsync(InboundKit.MapOf(section, section), RtpAudioCodec.Pcmu().Factory);
        using var cancel = new CancellationTokenSource();

        Task sending = pair.Offerer.Session.SendDtmfAsync(Parse("123"), Tone100, cancel.Token).AsTask();
        await InboundKit.WaitUntilAsync(() => pair.Answerer.Received.Of(101).Length >= 2, "The first digit did not start.");
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        await Task.Delay(400);

        Assert.Equal("1", pair.Answerer.Digits);
        Assert.True(pair.Answerer.Events[0].EndSeen);
        WirePacket[] events = pair.Answerer.Received.Of(101);
        Assert.All(events, packet => Assert.Equal(1, packet.Event.Event));
        Assert.Equal(3, events.Count(packet => packet.Event.End));

        // A token cancelled before the call sends nothing.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pair.Offerer.Session.SendDtmfAsync(Parse("9"), Tone100, cancel.Token).AsTask());
        await Task.Delay(100);
        Assert.Equal(events.Length, pair.Answerer.Received.Of(101).Length);
    }

    [Fact]
    public async Task Dispose_MidDigit_SendsTheEndPacketsAtOnce_AndFailsTheCall()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using SessionToPeer harness = await SessionToPeer.StartAsync(InboundKit.MapOf(section, section), RtpAudioCodec.Pcmu().Factory);

        Task sending = harness.Session.SendDtmfAsync(new[] { DtmfDigit.One }, TimeSpan.FromSeconds(2)).AsTask();
        await harness.WaitForAsync(packets => packets.Length >= 6, "The digit did not start.");
        await harness.Session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => sending);
        await harness.WaitForAsync(packets => packets.Count(packet => packet.PayloadType == 101 && packet.Event.End) == 3, "The end packets did not arrive.", TimeSpan.FromSeconds(5));

        WirePacket[] events = harness.Of(101);
        WirePacket[] ends = events[^3..];
        WirePacket lastGrowing = events[^4];
        Assert.False(lastGrowing.Event.End);
        Assert.All(ends, packet => Assert.True(packet.Event.End));

        // pjmedia forced_last: the duration already reported, sent back to back.
        Assert.All(ends, packet => Assert.Equal(lastGrowing.Event.Duration, packet.Event.Duration));
        Assert.All(ends, packet => Assert.Equal(lastGrowing.Timestamp, packet.Timestamp));
        Assert.True(ends[2].MillisecondsSince(ends[0]) < 15, $"The end packets took {ends[2].MillisecondsSince(ends[0]):F1} ms.");
        Assert.False(harness.Session.CanSendDtmf);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => harness.Session.SendDtmfAsync(Parse("1"), Tone100).AsTask());
    }

    [Fact]
    public async Task DirectionChangeToNotSending_EndsTheDigitAtOnce()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        RtpAudioMediaMap map = InboundKit.MapOf(section, section);
        await using SessionToPeer harness = await SessionToPeer.StartAsync(map, RtpAudioCodec.Pcmu().Factory);

        Task sending = harness.Session.SendDtmfAsync(Parse("12"), TimeSpan.FromSeconds(1)).AsTask();
        await harness.WaitForAsync(packets => packets.Length >= 4, "The digit did not start.");
        Assert.True(harness.Session.UpdateMediaMap(InboundKit.MapOf(section, section, direction: SdpMediaDirection.RecvOnly, previous: map)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sending);
        await harness.WaitForAsync(packets => packets.Count(packet => packet.Event.End) == 3, "The end packets did not arrive.");

        Assert.All(harness.Packets, packet => Assert.Equal(1, packet.Event.Event));
        Assert.False(harness.Session.CanSendDtmf);
        await Assert.ThrowsAsync<NotSupportedException>(() => harness.Session.SendDtmfAsync(Parse("3"), Tone100).AsTask());
    }

    [Fact]
    public async Task ClearAsync_DoesNotCancelADigit()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using SessionToPeer harness = await SessionToPeer.StartAsync(InboundKit.MapOf(section, section), RtpAudioCodec.Pcmu().Factory);

        Task sending = harness.Session.SendDtmfAsync(Parse("4"), Tone100).AsTask();
        await harness.WaitForAsync(packets => packets.Length >= 1, "The digit did not start.");
        await harness.Session.OutboundAudio!.ClearAsync();
        await sending;
        await harness.WaitForAsync(packets => packets.Length >= 7, "The digit's packets did not all arrive.");
        await Task.Delay(50);

        Assert.Equal(7, harness.Of(101).Length);
        Assert.Equal(3, harness.Of(101).Count(packet => packet.Event.End));
    }

    [Fact]
    public async Task ConcurrentCalls_GoOutOneAtATime_InCallOrder()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using OutboundPair pair = await OutboundPair.StartAsync(InboundKit.MapOf(section, section), RtpAudioCodec.Pcmu().Factory);

        Task first = pair.Offerer.Session.SendDtmfAsync(Parse("12"), TimeSpan.FromMilliseconds(60)).AsTask();
        Task second = pair.Offerer.Session.SendDtmfAsync(Parse("34"), TimeSpan.FromMilliseconds(60)).AsTask();
        Task third = pair.Offerer.Session.SendDtmfAsync(Parse("*#"), TimeSpan.FromMilliseconds(60)).AsTask();
        await Task.WhenAll(first, second, third).WaitAsync(InboundKit.Timeout);
        await InboundKit.WaitUntilAsync(() => pair.Answerer.Events.Length == 6, $"Digits: {pair.Answerer.Digits}.");

        Assert.Equal("1234*#", pair.Answerer.Digits);

        // Each digit's packets are contiguous: no interleaving between calls.
        WirePacket[] events = pair.Answerer.Received.Of(101);
        int changes = 0;
        for (int i = 1; i < events.Length; i++)
        {
            changes += events[i].Event.Event != events[i - 1].Event.Event ? 1 : 0;
        }

        Assert.Equal(5, changes);
    }

    [Fact]
    public async Task Unpaced_AudioWrittenDuringADigit_IsDroppedAndCounted()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using OutboundPair pair = await OutboundPair.StartAsync(
            InboundKit.MapOf(section, section),
            RtpAudioCodec.Pcmu().Factory,
            spec => spec.Scheduling = null);

        Task stream = Tone.StreamAsync(pair.Offerer.Session.OutboundAudio!, 440, 50);
        await Task.Delay(300);
        await pair.Offerer.Session.SendDtmfAsync(Parse("8"), Tone100);
        await stream;
        await InboundKit.WaitUntilAsync(() => pair.Answerer.Events.Length == 1, "The digit did not arrive.");

        output.WriteLine($"{pair.Offerer.Session.SuppressedOutboundFrames} frames suppressed.");
        Assert.InRange(pair.Offerer.Session.SuppressedOutboundFrames, 4, 9);
        WirePacket[] wire = pair.Answerer.Received.Packets();
        int first = Array.FindIndex(wire, packet => packet.PayloadType == 101);
        int last = Array.FindLastIndex(wire, packet => packet.PayloadType == 101);
        Assert.DoesNotContain(wire[first..last], packet => packet.PayloadType == 0);
        Assert.Equal("8", pair.Answerer.Digits);
    }

    [Fact]
    public async Task InBandFallback_OnPcmuWithoutTelephoneEvent_SendsToneThatTheDetectorDecodes()
    {
        SdpMediaSection section = InboundKit.Section([0], [InboundKit.Map(0, "PCMU", 8000)]);
        RtpAudioMediaMap map = InboundKit.MapOf(section, section);
        Assert.Null(map.SendTelephoneEvent);
        await using OutboundPair pair = await OutboundPair.StartAsync(map, RtpAudioCodec.Pcmu().Factory);
        Assert.True(pair.Offerer.Session.CanSendDtmf);

        Task stream = Tone.StreamAsync(pair.Offerer.Session.OutboundAudio!, 440, 100);
        await Task.Delay(300);
        await pair.Offerer.Session.SendDtmfAsync(Parse("159#"), Tone100);
        await stream;
        await Task.Delay(300);

        Assert.All(pair.Answerer.Received.Packets(), packet => Assert.Equal(0, packet.PayloadType));
        Assert.Equal("159#", Detect(pair.Answerer.Sink.Snapshot().Samples, 8000));
    }

    [Fact]
    public async Task InBandMode_SendsTonesEvenWithTelephoneEventNegotiated()
    {
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using OutboundPair pair = await OutboundPair.StartAsync(
            InboundKit.MapOf(section, section),
            RtpAudioCodec.Pcmu().Factory,
            spec => spec.Dtmf = new RtpDtmfOptions { Mode = RtpDtmfMode.InBand });

        await pair.Offerer.Session.SendDtmfAsync(Parse("2580"), TimeSpan.FromMilliseconds(80));
        await Task.Delay(300);

        Assert.Empty(pair.Answerer.Received.Of(101));
        Assert.Empty(pair.Answerer.Events);
        Assert.Equal("2580", Detect(pair.Answerer.Sink.Snapshot().Samples, 8000));
    }

    [Fact]
    public async Task CanSendDtmf_FollowsTheModeAndWhatIsNegotiated()
    {
        SdpMediaSection withEvents = InboundKit.PcmuWithEvents();
        SdpMediaSection plain = InboundKit.Section([0], [InboundKit.Map(0, "PCMU", 8000)]);
        IAudioCodecFactory pcmu = RtpAudioCodec.Pcmu().Factory;

        await using (SessionToPeer off = await SessionToPeer.StartAsync(InboundKit.MapOf(withEvents, withEvents), pcmu, spec => spec.Dtmf = new RtpDtmfOptions { Mode = RtpDtmfMode.Off }))
        {
            Assert.False(off.Session.CanSendDtmf);
            await Assert.ThrowsAsync<NotSupportedException>(() => off.Session.SendDtmfAsync(Parse("1"), Tone100).AsTask());
        }

        await using (SessionToPeer rfcOnly = await SessionToPeer.StartAsync(InboundKit.MapOf(plain, plain), pcmu, spec => spec.Dtmf = new RtpDtmfOptions { Mode = RtpDtmfMode.Rfc4733 }))
        {
            Assert.False(rfcOnly.Session.CanSendDtmf);
        }

        await using (SessionToPeer receiveOnly = await SessionToPeer.StartAsync(InboundKit.MapOf(withEvents, withEvents, direction: SdpMediaDirection.RecvOnly), pcmu))
        {
            Assert.False(receiveOnly.Session.CanSendDtmf);
        }

        await using (SessionToPeer harness = await SessionToPeer.StartAsync(InboundKit.MapOf(withEvents, withEvents), pcmu))
        {
            await Assert.ThrowsAsync<ArgumentException>(() => harness.Session.SendDtmfAsync(ReadOnlyMemory<DtmfDigit>.Empty, Tone100).AsTask());
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => harness.Session.SendDtmfAsync(new[] { (DtmfDigit)16 }, Tone100).AsTask());
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => harness.Session.SendDtmfAsync(Parse("1"), TimeSpan.FromMilliseconds(5)).AsTask());
        }
    }

    [OpusFact]
    public async Task CanSendDtmf_IsFalseOnOpusWithoutTelephoneEvent()
    {
        using LibOpusCodecProviderFactory opus = CreateOpus();
        SdpMediaSection section = InboundKit.Section(
            [111],
            [InboundKit.Map(111, "opus", 48000, 2)],
            [new SdpFmtp { PayloadType = 111, Parameters = "minptime=10;useinbandfec=1" }]);
        await using SessionToPeer harness = await SessionToPeer.StartAsync(InboundKit.MapOf(section, section), new OpusCodecFactory(opus));
        Assert.False(harness.Session.CanSendDtmf);
    }

    /// <summary>Runs of near-silence (|x| below the threshold) longer than <paramref name="minimumRun"/> samples, merging runs closer than <paramref name="mergeWithin"/>.</summary>
    internal static List<(int Start, int Length)> QuietRuns(ReadOnlySpan<short> samples, int threshold, int minimumRun, int mergeWithin)
    {
        var runs = new List<(int Start, int Length)>();
        int run = 0;
        for (int i = 0; i <= samples.Length; i++)
        {
            if (i < samples.Length && Math.Abs((int)samples[i]) < threshold)
            {
                run++;
                continue;
            }

            if (run > minimumRun)
            {
                int start = i - run;
                if (runs.Count > 0 && start - (runs[^1].Start + runs[^1].Length) <= mergeWithin)
                {
                    runs[^1] = (runs[^1].Start, i - runs[^1].Start);
                }
                else
                {
                    runs.Add((start, run));
                }
            }

            run = 0;
        }

        return runs;
    }

    internal static DtmfDigit[] Parse(string digits) =>
        [.. digits.Select(c => DtmfDigits.TryParse(c, out DtmfDigit digit) ? digit : throw new ArgumentException(c.ToString()))];

    internal static string Detect(short[] samples, int sampleRate)
    {
        var detector = new DtmfToneDetector(sampleRate);
        var found = new List<DtmfEvent>();
        detector.Process(samples, DateTimeOffset.UnixEpoch, found.Add);
        detector.Flush(found.Add);
        return new string([.. found.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit))]);
    }

    private static LibOpusCodecProviderFactory CreateOpus()
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = OpusLibrary.Path }, out LibOpusCodecProviderFactory? opus, out string? error), error);
        return opus!;
    }

    private static SdpMediaSection OpusSection(byte eventPayloadType, int eventClockRate) => InboundKit.Section(
        [111, eventPayloadType],
        [InboundKit.Map(111, "opus", 48000, 2), InboundKit.Map(eventPayloadType, "telephone-event", eventClockRate)],
        [new SdpFmtp { PayloadType = 111, Parameters = "minptime=10;useinbandfec=1" }, new SdpFmtp { PayloadType = eventPayloadType, Parameters = "0-15" }]);

    private static async Task StreamWithDigitsBothWaysAsync(OutboundPair pair, int seconds)
    {
        Task forward = Tone.StreamAsync(pair.Offerer.Session.OutboundAudio!, 440, seconds * 50);
        Task backward = Tone.StreamAsync(pair.Answerer.Session.OutboundAudio!, 440, seconds * 50);
        await Task.Delay(1000);
        await Task.WhenAll(
            pair.Offerer.Session.SendDtmfAsync(Parse(Digits), Tone100).AsTask(),
            pair.Answerer.Session.SendDtmfAsync(Parse(Digits), Tone100).AsTask());
        await Task.WhenAll(forward, backward);
        await pair.Offerer.Session.OutboundAudio!.FlushAsync();
        await pair.Answerer.Session.OutboundAudio!.FlushAsync();
        await InboundKit.WaitUntilAsync(
            () => pair.Answerer.Events.Length == Digits.Length && pair.Offerer.Events.Length == Digits.Length,
            $"Digits: {pair.Answerer.Digits} and {pair.Offerer.Digits}.");
        await Task.Delay(400);
    }

    private void AssertDigitsAndContinuity(Side receiver, int sampleRate)
    {
        Assert.Equal(Digits, receiver.Digits);
        RtpTelephoneEventObservation[] events = receiver.Events;
        foreach (RtpTelephoneEventObservation observation in events)
        {
            output.WriteLine($"{observation.Code}: {observation.Duration.TotalMilliseconds} ms");
            Assert.True(observation.EndSeen);
            Assert.InRange(observation.Duration, Tone100 - TimeSpan.FromMilliseconds(20), Tone100 + TimeSpan.FromMilliseconds(20));
        }

        RtpJitterBufferStatistics statistics = receiver.Session.JitterBufferStatistics!.Value;
        output.WriteLine(statistics.ToString());
        Assert.Equal(0, statistics.Restarts);

        // No packet was declared lost: every loss step is an underrun stretch.
        Assert.Equal(statistics.Underruns, statistics.ConcealedFrames);
        Assert.Equal(0, receiver.Session.DroppedRtpPackets);
        Assert.Equal(0, receiver.Session.UnknownPayloadPackets);

        (short[] samples, var frames) = receiver.Sink.Snapshot();
        Assert.True(frames.Skip(1).All(frame => (frame.Flags & AudioFrameFlags.Discontinuity) == 0), "A frame after the first was a discontinuity.");

        // Outside the slots the digits took, the tone has no near-zero run longer than one sample (at 8 kHz; the
        // same duration at higher rates): at most one quiet stretch per digit. The window covers the stream from
        // 200 ms in to 4 s in (the digits start at 1 s and take about 1.3 s), away from the stream's start and end;
        // runs closer than 60 ms belong to the same digit's slots.
        int first = Array.FindIndex(samples, sample => Math.Abs((int)sample) > 1000) + (sampleRate / 5);
        int last = Math.Min(samples.Length, first + (int)(3.8 * sampleRate));
        List<(int Start, int Length)> runs = QuietRuns(samples.AsSpan(first, last - first), 200, sampleRate / 8000, sampleRate * 60 / 1000);
        output.WriteLine($"{runs.Count} quiet runs in {(last - first) / (double)sampleRate:F2} s: " +
            string.Join(", ", runs.Select(run => $"{(first + run.Start) * 1000.0 / sampleRate:F0} ms +{run.Length * 1000.0 / sampleRate:F1} ms")));
        Assert.InRange(runs.Count, 0, Digits.Length);

        // And all the quiet together is no more than the digits' slots: seven slots of 20 ms each, plus one of slack.
        double quiet = QuietRuns(samples.AsSpan(first, last - first), 200, sampleRate / 8000, 0).Sum(run => run.Length) * 1000.0 / sampleRate;
        output.WriteLine($"{quiet:F0} ms quiet in all.");
        Assert.InRange(quiet, 0, Digits.Length * 8 * 20);
    }
}
