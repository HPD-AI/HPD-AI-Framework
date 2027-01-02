#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Audio.Pump.Tests.Allocation;

/// <summary>
/// Playback tracking adds nothing per frame on RTP: a call plays through a paced session while its timeline advances on
/// every packet, a playback-event reader waits, and a mark waits far ahead. Measured process-wide over loopback UDP, so it
/// runs alone; Release only, where async state machines are structs as in production.
/// </summary>
[Collection(nameof(RtpPlaybackAllocationTests))]
public sealed class RtpPlaybackAllocationTests(ITestOutputHelper output)
{
    private const int Warmup = 100;
    private const int Measured = 500;
    private static readonly AudioFormat Pcm8k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };

    [ReleaseOnlyFact]
    public async Task TrackedPlayback_OverAPacedSession_AllocatesNothingPerFrame()
    {
        using var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var senderPath = new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!);
        await using var peerPath = new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!);
        RtpAudioCodec codec = RtpAudioCodec.Pcmu();
        var audio = new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap } } };
        SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(audio, "RTP/AVP");
        Assert.True(SdpMediaNegotiator.TryAnswer(offer, audio, "RTP/AVP", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection answer));
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(answer), RtpAudioMediaMapSide.FromSdp(offer), RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, answer.Mid, mediaGeneration: 1, previous: null, out RtpAudioMediaMap? map));
        MediaSessionOptions Options(IDatagramPath path, bool paced) => new()
        {
            Path = path,
            Keying = RtpKeying.None,
            MediaMap = map!,
            Codecs = RtpAudioCodec.Combine([codec]),
            RtcpInterval = TimeSpan.FromSeconds(30),
            Scheduling = paced ? new AudioSendScheduling() : null,
            SendPacketTime = TimeSpan.FromMilliseconds(20),

            // The peer decodes into a sink that only counts, so its inbound queue never fills.
            InboundAudioSink = paced ? null : new CountingViewSink()
        };

        await using MediaSession sender = await MediaSession.StartAsync(Options(senderPath, paced: true));
        await using MediaSession peer = await MediaSession.StartAsync(Options(peerPath, paced: false));
        await using var call = new PlaybackCall();
        call.Attach(sender);
        call.Open();
        int events = 0;
        Task reading = Task.Run(async () =>
        {
            await foreach (AudioPlaybackEvent _ in call.Audio.Playback.ReadEventsAsync())
            {
                Interlocked.Increment(ref events);
            }
        });

        await using var source = new ToneSource(Pcm8k);
        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(source);
        await WaitForPacketsAsync(peer, Warmup);
        AudioPlaybackMark ahead = call.Audio.Playback.Mark();
        _ = ahead;

        long before = GC.GetTotalAllocatedBytes(precise: true);
        long packets = peer.ReceivedRtpPackets;
        await WaitForPacketsAsync(peer, packets + Measured);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        TimeSpan played = call.Audio.Playback.Played;
        await call.HangUpAsync();
        AudioPlaybackResult result = await playing.WaitAsync(TimeSpan.FromSeconds(10));
        await reading.WaitAsync(TimeSpan.FromSeconds(10));

        double perFrame = allocated / (double)Measured;
        output.WriteLine($"{allocated} bytes over {Measured} frames played and tracked: {perFrame:F1} bytes per frame; {events} playback events.");
        Assert.Equal(AudioPlaybackOutcome.CallEnded, result.Outcome);
        Assert.True(played >= TimeSpan.FromMilliseconds(20) * (Warmup + Measured));

        // The paced session's own gate (T-S5) is 160 bytes per frame of background work; tracking adds nothing to it.
        Assert.True(perFrame < 160, $"{perFrame:F1} bytes per frame.");
        Assert.True(events <= 2, $"{events} playback events for a single talkspurt.");
    }

    private static async Task WaitForPacketsAsync(MediaSession peer, long count)
    {
        // Polls without allocating: one timer for the whole wait.
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        long deadline = Environment.TickCount64 + 30_000;
        while (peer.ReceivedRtpPackets < count)
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException($"{peer.ReceivedRtpPackets} of {count} packets arrived.");
            }

            await timer.WaitForNextTickAsync();
        }
    }

    private sealed record PlaybackOptions : RtpCallOptions;

    private sealed class CountingViewSink : IAudioFrameViewSink
    {
        private long frames;

        public bool TryWrite(in AudioFrameView frame)
        {
            Interlocked.Increment(ref frames);
            return true;
        }
    }

    private sealed class PlaybackCall : RtpCall
    {
        public PlaybackCall()
            : base("rtp-alloc", CallDirection.Outbound, new CallIdentity("test"), new PlaybackOptions()) =>
            Voice.Route.CreateEndpoints(Pcm8k, canReceive: false, canSend: true);

        public void Attach(MediaSession session)
        {
            SetTransport(session.Transport);
            Voice.SetPipeline(session.Pipeline);
        }

        public void Open() => Voice.Route.OpenOutbound();

        protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;
    }

    /// <summary>An endless 440 Hz tone, one reused 20 ms frame per read.</summary>
    private sealed class ToneSource : IAudioSource
    {
        private readonly byte[] frame;

        public ToneSource(AudioFormat format)
        {
            Format = format;
            frame = new byte[format.SampleRate / 50 * 2];
            for (int i = 0; i < frame.Length / 2; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(i * 2), (short)(Math.Sin(2 * Math.PI * 440 * i / format.SampleRate) * 10000));
            }
        }

        public AudioFormat Format { get; }

        public bool CanChangeFormat => false;

        public AudioSourceState State => AudioSourceState.Open;

        public bool TryRead(out AudioFrame read)
        {
            read = new AudioFrame { Data = frame, Format = Format, SamplesPerChannel = frame.Length / 2 };
            return true;
        }

        public ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            TryRead(out AudioFrame read);
            return new ValueTask<AudioReadResult>(new AudioReadResult { HasFrame = true, Frame = read });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

[CollectionDefinition(nameof(RtpPlaybackAllocationTests), DisableParallelization = true)]
public sealed class RtpPlaybackAllocationCollection;

/// <summary>Runs only in Release builds, where allocation measurements match production.</summary>
public sealed class ReleaseOnlyFactAttribute : FactAttribute
{
    public ReleaseOnlyFactAttribute()
    {
#if DEBUG
        Skip = "Allocation measurements need a Release build; run dotnet test -c Release.";
#endif
    }
}
