#nullable enable

using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HPD.Media.Dtls.BouncyCastle;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.Sctp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

/// <summary>
/// The LiveKit data block of the AOT smoke app: a room connection with data on joins the in-process signal server, whose
/// SFU side is a real peer connection running SCTP with LiveKit's negotiated <c>_reliable</c> and <c>_lossy</c> channels;
/// data packets (a numbered user packet, a <c>sip_dtmf</c> packet, a lossy one) go to the SFU, and packets from the SFU
/// (a participant's, and one without a sender) come back as events.
/// </summary>
internal static class LiveKitDataSmoke
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        await using var server = new FakeLiveKitServer();
        Task<LiveKitRoomConnection> connecting = LiveKitRoomConnection.ConnectAsync(new LiveKitRoomOptions
        {
            Url = server.Url,
            Token = "smoke.token.value",
            PeerConnection = PeerOptions(data: false),
            Data = true
        });
        FakeSignalSession session = await server.AcceptAsync();
        await using var sfu = new DataSfu(session);
        await session.SendAsync(FakeRoom.JoinMessage(0, 0, FakeRoom.Participant("PA_b", "bob")));
        await using LiveKitRoomConnection room = await connecting;
        Channel<LiveKitRoomEvent> events = Channel.CreateUnbounded<LiveKitRoomEvent>();
        Task reading = Task.Run(async () =>
        {
            await foreach (LiveKitRoomEvent next in room.ReadEventsAsync())
            {
                events.Writer.TryWrite(next);
            }
        });

        await room.WaitForDataChannelsAsync().WaitAsync(Timeout);
        DataChannel reliable = await sfu.Reliable.WaitAsync(Timeout);
        DataChannel lossy = await sfu.Lossy.WaitAsync(Timeout);

        // This side to the SFU: numbered reliable packets (user data, DTMF), an unnumbered lossy one.
        await room.SendDataAsync("smoke"u8.ToArray(), topic: "t", destinationIdentities: ["bob"]);
        await room.SendSipDtmfAsync(11, "#");
        await room.SendDataAsync("fast"u8.ToArray(), reliable: false);
        DataPacket first = await NextAsync(reliable);
        Require(first.Sequence == 1 && first.User?.Topic == "t" && Encoding.UTF8.GetString(first.User.Payload.Span) == "smoke" && first.DestinationIdentities.Single() == "bob",
            "LiveKit data: the reliable user packet arrived wrong.");
        DataPacket dtmf = await NextAsync(reliable);
        Require(dtmf.Sequence == 2 && dtmf.SipDtmf?.Code == 11 && dtmf.SipDtmf.Digit == "#", "LiveKit data: the sip_dtmf packet arrived wrong.");
        DataPacket fast = await NextAsync(lossy);
        Require(fast.Sequence == 0 && fast.Kind == DataPacket.Types.Kind.Lossy, "LiveKit data: the lossy packet arrived wrong.");

        // The SFU to this side: a participant's packet, its repeat (dropped), and one from the server API (no sender).
        var fromBob = new DataPacket { Sequence = 4, ParticipantSid = "PA_b", ParticipantIdentity = "bob", User = new UserPacket { Payload = "hi"u8.ToArray(), Topic = "x" } };
        await reliable.SendAsync(fromBob.ToByteArray());
        await reliable.SendAsync(fromBob.ToByteArray());
        await reliable.SendAsync(new DataPacket { User = new UserPacket { Payload = "server"u8.ToArray() } }.ToByteArray());
        LiveKitDataMessage bob = await NextDataAsync(events);
        Require(bob.SenderIdentity == "bob" && bob.Topic == "x" && bob.Channel == LiveKitDataChannelKind.Reliable, "LiveKit data: the participant's packet arrived wrong.");
        LiveKitDataMessage fromServer = await NextDataAsync(events);
        Require(fromServer.SenderIdentity is null && Encoding.UTF8.GetString(fromServer.Payload.Span) == "server", "LiveKit data: the repeat was not dropped, or the server's packet has a sender.");
        Require(room.DroppedDataMessages == 1, "LiveKit data: the repeat was not counted as dropped.");

        await room.LeaveAsync();
        await reading.WaitAsync(Timeout);
        Console.WriteLine("LiveKit data smoke passed: negotiated channels over SCTP, numbered reliable packets, DTMF, lossy, repeats dropped, server data without a sender.");
    }

    private static WebRtcPeerConnectionOptions PeerOptions(bool data) => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Srtp = new SmokeSrtp(),
        FormatRules = AudioSdpFormatRules.Default,
        Audio = new SdpMediaOfferOptions
        {
            Kind = SdpMediaKind.Audio,
            Formats = new[]
            {
                new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 } }
            }
        },
        BindAddress = IPAddress.Loopback,
        EnableDataChannelSection = data
    };

    private static async Task<DataPacket> NextAsync(DataChannel channel)
    {
        using var cts = new CancellationTokenSource(Timeout);
        await foreach (DataChannelMessage message in channel.ReadAsync(cts.Token))
        {
            return DataPacket.Parse(message.Data.Span);
        }

        throw new InvalidOperationException($"LiveKit data: the SFU's {channel.Label} channel closed.");
    }

    private static async Task<LiveKitDataMessage> NextDataAsync(Channel<LiveKitRoomEvent> events)
    {
        using var cts = new CancellationTokenSource(Timeout);
        while (true)
        {
            if (await events.Reader.ReadAsync(cts.Token) is LiveKitDataReceivedEvent data)
            {
                return data.Message;
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>The server's side: it answers offers with a data-capable peer connection that opens the negotiated channels.</summary>
    private sealed class DataSfu : IAsyncDisposable
    {
        private readonly FakeSignalSession session;
        private readonly WebRtcPeerConnection peer;
        private readonly Channel<SignalRequest> requests = Channel.CreateUnbounded<SignalRequest>();
        private readonly CancellationTokenSource stop = new();
        private readonly Task pump;
        private readonly Task candidates;

        public DataSfu(FakeSignalSession session)
        {
            this.session = session;
            peer = WebRtcPeerConnection.Create(PeerOptions(data: true));
            Reliable = peer.OpenDataChannelAsync(new DataChannelOptions { Id = 100, Label = "_reliable", Ordered = true }).AsTask();
            Lossy = peer.OpenDataChannelAsync(new DataChannelOptions { Id = 101, Label = "_lossy", Ordered = false, MaxRetransmits = 0 }).AsTask();
            session.OnRequest = request => requests.Writer.TryWrite(request);
            pump = PumpAsync();
            candidates = TrickleAsync();
        }

        public Task<DataChannel> Reliable { get; }

        public Task<DataChannel> Lossy { get; }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            requests.Writer.TryComplete();
            await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await peer.DisposeAsync();
            await candidates.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _ = Reliable.Exception;
            _ = Lossy.Exception;
        }

        private async Task PumpAsync()
        {
            await foreach (SignalRequest request in requests.Reader.ReadAllAsync())
            {
                try
                {
                    switch (request.MessageCase)
                    {
                        case SignalRequest.MessageOneofCase.Offer:
                            await peer.SetRemoteOfferAsync(request.Offer!.Sdp);
                            WebRtcSessionDescription answer = await peer.CreateAnswerAsync();
                            await session.SendAsync(new SignalResponse { Answer = new SessionDescription { Type = "answer", Sdp = answer.Sdp, Id = request.Offer.Id } });
                            break;
                        case SignalRequest.MessageOneofCase.Trickle:
                            LiveKitCandidateInit init = JsonSerializer.Deserialize(request.Trickle!.CandidateInit, LiveKitJsonContext.Default.LiveKitCandidateInit)!;
                            await peer.AddRemoteCandidateAsync(new WebRtcIceCandidate { Candidate = init.Candidate, SdpMid = init.SdpMid, UsernameFragment = init.UsernameFragment });
                            break;
                    }
                }
                catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
            }
        }

        private async Task TrickleAsync()
        {
            try
            {
                while (await peer.ReadEventAsync(stop.Token) is { } next)
                {
                    if (next.Kind == WebRtcPeerConnectionEventKind.LocalCandidate && !string.IsNullOrEmpty(next.Candidate.Candidate))
                    {
                        string json = JsonSerializer.Serialize(new LiveKitCandidateInit
                        {
                            Candidate = next.Candidate.Candidate,
                            SdpMid = next.Candidate.SdpMid,
                            SdpMLineIndex = 0,
                            UsernameFragment = next.Candidate.UsernameFragment
                        }, LiveKitJsonContext.Default.LiveKitCandidateInit);
                        await session.SendAsync(new SignalResponse { Trickle = new TrickleRequest { CandidateInit = json, Target = SignalTarget.Publisher } });
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException or IOException)
            {
            }
        }
    }

    private sealed class SmokeSrtp : IWebRtcPacketProtectorFactoryProvider
    {
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material) =>
            new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
    }
}
