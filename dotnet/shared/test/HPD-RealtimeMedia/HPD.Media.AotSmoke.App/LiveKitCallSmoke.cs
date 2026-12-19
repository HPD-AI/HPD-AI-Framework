#nullable enable

using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.Media.Dtls.BouncyCastle;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>
/// The LiveKit calls block of the AOT smoke app: <c>AddLiveKit</c> bound from in-memory configuration through the
/// configuration binding source generator, a room joined on demand against the in-process signal server with a real peer
/// connection as the SFU, a participant admitted as a call whose track is published and connected, and the host stopping it.
/// </summary>
internal static class LiveKitCallSmoke
{
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = timeout.Token;
        await using var server = new FakeLiveKitServer();
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LiveKit:Url"] = server.Url.ToString(),
            ["LiveKit:ApiKey"] = "APIsmoke",
            ["LiveKit:ApiSecret"] = "smoke-secret-of-thirty-two-characters!",
            ["LiveKit:IdentityPrefix"] = "smoke-agent",
            ["LiveKit:Participants:Kinds:0"] = "Standard",
            ["LiveKit:TrackVisibility"] = "Private",
            ["LiveKit:Audio:Bitrate"] = "24000",
            ["LiveKit:Network:BindAddress"] = "127.0.0.1"
        });
        builder.Services.AddAudioCalls((call, ct) => call.WaitForEndAsync(CancellationToken.None))
            .AddLiveKit(builder.Configuration.GetSection("LiveKit"));
        using IHost host = builder.Build();
        LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
        Require(rooms.Options.IdentityPrefix == "smoke-agent" && rooms.Options.Calls.BindAddress.Equals(IPAddress.Loopback), "AddLiveKit did not bind its settings.");
        await host.StartAsync(token);

        ValueTask<LiveKitRoom> joining = host.Services.GetRequiredService<ILiveKitRooms>().JoinAsync(FakeRoom.RoomName, cancellationToken: token);
        FakeSignalSession session = await server.AcceptAsync();
        await using var sfu = new SmokeSfu(session);
        await session.SendAsync(FakeRoom.JoinMessage(0, 0, FakeRoom.Participant("PA_b", "bob", name: "Bob")));
        LiveKitRoom room = await joining.AsTask().WaitAsync(token);

        AudioCallHost calls = host.Services.GetRequiredService<AudioCallHost>();
        AudioCall? call;
        while (!calls.TryGetCall($"lk:{FakeRoom.RoomName}:bob", out call))
        {
            await Task.Delay(20, token);
        }

        await call.WaitForConnectedAsync(token);
        Require(call is LiveKitAudioCall { Participant.Name: "Bob" } && call.Route == "livekit" && call.From?.UserId == "bob", "The LiveKit call has the wrong identity.");
        Require(room.Calls.Count == 1, "The room does not list its call.");

        await host.StopAsync(token);
        Require(call.End == AudioCallEnd.HostStopped, $"The LiveKit call ended with {call.End}, not HostStopped.");
        Require(room.State == LiveKitRoomState.Left, "The room was not left.");
        Console.WriteLine("LiveKit calls smoke passed: AddLiveKit from configuration, a participant's call published and connected, host stop.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>The server's side: answers offers with a real peer connection, publishes added tracks, and trickles.</summary>
    private sealed class SmokeSfu : IAsyncDisposable
    {
        private readonly FakeSignalSession session;
        private readonly WebRtcPeerConnection peer;
        private readonly Channel<SignalRequest> requests = Channel.CreateUnbounded<SignalRequest>();
        private readonly CancellationTokenSource stop = new();
        private readonly Task pump;
        private readonly Task candidates;

        public SmokeSfu(FakeSignalSession session)
        {
            this.session = session;
            peer = WebRtcPeerConnection.Create(new WebRtcPeerConnectionOptions
            {
                Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
                Srtp = new SmokeSrtp(),
                FormatRules = AudioSdpFormatRules.Default,
                Audio = new SdpMediaOfferOptions
                {
                    Kind = SdpMediaKind.Audio,
                    Formats = new[]
                    {
                        new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 }, Fmtp = "minptime=10;useinbandfec=1" }
                    }
                },
                BindAddress = IPAddress.Loopback,

                // Rooms carry data by default: their first offer is the data channel section, which LiveKit accepts.
                EnableDataChannelSection = true
            });
            session.OnRequest = request => requests.Writer.TryWrite(request);
            pump = PumpAsync();
            candidates = TrickleAsync();
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            requests.Writer.TryComplete();
            await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await peer.DisposeAsync();
            await candidates.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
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
                            WebRtcRemoteOfferResult result = await peer.SetRemoteOfferAsync(request.Offer!.Sdp);
                            foreach (WebRtcTransceiver added in result.Added)
                            {
                                added.Direction = IsSendOnly(request.Offer.Sdp, added.Mid) ? SdpMediaDirection.RecvOnly : SdpMediaDirection.SendOnly;
                            }

                            WebRtcSessionDescription answer = await peer.CreateAnswerAsync();
                            await session.SendAsync(new SignalResponse { Answer = new SessionDescription { Type = "answer", Sdp = answer.Sdp, Id = request.Offer.Id } });
                            break;
                        case SignalRequest.MessageOneofCase.AddTrack:
                            await session.SendAsync(new SignalResponse
                            {
                                TrackPublished = new TrackPublishedResponse
                                {
                                    Cid = request.AddTrack!.Cid,
                                    Track = new TrackInfo { Sid = "TR_smoke", Type = TrackType.Audio, Source = TrackSource.Microphone, Name = request.AddTrack.Name }
                                }
                            });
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

        private static bool IsSendOnly(string sdp, string mid)
        {
            bool inSection = false;
            foreach (string line in sdp.Split('\n'))
            {
                string trimmed = line.TrimEnd('\r');
                if (trimmed.StartsWith("m=", StringComparison.Ordinal))
                {
                    inSection = false;
                }
                else if (trimmed == "a=mid:" + mid)
                {
                    inSection = true;
                }
                else if (inSection && trimmed == "a=sendonly")
                {
                    return true;
                }
            }

            return false;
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
