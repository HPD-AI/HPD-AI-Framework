#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Tests.Shared;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Two HPD peers over the whole stack: authenticated ICE on loopback, SDP offer/answer through the
/// session state and media map, DTLS-SRTP, SRTP, RTP, and a real codec, with audio frames going in
/// one side and coming out the other.
/// </summary>
public sealed class MediaSessionTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Pcmu_AudioFlowsBothWaysThroughTheWholeStack()
    {
        var codec = new Codec(
            new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
            Fmtp: null,
            new G711CodecFactory(),
            SampleRate: 8000,
            Channels: 1);

        await AssertAudioFlowsBothWays(codec);
    }

    [OpusFact]
    public async Task Opus_AudioFlowsBothWaysThroughTheWholeStack()
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(
            new LibOpusOptions { LibraryPath = OpusLibrary.Path }, out LibOpusCodecProviderFactory? opus, out string? error), error);
        using (opus)
        {
            var codec = new Codec(
                new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
                new SdpFmtp { PayloadType = 111, Parameters = "minptime=10;useinbandfec=1" },
                new OpusCodecFactory(opus!),
                SampleRate: 48000,
                Channels: 2);

            await AssertAudioFlowsBothWays(codec);
        }
    }

    [Fact]
    public async Task EarlySrtp_ThatArrivesBeforeTheFinalDtlsFlightIsReplayedOnceKeysExist()
    {
        // Hold the offerer's final DTLS flight (ChangeCipherSpec and epoch-1 Finished) at the
        // answerer. The offerer, the DTLS server, completes and sends SRTP that reaches the answerer
        // while it still has no keys; only then is the final flight released.
        var codec = new Codec(
            new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
            Fmtp: null,
            new G711CodecFactory(),
            SampleRate: 8000,
            Channels: 1);
        FinalFlightGatePath? gate = null;
        await using Peers peers = await Peers.ConnectAsync(codec, answererPath => gate = new FinalFlightGatePath(answererPath));

        Task<MediaSession> answererStart = MediaSession.StartAsync(peers.AnswererOptions).AsTask();
        MediaSession offerer = await MediaSession.StartAsync(peers.OffererOptions).AsTask().WaitAsync(TestTimeout);
        await using (offerer)
        {
            const int Frames = 10;
            await SendTone(offerer.OutboundAudio!, codec, 440, Frames);
            await gate!.WaitForMediaAsync(Frames).WaitAsync(TestTimeout);
            Assert.False(answererStart.IsCompleted);

            gate.ReleaseFinalFlight();
            MediaSession answerer = await answererStart.WaitAsync(TestTimeout);
            await using (answerer)
            {
                _ = await ReceiveSamples(answerer.InboundAudio!, codec, Frames);
                await AssertEventually(Frames, () => answerer.ReceivedRtpPackets);
                Assert.Equal(0, answerer.DroppedRtpPackets);
            }
        }
    }

    [Fact]
    public async Task IceRestart_MidCall_MovesBothSessionsToNewPathsWithoutLosingAudio()
    {
        var codec = Pcmu();
        await using Peers peers = await Peers.ConnectAsync(codec);
        (MediaSession offerer, MediaSession answerer) = await StartBothAsync(peers);
        await using (offerer)
        await using (answerer)
        {
            IDatagramPath offererPath = offerer.Path;
            IDatagramPath answererPath = answerer.Path;
            SrtpProtectionMaterial offererKeys = peers.OffererKeys.Material!.Value;
            // 3 s of audio; the restart below takes more than 2 s of it.
            const int Frames = 150;
            Task forward = StreamTone(offerer.OutboundAudio!, codec, 440, Frames);
            Task backward = StreamTone(answerer.OutboundAudio!, codec, 600, Frames);
            Task<short[]> atAnswerer = ReceiveSamples(answerer.InboundAudio!, codec, Frames);
            Task<short[]> atOfferer = ReceiveSamples(offerer.InboundAudio!, codec, Frames);

            await Task.Delay(TimeSpan.FromMilliseconds(600));

            // The controlling side restarts with new local credentials; the controlled side
            // learns them and reconnects. Both keep the DTLS association and SRTP keys.
            var rotated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> offererMoved = offerer.ReplacePathAsync(ct =>
            {
                ValueTask<IDatagramPath> restart = peers.OffererIce.RestartAsync(
                    new IceRestartRequest { RemoteCredentials = peers.AnswererIce.LocalCredentials, RestartId = "mid-call" }, ct);
                rotated.TrySetResult();
                return restart;
            }).AsTask();
            await rotated.Task;

            // The new credentials reach the answerer after a slow signaling round trip. Until the
            // restart completes, media must keep flowing on the old pair.
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            Task<bool> answererMoved = answerer.ReplacePathAsync(async ct =>
            {
                await peers.AnswererIce.SetRemoteCredentialsAsync(peers.OffererIce.LocalCredentials, ct);
                return await peers.AnswererIce.ConnectAsync(ct);
            }).AsTask();
            Assert.True(await offererMoved.WaitAsync(TestTimeout));
            Assert.True(await answererMoved.WaitAsync(TestTimeout));

            await Task.WhenAll(forward, backward).WaitAsync(TestTimeout);
            AssertTone(await atAnswerer, codec.SampleRate, 440, 1300);
            AssertTone(await atOfferer, codec.SampleRate, 600, 1500);
            await AssertEventually(Frames, () => answerer.ReceivedRtpPackets);
            await AssertEventually(Frames, () => offerer.ReceivedRtpPackets);
            Assert.Equal(0, answerer.DroppedRtpPackets);
            Assert.Equal(0, offerer.DroppedRtpPackets);
            Assert.NotSame(offererPath, offerer.Path);
            Assert.NotSame(answererPath, answerer.Path);
            // The DTLS association and SRTP keys carried on: no new handshake, no new keys.
            Assert.Equal(1, peers.OffererKeys.DeriveCount);
            Assert.Equal(1, peers.AnswererKeys.DeriveCount);
            Assert.Equal(offererKeys.OutboundMasterKey.ToArray(), peers.OffererKeys.Material!.Value.OutboundMasterKey.ToArray());
        }
    }

    [Fact]
    public async Task Renegotiation_MidCall_AppliesTheNewMediaMapWithoutLosingAudio()
    {
        var codec = Pcmu();
        await using Peers peers = await Peers.ConnectAsync(codec);
        (MediaSession offerer, MediaSession answerer) = await StartBothAsync(peers);
        await using (offerer)
        await using (answerer)
        {
            const int Frames = 100;
            Task forward = StreamTone(offerer.OutboundAudio!, codec, 440, Frames);
            Task backward = StreamTone(answerer.OutboundAudio!, codec, 600, Frames);
            Task<short[]> atAnswerer = ReceiveSamples(answerer.InboundAudio!, codec, Frames);
            Task<short[]> atOfferer = ReceiveSamples(offerer.InboundAudio!, codec, Frames);
            await Task.Delay(TimeSpan.FromMilliseconds(600));

            // A second offer/answer whose answer adds a=ptime:20, which changes the negotiated media.
            WebRtcSessionDescription offer = Describe(WebRtcSessionDescriptionType.Offer, peers.OffererDescription);
            Assert.Equal(WebRtcSessionStatus.Success, peers.OffererState.ApplyLocalOffer(offer, out string negotiationId));
            Assert.Equal(WebRtcSessionStatus.Success, peers.AnswererState.ApplyRemoteOffer(offer, negotiationId, out WebRtcParsedSessionDescription _));
            WebRtcSessionDescription answer = Describe(WebRtcSessionDescriptionType.Answer, peers.AnswererDescription with { Ptime = 20, Candidate = null });
            Assert.Equal(WebRtcSessionStatus.Success, peers.AnswererState.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? answererGeneration));
            Assert.Equal(WebRtcSessionStatus.Success, peers.OffererState.ApplyRemoteAnswer(answer, negotiationId, out WebRtcMediaGeneration? offererGeneration));
            Assert.False(answererGeneration!.IceRestart);
            RtpAudioMediaMap offererMap = CreateMap(offererGeneration!, offerer.MediaMap);
            RtpAudioMediaMap answererMap = CreateMap(answererGeneration, answerer.MediaMap);
            Assert.Equal(2UL, offererMap.Version);
            Assert.Equal(2UL, answererMap.Version);

            Assert.True(offerer.UpdateMediaMap(offererMap));
            Assert.True(answerer.UpdateMediaMap(answererMap));

            await Task.WhenAll(forward, backward).WaitAsync(TestTimeout);
            AssertTone(await atAnswerer, codec.SampleRate, 440, 1300);
            AssertTone(await atOfferer, codec.SampleRate, 600, 1500);
            await AssertEventually(Frames, () => answerer.ReceivedRtpPackets);
            await AssertEventually(Frames, () => offerer.ReceivedRtpPackets);
            Assert.Equal(0, answerer.DroppedRtpPackets + offerer.DroppedRtpPackets);
            Assert.Equal(2UL, offerer.MediaMap.Version);
        }
    }

    [Fact]
    public async Task PlainRtp_AudioFlowsBothWaysOverUdpAndRtcpReportsAreCounted()
    {
        // No keying: plain RTP and RTCP on two UDP sockets, with a map from an RTP/AVP section.
        var codec = Pcmu();
        var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var leftPath = new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!);
        await using var rightPath = new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!);
        SdpMediaSection section = SdpMediaNegotiator.CreateOffer(
            new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap } } },
            "RTP/AVP");
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(section), RtpAudioMediaMapSide.FromSdp(section), RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, section.Mid, mediaGeneration: 1, previous: null, out RtpAudioMediaMap? map));

        MediaSessionOptions Options(IDatagramPath path) => new()
        {
            Path = path,
            Keying = RtpKeying.None,
            MediaMap = map!,
            Codecs = codec.Factory,
            RtcpInterval = TimeSpan.FromMilliseconds(200)
        };

        await using MediaSession offerer = await MediaSession.StartAsync(Options(leftPath)).AsTask().WaitAsync(TestTimeout);
        await using MediaSession answerer = await MediaSession.StartAsync(Options(rightPath)).AsTask().WaitAsync(TestTimeout);

        const int Frames = 50;
        Task forward = StreamTone(offerer.OutboundAudio!, codec, 440, Frames);
        Task backward = StreamTone(answerer.OutboundAudio!, codec, 600, Frames);
        Task<short[]> atAnswerer = ReceiveSamples(answerer.InboundAudio!, codec, Frames);
        Task<short[]> atOfferer = ReceiveSamples(offerer.InboundAudio!, codec, Frames);
        await Task.WhenAll(forward, backward).WaitAsync(TestTimeout);
        AssertTone(await atAnswerer, codec.SampleRate, 440, 1300);
        AssertTone(await atOfferer, codec.SampleRate, 600, 1500);
        await AssertEventually(Frames, () => answerer.ReceivedRtpPackets);
        await AssertEventually(Frames, () => offerer.ReceivedRtpPackets);
        Assert.Equal(0, answerer.DroppedRtpPackets + offerer.DroppedRtpPackets);

        foreach (MediaSession session in new[] { offerer, answerer })
        {
            await WaitUntil(
                () => session.ReceivedRtcpPackets > 0 && session.RoundTripTime is not null && session.RemoteReceptionReport is not null,
                () => Describe(session));
            Assert.True(session.SentRtcpPackets > 0);
            Assert.Equal(0, session.RejectedSrtpPackets);
            Assert.Equal(0, session.RemoteReceptionReport!.Value.CumulativePacketsLost);
        }
    }

    /// <summary>
    /// Waits briefly for a session counter: a frame reaches the inbound pipe inside the pump, just
    /// before the session increments its packet counter.
    /// </summary>
    private static async Task AssertEventually(long expected, Func<long> read)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (read() != expected && clock.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(10);
        }

        Assert.Equal(expected, read());
    }

    internal static Codec Pcmu() => new(
        new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
        Fmtp: null,
        new G711CodecFactory(),
        SampleRate: 8000,
        Channels: 1);

    internal static async Task<(MediaSession Offerer, MediaSession Answerer)> StartBothAsync(Peers peers)
    {
        Task<MediaSession> offerer = MediaSession.StartAsync(peers.OffererOptions).AsTask();
        Task<MediaSession> answerer = MediaSession.StartAsync(peers.AnswererOptions).AsTask();
        MediaSession[] sessions = await Task.WhenAll(offerer, answerer).WaitAsync(TestTimeout);
        return (sessions[0], sessions[1]);
    }

    /// <summary>
    /// Creates the media map of one negotiated generation: the answer's first accepted audio
    /// section, with the direction from the local peer's point of view.
    /// </summary>
    internal static RtpAudioMediaMap CreateMap(WebRtcMediaGeneration generation, RtpAudioMediaMap? previous)
    {
        WebRtcMediaDescription audio = default;
        bool found = false;
        foreach (WebRtcMediaDescription media in generation.Answer.MediaDescriptions.Span)
        {
            if (media.SdpMedia.Kind == SdpMediaKind.Audio && !media.IsRejected)
            {
                audio = media;
                found = true;
                break;
            }
        }

        Assert.True(found, "The answer has no accepted audio section.");
        bool answerer = generation.LocalRole == WebRtcNegotiationRole.Answerer;
        SdpMediaSection offered = default;
        foreach (WebRtcMediaDescription candidate in generation.Offer.MediaDescriptions.Span)
        {
            if (candidate.SdpMedia.Kind == SdpMediaKind.Audio && string.Equals(candidate.Mid, audio.Mid, StringComparison.Ordinal))
            {
                offered = candidate.SdpMedia;
            }
        }

        SdpMediaDirection direction = audio.SdpMedia.Direction;
        if (generation.LocalRole == WebRtcNegotiationRole.Offerer)
        {
            direction = direction switch
            {
                SdpMediaDirection.SendOnly => SdpMediaDirection.RecvOnly,
                SdpMediaDirection.RecvOnly => SdpMediaDirection.SendOnly,
                _ => direction
            };
        }

        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(
                RtpAudioMediaMapSide.FromSdp(answerer ? audio.SdpMedia : offered),
                RtpAudioMediaMapSide.FromSdp(answerer ? offered : audio.SdpMedia),
                answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
                direction,
                audio.Mid,
                generation.Generation,
                previous,
                out RtpAudioMediaMap? map));
        return map!;
    }

    /// <summary>Sends 20 ms frames on a real-time clock, as a capture device would.</summary>
    private static async Task StreamTone(IAudioSink sink, Codec codec, double frequency, int frames)
    {
        int samples = codec.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int frame = 0; frame < frames; frame++)
        {
            await timer.WaitForNextTickAsync();
            byte[] pcm = new byte[samples * codec.Channels * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / codec.SampleRate) * 10000);
                for (int channel = 0; channel < codec.Channels; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * codec.Channels) + channel) * 2), value);
                }
            }

            await sink.WriteAsync(new AudioFrame { Data = pcm, Format = sink.PreferredFormat!.Value, SamplesPerChannel = samples });
        }
    }

    [Fact]
    public async Task RelayOnly_AudioFlowsBothWaysThroughTheTurnServerAndHostsStayHidden()
    {
        await using var turn = new RelayingTurnServer();
        await AssertRelayOnlyCallAsync(turn.Options, bindAddress: null);

        // Every datagram either relay received came from the other relay, never from a host socket.
        Assert.NotEmpty(turn.PeerSources);
        Assert.All(turn.PeerSources, source => Assert.Contains(source, turn.RelayedEndPoints));
    }

    [TurnServerFact]
    public async Task RelayOnly_AudioFlowsBothWaysThroughARealTurnServer()
    {
        // Both agents bind the address that routes to the server; neither advertises it.
        using Socket probe = TurnServer.CreatePeerSocket();
        await AssertRelayOnlyCallAsync(TurnServer.Options!, ((IPEndPoint)probe.LocalEndPoint!).Address);
    }

    private static async Task AssertRelayOnlyCallAsync(IceServerOptions server, IPAddress? bindAddress)
    {
        var codec = Pcmu();
        await using Peers peers = await Peers.ConnectAsync(codec, relayOnlyThrough: server, bindAddress: bindAddress);

        // Relay-only: the descriptions carry nothing but relay candidates with a hidden related address.
        foreach (string sdp in new[] { peers.OfferSdp, peers.AnswerSdp })
        {
            Assert.Contains("typ relay raddr 0.0.0.0 rport 0", sdp, StringComparison.Ordinal);
            Assert.DoesNotContain("typ host", sdp, StringComparison.Ordinal);
        }

        (MediaSession offerer, MediaSession answerer) = await StartBothAsync(peers);
        await using (offerer)
        await using (answerer)
        {
            const int Frames = 100;
            Task forward = StreamTone(offerer.OutboundAudio!, codec, 440, Frames);
            Task backward = StreamTone(answerer.OutboundAudio!, codec, 600, Frames);
            Task<short[]> atAnswerer = ReceiveSamples(answerer.InboundAudio!, codec, Frames);
            Task<short[]> atOfferer = ReceiveSamples(offerer.InboundAudio!, codec, Frames);
            await Task.WhenAll(forward, backward).WaitAsync(TestTimeout);
            AssertTone(await atAnswerer, codec.SampleRate, 440, 1300);
            AssertTone(await atOfferer, codec.SampleRate, 600, 1500);
            await AssertEventually(Frames, () => answerer.ReceivedRtpPackets);
            await AssertEventually(Frames, () => offerer.ReceivedRtpPackets);
            Assert.Equal(0, answerer.DroppedRtpPackets);
            Assert.Equal(0, offerer.DroppedRtpPackets);
        }
    }

    [TurnServerFact]
    public async Task Pcmu_AudioFlowsBothWaysThroughARealTurnRelay()
    {
        // The offerer reaches the answerer only through its TURN allocation (ChannelData); the
        // answerer talks to the relayed address. DTLS, SRTP, and RTP all cross the real server.
        var codec = Pcmu();
        TurnRelayAllocation? allocation = null;
        try
        {
            await using Peers peers = await Peers.ConnectAsync(codec, connectPaths: async () =>
            {
                allocation = await TurnRelayAllocation.AllocateAsync(TurnServer.Options!, new IPEndPoint(IPAddress.Any, 0));
                Assert.NotNull(allocation);
                Socket answererSocket = TurnServer.CreatePeerSocket();
                IDatagramPath? relayed = await allocation.OpenChannelDataPathAsync(0x4000, (IPEndPoint)answererSocket.LocalEndPoint!);
                Assert.NotNull(relayed);
                return [relayed, new UdpDatagramPath(answererSocket, allocation.RelayedEndPoint)];
            });
            (MediaSession offerer, MediaSession answerer) = await StartBothAsync(peers);
            await using (offerer)
            await using (answerer)
            {
                const int Frames = 100;
                Task forward = StreamTone(offerer.OutboundAudio!, codec, 440, Frames);
                Task backward = StreamTone(answerer.OutboundAudio!, codec, 600, Frames);
                Task<short[]> atAnswerer = ReceiveSamples(answerer.InboundAudio!, codec, Frames);
                Task<short[]> atOfferer = ReceiveSamples(offerer.InboundAudio!, codec, Frames);
                await Task.WhenAll(forward, backward).WaitAsync(TestTimeout);
                AssertTone(await atAnswerer, codec.SampleRate, 440, 1300);
                AssertTone(await atOfferer, codec.SampleRate, 600, 1500);
                await AssertEventually(Frames, () => answerer.ReceivedRtpPackets);
                await AssertEventually(Frames, () => offerer.ReceivedRtpPackets);
                Assert.Equal(0, answerer.DroppedRtpPackets);
                Assert.Equal(0, offerer.DroppedRtpPackets);
            }
        }
        finally
        {
            if (allocation is not null)
            {
                await allocation.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Rtcp_ReportsFlowBothWaysWithLossFiguresAndARoundTripTime()
    {
        var codec = Pcmu();
        await using Peers peers = await Peers.ConnectAsync(codec, rtcpInterval: TimeSpan.FromMilliseconds(200));
        (MediaSession offerer, MediaSession answerer) = await StartBothAsync(peers);
        await using (offerer)
        await using (answerer)
        {
            const int Frames = 100;
            Task forward = StreamTone(offerer.OutboundAudio!, codec, 440, Frames);
            Task backward = StreamTone(answerer.OutboundAudio!, codec, 600, Frames);
            Task<short[]> atAnswerer = ReceiveSamples(answerer.InboundAudio!, codec, Frames);
            Task<short[]> atOfferer = ReceiveSamples(offerer.InboundAudio!, codec, Frames);
            await Task.WhenAll(forward, backward).WaitAsync(TestTimeout);
            await Task.WhenAll(atAnswerer, atOfferer).WaitAsync(TestTimeout);

            // Each side's SR reached the other, came back as LSR/DLSR in a report block, and gave an RTT.
            foreach (MediaSession session in new[] { offerer, answerer })
            {
                await WaitUntil(
                    () => session.RoundTripTime is not null && session.RemoteReceptionReport is not null,
                    () => Describe(session));
                Assert.True(session.SentRtcpPackets > 0);
                Assert.True(session.ReceivedRtcpPackets > 0);
                Assert.Equal(0, session.RejectedSrtpPackets);
                Assert.InRange(session.RoundTripTime!.Value, TimeSpan.Zero, TimeSpan.FromSeconds(1));
                Assert.Equal(0, session.RemoteReceptionReport!.Value.CumulativePacketsLost);
                Assert.Equal(0, session.RemoteReceptionReport!.Value.FractionLost);
            }
        }
    }

    [Fact]
    public async Task Srtcp_ThatFailsAuthenticationIsRejectedAndLaterReportsStillApply()
    {
        var codec = Pcmu();
        TamperingSrtcpPath? tamper = null;
        await using Peers peers = await Peers.ConnectAsync(
            codec,
            answererPath => tamper = new TamperingSrtcpPath(answererPath, corruptCount: 3),
            rtcpInterval: TimeSpan.FromMilliseconds(100));
        (MediaSession offerer, MediaSession answerer) = await StartBothAsync(peers);
        await using (offerer)
        await using (answerer)
        {
            const int Frames = 75;
            Task forward = StreamTone(offerer.OutboundAudio!, codec, 440, Frames);
            Task<short[]> atAnswerer = ReceiveSamples(answerer.InboundAudio!, codec, Frames);
            await forward.WaitAsync(TestTimeout);
            await atAnswerer.WaitAsync(TestTimeout);

            await WaitUntil(() => tamper!.Corrupted == 3 && answerer.ReceivedRtcpPackets >= 2, () => Describe(answerer) + $" corrupted={tamper!.Corrupted}");
            Assert.Equal(3, tamper!.Corrupted);
            Assert.Equal(3, answerer.RejectedSrtpPackets);
            Assert.True(answerer.ReceivedRtcpPackets > 0);
        }
    }

    [Fact]
    public async Task DirectInboundSink_ReceivesTheDecodedAudioInsteadOfInboundAudio()
    {
        var codec = Pcmu();
        const int Frames = 50;
        var collected = new CollectingViewSink(codec.SampleRate / 50 * Frames);
        await using Peers peers = await Peers.ConnectAsync(codec, answererInboundSink: collected);
        (MediaSession offerer, MediaSession answerer) = await StartBothAsync(peers);
        await using (offerer)
        await using (answerer)
        {
            Assert.Null(answerer.InboundAudio);
            Assert.NotNull(offerer.InboundAudio);
            await StreamTone(offerer.OutboundAudio!, codec, 440, Frames).WaitAsync(TestTimeout);
            await WaitUntil(() => collected.Frames == Frames, () => $"frames={collected.Frames}");
            AssertTone(collected.Samples, codec.SampleRate, 440, 1300);
            Assert.Equal(0, answerer.DroppedRtpPackets);
        }
    }

    /// <summary>Copies frame views into one preallocated buffer, as a real direct sink would.</summary>
    private sealed class CollectingViewSink(int capacitySamples) : IAudioFrameViewSink
    {
        private readonly short[] samples = new short[capacitySamples];
        private int written;
        private int frames;

        public int Frames => Volatile.Read(ref frames);

        public short[] Samples => samples[..written];

        public bool TryWrite(in AudioFrameView frame)
        {
            int count = Math.Min(frame.Data.Length / 2, samples.Length - written);
            for (int i = 0; i < count; i++)
            {
                samples[written + i] = BinaryPrimitives.ReadInt16LittleEndian(frame.Data.Slice(i * 2, 2));
            }

            written += count;
            Interlocked.Increment(ref frames);
            return true;
        }
    }

    private static string Describe(MediaSession session) =>
        $"sent={session.SentRtcpPackets} received={session.ReceivedRtcpPackets} rejected={session.RejectedSrtpPackets} " +
        $"rtt={session.RoundTripTime} report={(session.RemoteReceptionReport is { } r ? $"lost={r.CumulativePacketsLost} lsr={r.LastSenderReport}" : "none")}";

    private static async Task WaitUntil(Func<bool> condition, Func<string>? describe = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "The condition did not hold within 5 s. " + describe?.Invoke());
            await Task.Delay(20);
        }
    }

    private static async Task AssertAudioFlowsBothWays(Codec codec)
    {
        await using Peers peers = await Peers.ConnectAsync(codec);

        // The offerer is the DTLS server and finishes first; it starts sending immediately, so its
        // first packets reach the answerer before the answerer has keys and must be replayed.
        Task<MediaSession> offererStart = MediaSession.StartAsync(peers.OffererOptions).AsTask();
        Task<MediaSession> answererStart = MediaSession.StartAsync(peers.AnswererOptions).AsTask();
        MediaSession offerer = await offererStart.WaitAsync(TestTimeout);
        await using (offerer)
        {
            const int Frames = 25;
            Task sendEarly = SendTone(offerer.OutboundAudio!, codec, 440, Frames);
            MediaSession answerer = await answererStart.WaitAsync(TestTimeout);
            await using (answerer)
            {
                await sendEarly;
                short[] atAnswerer = await ReceiveSamples(answerer.InboundAudio!, codec, Frames);
                await AssertEventually(Frames, () => answerer.ReceivedRtpPackets);
                Assert.Equal(0, answerer.DroppedRtpPackets);
                AssertTone(atAnswerer, codec.SampleRate, 440, 1300);

                await SendTone(answerer.OutboundAudio!, codec, 600, Frames);
                short[] atOfferer = await ReceiveSamples(offerer.InboundAudio!, codec, Frames);
                await AssertEventually(Frames, () => offerer.ReceivedRtpPackets);
                AssertTone(atOfferer, codec.SampleRate, 600, 1500);

                Assert.NotNull(peers.OffererKeying.Result);
                Assert.NotNull(peers.AnswererKeying.Result);
                Assert.Equal(
                    peers.OffererKeys.Material!.Value.OutboundMasterKey.ToArray(),
                    peers.AnswererKeys.Material!.Value.InboundMasterKey.ToArray());
            }
        }
    }

    private static async Task SendTone(IAudioSink sink, Codec codec, double frequency, int frames)
    {
        int samples = codec.SampleRate / 50;
        for (int frame = 0; frame < frames; frame++)
        {
            byte[] pcm = new byte[samples * codec.Channels * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / codec.SampleRate) * 10000);
                for (int channel = 0; channel < codec.Channels; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * codec.Channels) + channel) * 2), value);
                }
            }

            await sink.WriteAsync(new AudioFrame { Data = pcm, Format = sink.PreferredFormat!.Value, SamplesPerChannel = samples });
        }
    }

    private static async Task<short[]> ReceiveSamples(IAudioSource source, Codec codec, int frames)
    {
        var samples = new List<short>();
        using var timeout = new CancellationTokenSource(TestTimeout);
        for (int i = 0; i < frames; i++)
        {
            AudioReadResult result = await source.ReadAsync(timeout.Token);
            Assert.True(result.HasFrame);
            ReadOnlySpan<byte> data = result.Frame.Data.Span;
            for (int offset = 0; offset < data.Length; offset += codec.Channels * 2)
            {
                samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
            }
        }

        return [.. samples];
    }

    private static void AssertTone(short[] samples, int sampleRate, double tone, double other)
    {
        // Skip the first 100 ms (codec lookahead and onset).
        ReadOnlySpan<short> steady = samples.AsSpan(sampleRate / 10);
        Assert.True(Goertzel(steady, sampleRate, tone) > 50 * Goertzel(steady, sampleRate, other));
    }

    private static double Goertzel(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double previous = 0;
        double beforePrevious = 0;
        foreach (short sample in samples)
        {
            double current = sample + (coefficient * previous) - beforePrevious;
            beforePrevious = previous;
            previous = current;
        }

        return (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
    }

    internal sealed record Codec(SdpRtpMap RtpMap, SdpFmtp? Fmtp, IAudioCodecFactory Factory, int SampleRate, int Channels);

    /// <summary>What one side writes into its descriptions: its codec, ICE credentials, certificate and candidate.</summary>
    internal sealed record LocalSide(Codec Codec, IceCredentials Credentials, X509Certificate2 Certificate, IceCandidate? Candidate, int? Ptime = null);

    /// <summary>
    /// The text of an offer or answer of <paramref name="side"/>: one audio section in a BUNDLE group, rtcp-mux, the side's
    /// fingerprint, credentials and candidate; an offer is <c>actpass</c> and an answer <c>active</c>.
    /// </summary>
    internal static WebRtcSessionDescription Describe(WebRtcSessionDescriptionType type, LocalSide side)
    {
        var lines = new List<string>
        {
            "v=0",
            "o=- 1 1 IN IP4 127.0.0.1",
            "s=-",
            "t=0 0",
            "a=group:BUNDLE 0",
            "a=ice-ufrag:" + side.Credentials.UsernameFragment,
            "a=ice-pwd:" + side.Credentials.Password,
            "a=fingerprint:sha-256 " + Convert.ToHexString(SHA256.HashData(side.Certificate.RawData)).Chunk(2).Select(pair => new string(pair)).Aggregate((left, right) => left + ":" + right),
            "m=audio 9 UDP/TLS/RTP/SAVPF " + side.Codec.RtpMap.PayloadType,
            "c=IN IP4 0.0.0.0",
            "a=mid:0",
            "a=sendrecv",
            "a=rtcp-mux",
            $"a=rtpmap:{side.Codec.RtpMap.PayloadType} {side.Codec.RtpMap.EncodingName}/{side.Codec.RtpMap.ClockRate}" + (side.Codec.RtpMap.ChannelCount > 1 ? "/" + side.Codec.RtpMap.ChannelCount : string.Empty)
        };
        if (side.Codec.Fmtp is { } fmtp)
        {
            lines.Add($"a=fmtp:{fmtp.PayloadType} {fmtp.Parameters}");
        }

        if (side.Ptime is { } ptime)
        {
            lines.Add("a=ptime:" + ptime);
        }

        lines.Add(type == WebRtcSessionDescriptionType.Offer ? "a=setup:actpass" : "a=setup:active");
        if (side.Candidate is { } candidate)
        {
            var writer = new System.Buffers.ArrayBufferWriter<char>();
            Assert.True(IceCandidateParser.TryWrite(candidate, writer));
            lines.Add("a=" + new string(writer.WrittenSpan));
            lines.Add("a=end-of-candidates");
        }

        return new WebRtcSessionDescription { Type = type, Sdp = string.Join("\r\n", lines) + "\r\n" };
    }

    /// <summary>Two ICE-connected peers with negotiated media maps and session options.</summary>
    internal sealed class Peers : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> owned = [];
        private readonly List<IDisposable> certificates = [];

        public IIceDatagramPathFactory OffererIce { get; private set; } = null!;

        public IIceDatagramPathFactory AnswererIce { get; private set; } = null!;

        public string OfferSdp { get; private set; } = string.Empty;

        public string AnswerSdp { get; private set; } = string.Empty;

        public WebRtcSessionState OffererState { get; private set; } = null!;

        public WebRtcSessionState AnswererState { get; private set; } = null!;

        public LocalSide OffererDescription { get; private set; } = null!;

        public LocalSide AnswererDescription { get; private set; } = null!;

        public MediaSessionOptions OffererOptions { get; private set; } = null!;

        public MediaSessionOptions AnswererOptions { get; private set; } = null!;

        public SessionDtlsSrtpKeying OffererKeying => (SessionDtlsSrtpKeying)OffererOptions.PathKeying!;

        public SessionDtlsSrtpKeying AnswererKeying => (SessionDtlsSrtpKeying)AnswererOptions.PathKeying!;

        public CapturingKeySchedule OffererKeys => (CapturingKeySchedule)OffererKeying.KeySchedule;

        public CapturingKeySchedule AnswererKeys => (CapturingKeySchedule)AnswererKeying.KeySchedule;

        /// <param name="connectPaths">
        /// Produces the offerer's and answerer's paths instead of ICE, for example through a TURN relay.
        /// </param>
        public static async Task<Peers> ConnectAsync(
            Codec codec,
            Func<IDatagramPath, IDatagramPath>? wrapAnswererPath = null,
            Func<Task<IDatagramPath[]>>? connectPaths = null,
            TimeSpan? rtcpInterval = null,
            IAudioFrameViewSink? offererInboundSink = null,
            IAudioFrameViewSink? answererInboundSink = null,
            TimeSpan? serverLinger = null,
            IceServerOptions? relayOnlyThrough = null,
            IPAddress? bindAddress = null)
        {
            var peers = new Peers();
            IIceDatagramPathFactory offererIce = CreateIce(IceRole.Controlling, relayOnlyThrough, bindAddress);
            IIceDatagramPathFactory answererIce = CreateIce(IceRole.Controlled, relayOnlyThrough, bindAddress);
            peers.owned.Add(offererIce);
            peers.owned.Add(answererIce);
            IceCandidate offererCandidate = await TakeFirstCandidateAsync(offererIce);
            IceCandidate answererCandidate = await TakeFirstCandidateAsync(answererIce);
            X509Certificate2 offererCertificate = CreateCertificate("CN=offerer");
            X509Certificate2 answererCertificate = CreateCertificate("CN=answerer");
            peers.certificates.Add(offererCertificate);
            peers.certificates.Add(answererCertificate);

            // Offer/answer through the real builder, parser, session state, and media map.
            var parser = new SdpParser();
            var writer = new SdpWriter();
            var offererState = new WebRtcSessionState(new WebRtcSessionStateOptions { SdpParser = parser });
            var answererState = new WebRtcSessionState(new WebRtcSessionStateOptions { SdpParser = parser });
            peers.OffererIce = offererIce;
            peers.AnswererIce = answererIce;
            peers.OffererState = offererState;
            peers.AnswererState = answererState;
            peers.OffererDescription = new LocalSide(codec, offererIce.LocalCredentials, offererCertificate, offererCandidate);
            peers.AnswererDescription = new LocalSide(codec, answererIce.LocalCredentials, answererCertificate, answererCandidate);
            WebRtcSessionDescription offer = Describe(WebRtcSessionDescriptionType.Offer, peers.OffererDescription);
            Assert.Equal(WebRtcSessionStatus.Success, offererState.ApplyLocalOffer(offer, out string negotiationId));
            peers.OfferSdp = offer.Sdp;
            Assert.Equal(WebRtcSessionStatus.Success, answererState.ApplyRemoteOffer(offer, negotiationId, out WebRtcParsedSessionDescription parsedOffer));
            WebRtcSessionDescription answer = Describe(WebRtcSessionDescriptionType.Answer, peers.AnswererDescription);
            Assert.Equal(WebRtcSessionStatus.Success, answererState.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? answererGeneration));
            peers.AnswerSdp = answer.Sdp;
            Assert.Equal(WebRtcSessionStatus.Success, offererState.ApplyRemoteAnswer(answer, negotiationId, out WebRtcMediaGeneration? offererGeneration));
            RtpAudioMediaMap offererMap = CreateMap(offererGeneration!, previous: null);
            RtpAudioMediaMap answererMap = CreateMap(answererGeneration!, previous: null);

            // ICE with the credentials and candidates the SDP carried.
            await offererIce.SetRemoteCredentialsAsync(offererGeneration!.RemoteIceCredentials);
            await answererIce.SetRemoteCredentialsAsync(answererGeneration!.RemoteIceCredentials);
            foreach (IceCandidate candidate in offererGeneration.RemoteDescription.MediaDescriptions.Span[0].IceCandidates.ToArray())
            {
                await offererIce.AddRemoteCandidateAsync(candidate);
            }

            // Both sides take the other's SDP candidates. Through a relay this is required: a TURN
            // server drops traffic from any peer without a permission, so nothing can be learned
            // peer-reflexively there.
            foreach (IceCandidate candidate in answererGeneration.RemoteDescription.MediaDescriptions.Span[0].IceCandidates.ToArray())
            {
                await answererIce.AddRemoteCandidateAsync(candidate);
            }

            IDatagramPath[] paths;
            if (connectPaths is not null)
            {
                paths = await connectPaths().WaitAsync(TestTimeout);
            }
            else
            {
                paths = await ConnectIceAsync(offererIce, answererIce);
            }

            peers.owned.Add(paths[0]);
            peers.owned.Add(paths[1]);

            // The answer resolved a=setup:actpass to active, so the answerer is the DTLS client.
            peers.OffererOptions = SessionOptions(
                paths[0], offererCertificate, DtlsRole.Server, offererGeneration.RemoteDescription.MediaDescriptions.Span[0].ExpectedPeerIdentity!.Value, offererMap, codec, rtcpInterval, offererInboundSink, serverLinger);
            IDatagramPath answererPath = wrapAnswererPath?.Invoke(paths[1]) ?? paths[1];
            peers.AnswererOptions = SessionOptions(
                answererPath, answererCertificate, DtlsRole.Client, answererGeneration.RemoteDescription.MediaDescriptions.Span[0].ExpectedPeerIdentity!.Value, answererMap, codec, rtcpInterval, answererInboundSink, serverLinger);
            return peers;
        }

        private static async Task<IDatagramPath[]> ConnectIceAsync(
            IIceDatagramPathFactory offererIce,
            IIceDatagramPathFactory answererIce)
        {
            // A selected path answers the peer's checks only while it is read. Real peers start reading at
            // once; here both sides start together later, so whichever side connects first keeps reading
            // until the other has connected too. Otherwise its peer's checks go unanswered and time out.
            using var bothConnected = new CancellationTokenSource();
            var serving = new List<Task>();
            Task<IDatagramPath> offererConnect = ConnectAndServeAsync(offererIce, serving, bothConnected.Token);
            Task<IDatagramPath> answererConnect = ConnectAndServeAsync(answererIce, serving, bothConnected.Token);
            IDatagramPath[] paths;
            try
            {
                paths = await Task.WhenAll(offererConnect, answererConnect).WaitAsync(TestTimeout);
            }
            finally
            {
                bothConnected.Cancel();
                Task[] servers;
                lock (serving)
                {
                    servers = [.. serving];
                }

                // The sessions become the only readers once these stop.
                await Task.WhenAll(servers);
            }

            return paths;
        }

        private static async Task<IDatagramPath> ConnectAndServeAsync(
            IIceDatagramPathFactory ice,
            List<Task> serving,
            CancellationToken bothConnected)
        {
            IDatagramPath path = await ice.ConnectAsync();
            lock (serving)
            {
                serving.Add(ServeChecksAsync(path, bothConnected));
            }

            return path;
        }

        private static async Task ServeChecksAsync(IDatagramPath path, CancellationToken bothConnected)
        {
            // Only STUN flows before the sessions start, and the path answers it inside ReceiveAsync.
            byte[] buffer = new byte[2048];
            try
            {
                while (!bothConnected.IsCancellationRequested)
                {
                    await path.ReceiveAsync(buffer, bothConnected);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            for (int i = owned.Count - 1; i >= 0; i--)
            {
                await owned[i].DisposeAsync();
            }

            foreach (IDisposable certificate in certificates)
            {
                certificate.Dispose();
            }
        }

        private static MediaSessionOptions SessionOptions(
            IDatagramPath path,
            X509Certificate2 certificate,
            DtlsRole role,
            ExpectedPeerIdentity expectedPeer,
            RtpAudioMediaMap map,
            Codec codec,
            TimeSpan? rtcpInterval,
            IAudioFrameViewSink? inboundSink,
            TimeSpan? serverLinger)
        {
            return new MediaSessionOptions
            {
                RtcpInterval = rtcpInterval ?? TimeSpan.FromSeconds(5),
                InboundAudioSink = inboundSink,
                Path = path,
                PathKeying = new SessionDtlsSrtpKeying
                {
                    Handshake = new BouncyCastleDtlsSrtpHandshake(new BouncyCastleDtlsOptions
                    {
                        ServerRetransmitLinger = role == DtlsRole.Server ? serverLinger ?? TimeSpan.FromSeconds(10) : TimeSpan.Zero
                    }),
                    Certificate = new LocalCertificate { Certificate = certificate },
                    Options = new SecureHandshakeOptions
                    {
                        PreferredLocalRole = role,
                        SrtpProfiles = new[] { SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80 }
                    },
                    KeySchedule = new CapturingKeySchedule(),
                    ExpectedPeerIdentity = expectedPeer
                },
                MediaMap = map,
                Codecs = codec.Factory
            };
        }

        /// <summary>A host-candidate agent, or with a TURN server a relay-only one that gathers its relay candidate.</summary>
        private static IIceDatagramPathFactory CreateIce(IceRole role, IceServerOptions? relayOnlyThrough, IPAddress? bindAddress)
        {
            var bind = new IPEndPoint(bindAddress ?? IPAddress.Loopback, 0);
            return relayOnlyThrough is null
                ? new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions { Mode = IceMode.PublicHostFull, BindEndPoint = bind, Role = role })
                : new FullIceDatagramPathFactory(new IceDatagramPathOptions
                {
                    Mode = IceMode.Full,
                    BindEndPoint = bind,
                    Role = role,
                    GatheringPolicy = IceGatheringPolicy.RelayOnly,
                    IceServers = new[] { relayOnlyThrough }
                });
        }

        private static async Task<IceCandidate> TakeFirstCandidateAsync(IIceDatagramPathFactory factory)
        {
            IceCandidateEvent? first = await factory.ReadCandidateEventAsync().AsTask().WaitAsync(TestTimeout);
            Assert.NotNull(first);
            Assert.Equal(IceCandidateEventKind.LocalCandidateDiscovered, first.Value.Kind);
            while (await factory.ReadCandidateEventAsync().AsTask().WaitAsync(TestTimeout) is { } next &&
                next.Kind != IceCandidateEventKind.LocalCandidateGatheringComplete)
            {
            }

            return first.Value.Candidate;
        }

        private static X509Certificate2 CreateCertificate(string subject)
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return new CertificateRequest(subject, key, HashAlgorithmName.SHA256)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        }
    }

    /// <summary>
    /// Holds DTLS datagrams whose first record is ChangeCipherSpec or in epoch 1 or later (the
    /// peer's final flight) until released, and counts the media datagrams it passes through.
    /// </summary>
    /// <summary>
    /// Corrupts the authentication tag of the 1st, 3rd, 5th... inbound SRTCP packets, up to a limit,
    /// so corruption meets both a sender's first packet and its established protector.
    /// </summary>
    private sealed class TamperingSrtcpPath(IDatagramPath inner, int corruptCount) : IDatagramPath
    {
        private int corrupted;
        private int seen;

        public int Corrupted => Volatile.Read(ref corrupted);

        public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

        public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

        public PathState State => inner.State;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            inner.ReadStateChangeAsync(cancellationToken);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            DatagramReceiveResult result = await inner.ReceiveAsync(destination, cancellationToken);
            Span<byte> datagram = destination.Span[..result.BytesWritten];
            bool srtcp = result.HasDatagram && datagram.Length > 8 &&
                datagram[0] is >= 128 and <= 191 && (datagram[1] & 0x7F) is >= 64 and <= 95;
            if (srtcp && Interlocked.Increment(ref seen) % 2 == 1 && Volatile.Read(ref corrupted) < corruptCount)
            {
                datagram[^1] ^= 0x01;
                Interlocked.Increment(ref corrupted);
            }

            return result;
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
            inner.SendAsync(payload, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class FinalFlightGatePath(IDatagramPath inner) : IDatagramPath
    {
        private readonly System.Threading.Channels.Channel<(byte[] Data, DatagramReceiveResult Result)> ready =
            System.Threading.Channels.Channel.CreateUnbounded<(byte[] Data, DatagramReceiveResult Result)>();
        private readonly List<(byte[] Data, DatagramReceiveResult Result)> held = [];
        private readonly CancellationTokenSource stop = new();
        private readonly object gate = new();
        private readonly TaskCompletionSource mediaSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task? pump;
        private bool released;
        private int mediaDatagrams;
        private int mediaTarget = int.MaxValue;

        public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

        public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

        public PathState State => inner.State;

        public Task WaitForMediaAsync(int count)
        {
            lock (gate)
            {
                mediaTarget = count;
                if (mediaDatagrams >= count)
                {
                    mediaSeen.TrySetResult();
                }
            }

            return mediaSeen.Task;
        }

        public void ReleaseFinalFlight()
        {
            lock (gate)
            {
                released = true;
                foreach ((byte[] Data, DatagramReceiveResult Result) item in held)
                {
                    ready.Writer.TryWrite(item);
                }

                held.Clear();
            }
        }

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            inner.ReadStateChangeAsync(cancellationToken);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            pump ??= PumpAsync(stop.Token);
            (byte[] data, DatagramReceiveResult result) = await ready.Reader.ReadAsync(cancellationToken);
            data.CopyTo(destination);
            return result;
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
            inner.SendAsync(payload, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            stop.Dispose();
        }

        private async Task PumpAsync(CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[2048];
            while (!cancellationToken.IsCancellationRequested)
            {
                DatagramReceiveResult result;
                try
                {
                    result = await inner.ReceiveAsync(buffer, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                byte[] data = buffer[..result.BytesWritten];
                lock (gate)
                {
                    // DTLS record header: content type (1 byte), version (2), epoch (2), ...
                    bool finalFlight = result.Hint == DatagramProtocolHint.Dtls &&
                        data.Length >= 5 &&
                        (data[0] == 20 || ((data[3] << 8) | data[4]) > 0);
                    if (finalFlight && !released)
                    {
                        held.Add((data, result));
                        continue;
                    }

                    if (result.Hint == DatagramProtocolHint.SrtpOrSrtcp && ++mediaDatagrams >= mediaTarget)
                    {
                        mediaSeen.TrySetResult();
                    }

                    ready.Writer.TryWrite((data, result));
                }
            }
        }
    }

    /// <summary>Derives keys with the WebRTC schedule and keeps what it derived, so tests can compare both sides.</summary>
    internal sealed class CapturingKeySchedule : ISrtpKeySchedule
    {
        private readonly WebRtcSrtpKeySchedule inner = new();
        private int deriveCount;

        public int DeriveCount => Volatile.Read(ref deriveCount);

        public SrtpProtectionMaterial? Material { get; private set; }

        public SrtpProtectionMaterial Derive(SecureHandshakeResult handshake)
        {
            SrtpProtectionMaterial material = inner.Derive(handshake);
            Material = material;
            Interlocked.Increment(ref deriveCount);
            return material;
        }
    }
}

/// <summary>Runs when libopus is available: HPD_LIBOPUS_PATH, else the bundled build, else a standard location.</summary>
public sealed class OpusFactAttribute : FactAttribute
{
    public OpusFactAttribute()
    {
        if (OpusLibrary.Path is null)
        {
            Skip = "libopus not found: the bundled build is missing (run HPD-Audio.Codecs.Opus.Native/pack/prepare-libopus.cs) and HPD_LIBOPUS_PATH is not set.";
        }
    }
}

internal static class OpusLibrary
{
    public static readonly string? Path = Find();

    private static string? Find()
    {
        string? configured = Environment.GetEnvironmentVariable("HPD_LIBOPUS_PATH");
        if (!string.IsNullOrEmpty(configured))
        {
            return File.Exists(configured) ? configured : null;
        }

        // The build HPD-Audio.Codecs.Opus.Native copies into this test's output.
        string file = OperatingSystem.IsWindows() ? "opus.dll" : OperatingSystem.IsMacOS() ? "libopus.dylib" : "libopus.so";
        string bundled = System.IO.Path.Combine(AppContext.BaseDirectory, "runtimes", System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, "native", file);
        if (File.Exists(bundled))
        {
            return bundled;
        }

        return new[]
        {
            "/opt/homebrew/lib/libopus.dylib",
            "/usr/local/lib/libopus.dylib",
            "/usr/lib/x86_64-linux-gnu/libopus.so.0",
            "/usr/lib/aarch64-linux-gnu/libopus.so.0"
        }.FirstOrDefault(File.Exists);
    }
}

/// <summary>Runs only when a real TURN server is configured through HPD_TURN_* variables.</summary>
public sealed class TurnServerFactAttribute : FactAttribute
{
    public TurnServerFactAttribute()
    {
        if (TurnServer.Options is null)
        {
            Skip = "No TURN server; set HPD_TURN_URL, HPD_TURN_USERNAME, and HPD_TURN_PASSWORD.";
        }
    }
}

internal static class TurnServer
{
    public static readonly IceServerOptions? Options = Load();

    /// <summary>A UDP socket bound to the local address that routes to the TURN server.</summary>
    public static Socket CreatePeerSocket()
    {
        string[] hostPort = Options!.Uri.AbsolutePath.Split(':');
        IPAddress serverAddress = Dns.GetHostAddresses(hostPort[0])[0];
        using var probe = new Socket(serverAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        probe.Connect(new IPEndPoint(serverAddress, int.Parse(hostPort[1])));
        IPAddress local = ((IPEndPoint)probe.LocalEndPoint!).Address;

        var socket = new Socket(serverAddress.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(local, 0));
        return socket;
    }

    private static IceServerOptions? Load()
    {
        string? url = Environment.GetEnvironmentVariable("HPD_TURN_URL");
        string? username = Environment.GetEnvironmentVariable("HPD_TURN_USERNAME");
        string? password = Environment.GetEnvironmentVariable("HPD_TURN_PASSWORD");
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        return new IceServerOptions { Uri = new Uri(url), Username = username, Credential = password };
    }
}
