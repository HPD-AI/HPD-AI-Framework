#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// Playback progress over RTP (<see cref="AudioPlaybackAccuracy.Sent"/>): the played position is exactly the written audio
/// the session handed to the network, idle fill never counts, a mark is reached when its packet is sent, a clear reports
/// the exact sent position, and the timeline survives session replacement. Two plain-RTP sessions over loopback UDP;
/// every packet sent arrives, so the peer's count checks the sender's.
/// </summary>
public sealed class RtpPlaybackProgressTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);
    private static readonly AudioFormat Pcm8k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };

    [Fact]
    public async Task Paced_PlayedIsTheAudioSent_ToTheFrame()
    {
        await using var pair = await Pair.StartAsync(paced: true);
        IAudioPlaybackTracker tracker = pair.Tracker;
        Assert.Equal(AudioPlaybackAccuracy.Sent, tracker.PlaybackAccuracy);

        for (int i = 0; i < 50; i++)
        {
            Assert.True(pair.Sender.OutboundAudio!.TryWrite(Tone(i)));
        }

        tracker.GetPlaybackPosition(out TimeSpan played, out TimeSpan written);
        Assert.Equal(Frame * 50, written);
        Assert.True(played < Frame * 10, $"{played} played at once; the pacer sends in real time.");

        // Midway, what was sent is what arrived (loopback loses nothing), to the packet.
        await Task.Delay(400);
        await AssertSentMatchesReceivedAsync(pair);

        await WaitUntilAsync(() => pair.Peer.ReceivedRtpPackets == 50);
        tracker.GetPlaybackPosition(out played, out written);
        Assert.Equal(Frame * 50, played);
        Assert.Equal(played, written);
    }

    [Fact]
    public async Task IdleFill_NeverCounts_AndAPaddedPacketCountsOnlyItsWrittenPart()
    {
        await using var pair = await Pair.StartAsync(paced: true, idleFill: RtpIdleFill.Silence);
        IAudioPlaybackTracker tracker = pair.Tracker;

        await WaitUntilAsync(() => pair.Peer.ReceivedRtpPackets >= 10);
        tracker.GetPlaybackPosition(out TimeSpan played, out _);
        Assert.Equal(TimeSpan.Zero, played);

        // 30 ms of audio: one whole 20 ms packet and one padded with 10 ms of silence.
        Assert.True(pair.Sender.OutboundAudio!.TryWrite(Tone(0, samples: 240)));
        await Task.Delay(300);
        tracker.GetPlaybackPosition(out played, out TimeSpan written);
        Assert.Equal(TimeSpan.FromMilliseconds(30), played);
        Assert.Equal(played, written);

        long packets = pair.Peer.ReceivedRtpPackets;
        await WaitUntilAsync(() => pair.Peer.ReceivedRtpPackets >= packets + 10);
        tracker.GetPlaybackPosition(out played, out _);
        Assert.Equal(TimeSpan.FromMilliseconds(30), played);
    }

    /// <summary>
    /// After a stall too long to catch up, the sound goes on later than before with no gap in its timestamps: the peer is told at once, as by the
    /// report before the stall it would play a picture out of step by the stall, for seconds.
    /// </summary>
    [Fact]
    public async Task AStallTheScheduleMovesFor_IsReportedToThePeerAtOnce()
    {
        var clock = new JumpingClock();
        await using var pair = await Pair.StartAsync(paced: true, senderClock: clock, rtcpInterval: TimeSpan.FromMinutes(5));
        for (int i = 0; i < 100; i++)
        {
            Assert.True(pair.Sender.OutboundAudio!.TryWrite(Tone(i)));
        }

        await WaitUntilAsync(() => pair.Peer.ReceivedRtpPackets >= 10);
        Assert.Equal(0, pair.Peer.ReceivedRtcpPackets);

        clock.Jump(TimeSpan.FromMilliseconds(200));
        await WaitUntilAsync(() => pair.Peer.ReceivedRtcpPackets == 1);
        Assert.True(pair.Peer.ReceivedRtpPackets < 100, "The report came only after the sound.");
    }

    /// <summary>A browser's sound comes in unevenly. Idle fill closes the first hole, and that gives the time the next late frame needs.</summary>
    [Fact]
    public async Task IdleFill_LeavesOneHoleInUnevenAudio_NotOneForEveryLateFrame()
    {
        var heard = new QuietCounter();
        await using var pair = await Pair.StartAsync(paced: true, idleFill: RtpIdleFill.Silence, peerHears: heard);
        IAudioPlaybackTracker tracker = pair.Tracker;
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < 200; i++)
        {
            // Every fifth frame is 15 ms late, more than a packet may be before the fill takes its slot.
            double at = (i * 20) + (i % 5 == 4 ? 15 : 0);
            while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < at)
            {
                await Task.Delay(1);
            }

            Assert.True(pair.Sender.OutboundAudio!.TryWrite(Tone(i)));
        }

        await WaitUntilAsync(() =>
        {
            tracker.GetPlaybackPosition(out TimeSpan played, out TimeSpan written);
            return played == written;
        });
        await WaitUntilAsync(() => heard.Loud >= 199);
        int holes = heard.QuietBetweenLoud;
        output.WriteLine($"{holes} packets of silence within 200 frames, 40 of them late.");

        // One for the lateness, and a few for a machine that stalls; it was one for each late frame.
        Assert.InRange(holes, 0, 8);
    }

    [Fact]
    public async Task Mark_IsReachedWhenThePacketHoldingItIsSent()
    {
        await using var call = new PlaybackRtpCall();
        await using var pair = await Pair.StartAsync(paced: true);
        call.Attach(pair.Sender);
        call.Open();

        for (int i = 0; i < 25; i++)
        {
            Assert.True(call.Audio.Outbound.TryWrite(Tone(i)));
        }

        AudioPlaybackMark mark = call.Audio.Playback.Mark("half second");
        Assert.Equal(Frame * 25, mark.Position);
        Assert.False(mark.Reached.IsCompleted);
        Assert.Equal(AudioPlaybackAccuracy.Sent, call.Audio.Playback.Accuracy);

        Assert.Equal(AudioPlaybackMarkOutcome.Played, await mark.Reached.WaitAsync(Timeout));
        long arrived = pair.Peer.ReceivedRtpPackets;
        Assert.InRange(arrived, 23, 25);
        await WaitUntilAsync(() => pair.Peer.ReceivedRtpPackets == 25);
        Assert.Equal(Frame * 25, call.Audio.Playback.Played);
        Assert.Equal(TimeSpan.Zero, call.Audio.Playback.Queued);
    }

    [Fact]
    public async Task Clear_ReportsTheExactSentPosition_AndWhatItDropped()
    {
        await using var call = new PlaybackRtpCall();
        await using var pair = await Pair.StartAsync(paced: true);
        call.Attach(pair.Sender);
        call.Open();
        long writing = Stopwatch.GetTimestamp();
        for (int i = 0; i < 50; i++)
        {
            Assert.True(call.Audio.Outbound.TryWrite(Tone(i)));
        }

        AudioPlaybackMark end = call.Audio.Playback.Mark();

        // Cut midway: once the peer holds 10 of the 50 packets, however long that took.
        await WaitUntilAsync(() => pair.Peer.ReceivedRtpPackets >= 10);

        AudioPlaybackClear cut = await call.Audio.ClearAsync();
        TimeSpan elapsed = Stopwatch.GetElapsedTime(writing);

        Assert.Equal(Frame * 50, cut.PlayedAt + cut.Discarded);

        // What was sent is at least what arrived. It is at most real time plus two packets: a packet counts as played when
        // it is sent, and the pacer may send it up to three quarters of its duration early (SendDueLocked).
        Assert.InRange(cut.PlayedAt, Frame * 10, elapsed + (Frame * 2));
        Assert.True(cut.Discarded > TimeSpan.Zero, "The clear came after everything was sent.");
        Assert.Equal(0, cut.PlayedAt.Ticks % Frame.Ticks);
        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await end.Reached.WaitAsync(Timeout));
        await Task.Delay(200);
        Assert.Equal(cut.PlayedAt, Frame * pair.Peer.ReceivedRtpPackets);
        Assert.Equal(cut.PlayedAt, call.Audio.Playback.Played);
    }

    [Fact]
    public async Task Events_StartAndDrainPerTalkspurt_NotPerPacket()
    {
        await using var call = new PlaybackRtpCall();
        await using var pair = await Pair.StartAsync(paced: true);
        call.Attach(pair.Sender);
        call.Open();
        var events = new ConcurrentQueue<AudioPlaybackEvent>();
        using var stop = new CancellationTokenSource();
        Task reading = Task.Run(async () =>
        {
            try
            {
                await foreach (AudioPlaybackEvent change in call.Audio.Playback.ReadEventsAsync(stop.Token))
                {
                    events.Enqueue(change);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
        await Task.Delay(50);

        for (int burst = 0; burst < 2; burst++)
        {
            for (int i = 0; i < 10; i++)
            {
                Assert.True(call.Audio.Outbound.TryWrite(Tone(i)));
            }

            await WaitUntilAsync(() => events.Count(change => change.Kind == AudioPlaybackEventKind.Drained) == burst + 1);
        }

        stop.Cancel();
        await reading;
        Assert.Equal(
            [AudioPlaybackEventKind.Started, AudioPlaybackEventKind.Drained, AudioPlaybackEventKind.Started, AudioPlaybackEventKind.Drained],
            events.Select(change => change.Kind));
        Assert.Equal([TimeSpan.Zero, Frame * 10, Frame * 10, Frame * 20], events.Select(change => change.Position));
    }

    [Fact]
    public async Task PlayAsync_ThroughTheCall_ReportsTheWholePlaybackSent()
    {
        await using var call = new PlaybackRtpCall();
        await using var pair = await Pair.StartAsync(paced: true);
        call.Attach(pair.Sender);
        call.Open();

        AudioPlaybackResult result = await call.Audio.PlayAsync(AudioSources.Tone(440, Pcm8k, TimeSpan.FromMilliseconds(500))).WaitAsync(Timeout);

        Assert.Equal(new AudioPlaybackResult(TimeSpan.FromMilliseconds(500), AudioPlaybackOutcome.Completed), result);
        Assert.Equal(TimeSpan.FromMilliseconds(500), call.Audio.Playback.Played);
        await WaitUntilAsync(() => pair.Peer.ReceivedRtpPackets == 25);
    }

    [Fact]
    public async Task PlayAsync_ClearedMidway_ReportsTheSentPartUpToTheCut()
    {
        await using var call = new PlaybackRtpCall();
        await using var pair = await Pair.StartAsync(paced: true);
        call.Attach(pair.Sender);
        call.Open();

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(AudioSources.Tone(440, Pcm8k, TimeSpan.FromSeconds(2)));
        await Task.Delay(500);
        AudioPlaybackClear cut = await call.Audio.ClearAsync();
        AudioPlaybackResult result = await playing.WaitAsync(Timeout);

        Assert.Equal(AudioPlaybackOutcome.Cleared, result.Outcome);
        Assert.Equal(cut.PlayedAt, result.Played);
        Assert.InRange(result.Played, TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(700));
        Assert.True(cut.Discarded <= TimeSpan.FromMilliseconds(220), $"{cut.Discarded} dropped; playback keeps at most 200 ms queued.");
    }

    [Fact]
    public async Task PlayAsync_PausedAndResumed_SendsEverySampleOnce_AndTheTimelineStaysContinuous()
    {
        var heard = new HeardSamples();
        await using var call = new PlaybackRtpCall();
        await using var pair = await Pair.StartAsync(paced: true, codec: RtpAudioCodec.L16(8000), peerHears: heard);
        call.Attach(pair.Sender);
        call.Open();
        short[] ramp = new short[8000];
        for (int i = 0; i < ramp.Length; i++)
        {
            ramp[i] = (short)(i + 1);
        }

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(ramp, Pcm8k);
        await Task.Delay(300);
        AudioPlaybackPause pause = await call.Audio.PauseAsync();

        // Sent accuracy: the pause falls on a sent packet, and what had not been sent is held, at most the 200 ms queue.
        Assert.True(pause.Paused);
        Assert.InRange(pause.PausedAt, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(600));
        Assert.InRange(pause.Held, Frame, TimeSpan.FromMilliseconds(220));
        Assert.Equal(0, pause.PausedAt.Ticks % Frame.Ticks);
        await Task.Delay(300);
        Assert.Equal(pause.PausedAt, call.Audio.Playback.Played);
        Assert.Equal(pause.PausedAt, Frame * pair.Peer.ReceivedRtpPackets);
        Assert.False(playing.IsCompleted);

        Assert.True(call.Audio.Resume());
        AudioPlaybackResult result = await playing.WaitAsync(Timeout);

        Assert.Equal(new AudioPlaybackResult(TimeSpan.FromSeconds(1), AudioPlaybackOutcome.Completed), result);
        Assert.Equal(TimeSpan.FromSeconds(1), call.Audio.Playback.Played);
        await WaitUntilAsync(() => pair.Peer.ReceivedRtpPackets == 50);
        await WaitUntilAsync(() => heard.Count >= ramp.Length);
        Assert.Equal(ramp, heard.Samples());
    }

    [Fact]
    public async Task ReplacementSession_ContinuesTheTimeline_AndClearsTheMarksLeftOnTheOldOne()
    {
        await using var call = new PlaybackRtpCall();
        await using var first = await Pair.StartAsync(paced: true);
        call.Attach(first.Sender);
        call.Open();
        for (int i = 0; i < 10; i++)
        {
            Assert.True(call.Audio.Outbound.TryWrite(Tone(i)));
        }

        await WaitUntilAsync(() => first.Peer.ReceivedRtpPackets == 10);
        for (int i = 0; i < 50; i++)
        {
            Assert.True(call.Audio.Outbound.TryWrite(Tone(i)));
        }

        AudioPlaybackMark stranded = call.Audio.Playback.Mark();

        // A replacement session at another rate (the call resamples to it): the old queue goes with the old session.
        await using var second = await Pair.StartAsync(paced: true, codec: RtpAudioCodec.L16(16000));
        call.Attach(second.Sender);
        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await stranded.Reached.WaitAsync(Timeout));
        TimeSpan carried = call.Audio.Playback.Played;
        Assert.InRange(carried, Frame * 10, Frame * 60);

        for (int i = 0; i < 5; i++)
        {
            Assert.True(call.Audio.Outbound.TryWrite(Tone(i)));
        }

        AudioPlaybackMark next = call.Audio.Playback.Mark();
        Assert.InRange(next.Position, carried + (Frame * 4), carried + (Frame * 5));
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await next.Reached.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Unpaced_PlayedMovesAsFramesAreSent_AndTheDrainFollowsTheProducerStopping()
    {
        await using var call = new PlaybackRtpCall();
        await using var pair = await Pair.StartAsync(paced: false);
        call.Attach(pair.Sender);
        call.Open();
        var drained = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task reading = Task.Run(async () =>
        {
            await foreach (AudioPlaybackEvent change in call.Audio.Playback.ReadEventsAsync())
            {
                if (change.Kind == AudioPlaybackEventKind.Drained)
                {
                    drained.TrySetResult(change.Position);
                }
            }
        });
        await Task.Delay(50);

        for (int i = 0; i < 5; i++)
        {
            Assert.True(call.Audio.Outbound.TryWrite(Tone(i)));
        }

        Assert.Equal(Frame * 5, call.Audio.Playback.Played);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await call.Audio.Playback.Mark().Reached);
        Assert.Equal(Frame * 5, await drained.Task.WaitAsync(Timeout));
        await call.HangUpAsync();
        await reading.WaitAsync(Timeout);
    }

    /// <summary>The peer's decoded audio, without the concealment and silence its jitter buffer adds over the pause.</summary>
    private sealed class HeardSamples : IAudioFrameViewSink
    {
        private readonly List<short> samples = [];

        public int Count
        {
            get
            {
                lock (samples)
                {
                    return samples.Count;
                }
            }
        }

        public short[] Samples()
        {
            lock (samples)
            {
                return [.. samples];
            }
        }

        public bool TryWrite(in AudioFrameView frame)
        {
            ReadOnlySpan<short> pcm = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(frame.Data);
            if (frame.RecoveryKind != AudioRecoveryKind.None || !pcm.ContainsAnyExcept((short)0))
            {
                return true;
            }

            lock (samples)
            {
                samples.AddRange(pcm.ToArray());
            }

            return true;
        }
    }

    private static async Task AssertSentMatchesReceivedAsync(Pair pair)
    {
        // Read the sent position, then let in-flight datagrams land: the peer then holds exactly that many packets.
        pair.Tracker.GetPlaybackPosition(out TimeSpan played, out _);
        long expected = played.Ticks / Frame.Ticks;
        await WaitUntilAsync(() => pair.Peer.ReceivedRtpPackets >= expected);
        Assert.True(pair.Peer.ReceivedRtpPackets <= expected + 3);
    }

    private static AudioFrame Tone(int index, int samples = 160)
    {
        short[] pcm = new short[samples];
        for (int i = 0; i < samples; i++)
        {
            pcm[i] = (short)(8000 * Math.Sin(2 * Math.PI * 1000 * ((index * samples) + i) / 8000.0));
        }

        return new AudioFrame
        {
            Data = System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray(),
            Format = Pcm8k,
            SamplesPerChannel = samples
        };
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var cancel = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            await Task.Delay(5, cancel.Token);
        }
    }

    private sealed record PlaybackOptions : RtpCallOptions;

    private sealed class PlaybackRtpCall : RtpCall
    {
        public PlaybackRtpCall()
            : base("rtp-playback", CallDirection.Outbound, new CallIdentity("test"), new PlaybackOptions()) =>
            Voice.Route.CreateEndpoints(Pcm8k, canReceive: true, canSend: true);

        public void Attach(MediaSession session)
        {
            SetTransport(session.Transport);
            Voice.SetPipeline(session.Pipeline);
        }

        public void Open() => Voice.Route.OpenOutbound();

        protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Two plain-RTP sessions over loopback UDP: the sender under test and the peer that counts what arrives.</summary>
    // The machine's clock, which jumps when told: to the sender, the time in between is one in which it did not run.
    private sealed class JumpingClock : TimeProvider
    {
        private long jumped;

        public override long GetTimestamp() => TimeProvider.System.GetTimestamp() + Interlocked.Read(ref jumped);

        public void Jump(TimeSpan by) => Interlocked.Add(ref jumped, (long)(by.TotalSeconds * TimestampFrequency));
    }

    private sealed class QuietCounter : IAudioFrameViewSink
    {
        private int quiet;
        private int loud;
        private int between;

        public int Loud => Volatile.Read(ref loud);

        public int QuietBetweenLoud => Volatile.Read(ref between);

        public bool TryWrite(in AudioFrameView frame)
        {
            if (System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(frame.Data).ContainsAnyExceptInRange((short)-500, (short)500))
            {
                // Silence before the first sound and after the last is not a hole.
                between += loud > 0 ? quiet : 0;
                quiet = 0;
                Volatile.Write(ref loud, loud + 1);
            }
            else
            {
                quiet++;
            }

            return true;
        }
    }

    private sealed class Pair : IAsyncDisposable
    {
        private readonly IDatagramPath senderPath;
        private readonly IDatagramPath peerPath;

        private Pair(MediaSession sender, MediaSession peer, IDatagramPath senderPath, IDatagramPath peerPath)
        {
            Sender = sender;
            Peer = peer;
            this.senderPath = senderPath;
            this.peerPath = peerPath;
        }

        public MediaSession Sender { get; }

        public MediaSession Peer { get; }

        public IAudioPlaybackTracker Tracker => Assert.IsAssignableFrom<IAudioPlaybackTracker>(Sender.OutboundAudio);

        public static async Task<Pair> StartAsync(bool paced, RtpIdleFill idleFill = RtpIdleFill.None, RtpAudioCodec? codec = null, IAudioFrameViewSink? peerHears = null, TimeProvider? senderClock = null, TimeSpan? rtcpInterval = null)
        {
            codec ??= RtpAudioCodec.Pcmu();
            var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var leftPath = new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!);
            var rightPath = new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!);

            var audio = new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap } } };
            SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(audio, "RTP/AVP");
            Assert.True(SdpMediaNegotiator.TryAnswer(offer, audio, "RTP/AVP", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection answer));
            Assert.Equal(
                RtpAudioMediaMapStatus.Success,
                RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(answer), RtpAudioMediaMapSide.FromSdp(offer), RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, answer.Mid, mediaGeneration: 1, previous: null, out RtpAudioMediaMap? map));

            MediaSessionOptions Options(IDatagramPath path, bool sender) => new()
            {
                Path = path,
                Keying = RtpKeying.None,
                MediaMap = map!,
                Codecs = RtpAudioCodec.Combine([codec]),
                RtcpInterval = rtcpInterval ?? TimeSpan.FromMilliseconds(500),
                TimeProvider = sender && senderClock is not null ? senderClock : TimeProvider.System,
                Scheduling = sender && paced ? new AudioSendScheduling() : null,
                IdleFill = sender ? idleFill : RtpIdleFill.None,
                SendPacketTime = TimeSpan.FromMilliseconds(20),
                InboundAudioSink = sender ? null : peerHears
            };

            MediaSession sender = await MediaSession.StartAsync(Options(leftPath, sender: true)).AsTask().WaitAsync(Timeout);
            MediaSession peer = await MediaSession.StartAsync(Options(rightPath, sender: false)).AsTask().WaitAsync(Timeout);
            return new Pair(sender, peer, leftPath, rightPath);
        }

        public async ValueTask DisposeAsync()
        {
            await Sender.DisposeAsync();
            await Peer.DisposeAsync();
            await senderPath.DisposeAsync();
            await peerPath.DisposeAsync();
        }
    }
}
