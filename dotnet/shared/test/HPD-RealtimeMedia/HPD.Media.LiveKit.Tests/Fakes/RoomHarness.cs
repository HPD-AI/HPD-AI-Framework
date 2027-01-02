#nullable enable

using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using HPD.Media.RtpTransport;
using HPD.Media.Dtls.BouncyCastle;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.Sctp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit.Tests.Fakes;

/// <summary>
/// A <see cref="LiveKitRoomConnection"/> joined to a <see cref="FakeLiveKitServer"/>, with a real
/// <see cref="WebRtcPeerConnection"/> standing in for the SFU: it answers the client's offers (sending on the m-lines the
/// client receives on), trickles both ways, and the room's events are collected for the test to wait on. With data on, the
/// SFU's side runs SCTP and opens the negotiated <c>_reliable</c> and <c>_lossy</c> channels as LiveKit's server does.
/// </summary>
internal sealed class RoomHarness : IAsyncDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static readonly RtpCodecCapability[] Opus =
    [
        new()
        {
            Kind = RtpMediaKind.Audio,
            MimeType = "audio/opus",
            ClockRate = 48000,
            Channels = 2,
            PayloadType = 111,
            SdpFmtpLine = "minptime=10;useinbandfec=1",
            RtcpFeedback = [RtpRtcpFeedback.Nack]
        },
        new() { Kind = RtpMediaKind.Audio, MimeType = "audio/PCMU", ClockRate = 8000, PayloadType = 0, RtcpFeedback = [RtpRtcpFeedback.Nack] }
    ];

    public static readonly RtpCodecCapability[] Vp8AndH264 =
    [
        new() { Kind = RtpMediaKind.Video, MimeType = "video/VP8", ClockRate = 90000, RtcpFeedback = [RtpRtcpFeedback.Nack] },
        new() { Kind = RtpMediaKind.Video, MimeType = "video/H264", ClockRate = 90000, SdpFmtpLine = "level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f", RtcpFeedback = [RtpRtcpFeedback.Nack] }
    ];

    private readonly Channel<LiveKitRoomEvent> events = Channel.CreateUnbounded<LiveKitRoomEvent>();
    private readonly Channel<SessionDescription> offers = Channel.CreateUnbounded<SessionDescription>();
    private readonly CancellationTokenSource stop = new();
    private Task eventPump = Task.CompletedTask;
    private readonly List<Task> sfuPumps = [];

    private RoomHarness(FakeLiveKitServer server, bool data, bool video, RtpCodecCapability[]? codecs)
    {
        Server = server;
        Data = data;
        Video = video;
        Sfu = WebRtcPeerConnection.Create(PeerOptions(data, video, codecs));
        OpenSfuChannels();
    }

    /// <summary>Gets a value indicating whether the membership and the SFU carry data channels.</summary>
    public bool Data { get; }

    /// <summary>Gets a value indicating whether both sides have video codecs.</summary>
    public bool Video { get; }

    /// <summary>Gets the SFU's <c>_reliable</c> channel (stream 100), open once SCTP is up; null without data.</summary>
    public Task<DataChannel>? SfuReliable { get; private set; }

    /// <summary>Gets the SFU's <c>_lossy</c> channel (stream 101), open once SCTP is up; null without data.</summary>
    public Task<DataChannel>? SfuLossy { get; private set; }

    public FakeLiveKitServer Server { get; }

    public FakeSignalSession Session { get; private set; } = null!;

    public LiveKitRoomConnection Room { get; private set; } = null!;

    /// <summary>Gets the SFU's side of the peer connection (a full rejoin needs a new one: <see cref="ReplaceSfuAsync"/>).</summary>
    public WebRtcPeerConnection Sfu { get; private set; }

    /// <summary>Gets the events the test skipped while waiting for others.</summary>
    public List<LiveKitRoomEvent> Seen { get; } = [];

    public static WebRtcPeerConnectionOptions PeerOptions(bool data = false, bool video = false, RtpCodecCapability[]? codecs = null) => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Srtp = new SrtpProvider(),
        FormatRules = AudioSdpFormatRules.WithRtx,
        Codecs = video ? new RtpCodecCapabilities { Audio = Opus, Video = codecs ?? Vp8AndH264 } : new RtpCodecCapabilities { Audio = Opus },
        BindAddress = IPAddress.Loopback,
        EnableDataChannelSection = data
    };

    /// <summary>Opens the SFU's negotiated channels, as LiveKit's server does for protocol 18 clients (transportmanager.go).</summary>
    public static (Task<DataChannel> Reliable, Task<DataChannel> Lossy) OpenServerChannels(WebRtcPeerConnection sfu) => (
        sfu.OpenDataChannelAsync(new DataChannelOptions { Id = 100, Label = "_reliable", Ordered = true }).AsTask(),
        sfu.OpenDataChannelAsync(new DataChannelOptions { Id = 101, Label = "_lossy", Ordered = false, MaxRetransmits = 0 }).AsTask());

    private void OpenSfuChannels()
    {
        if (Data)
        {
            (SfuReliable, SfuLossy) = OpenServerChannels(Sfu);
            _ = SfuReliable.Exception;
            _ = SfuLossy.Exception;
        }
    }

    public static async Task<RoomHarness> StartAsync(
        Func<LiveKitRoomOptions, LiveKitRoomOptions>? configure = null,
        JoinResponse? join = null,
        bool readEvents = true,
        bool data = false,
        bool video = false,
        RtpCodecCapability[]? codecs = null)
    {
        var server = new FakeLiveKitServer();
        var harness = new RoomHarness(server, data, video, codecs);
        LiveKitRoomOptions options = new()
        {
            Url = server.Url,
            Token = "test.token.value",
            PeerConnection = PeerOptions(video: video, codecs: codecs),
            JoinTimeout = TimeSpan.FromSeconds(10),
            Data = data
        };
        options = configure?.Invoke(options) ?? options;
        Task<LiveKitRoomConnection> connecting = LiveKitRoomConnection.ConnectAsync(options);
        harness.Session = await server.AcceptAsync();
        harness.Session.OnRequest = harness.OnClientRequest;
        await harness.Session.SendAsync(new SignalResponse { Join = join ?? FakeRoom.Join() });
        harness.Room = await connecting;
        harness.eventPump = readEvents ? harness.PumpEventsAsync() : Task.CompletedTask;
        harness.sfuPumps.Add(harness.PumpSfuAsync(harness.Sfu));
        return harness;
    }

    /// <summary>Waits for the client's next signal connection (a resume or a rejoin) and makes it the current session.</summary>
    public async Task<FakeSignalSession> NextSessionAsync(TimeSpan? timeout = null)
    {
        FakeSignalSession next = await Server.AcceptAsync(timeout ?? Timeout);
        next.OnRequest = OnClientRequest;
        Session = next;
        return next;
    }

    /// <summary>Replaces the SFU's side of the peer connection, as a full rejoin's new participant gets a new one.</summary>
    public async Task ReplaceSfuAsync()
    {
        WebRtcPeerConnection old = Sfu;
        Sfu = WebRtcPeerConnection.Create(PeerOptions(Data, Video));
        OpenSfuChannels();
        await old.DisposeAsync();
        sfuPumps.Add(PumpSfuAsync(Sfu));
    }

    /// <summary>Waits for the client's next offer.</summary>
    public async Task<SessionDescription> NextOfferAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? Timeout);
        try
        {
            return await offers.Reader.ReadAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("No offer arrived.");
        }
    }

    /// <summary>Returns true when an offer arrives within <paramref name="within"/>.</summary>
    public async Task<bool> OfferArrivesAsync(TimeSpan within)
    {
        try
        {
            await NextOfferAsync(within);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Answers as a peer that takes no simulcast.</summary>
    public Task<string> AnswerPlainAsync(SessionDescription offer) => AnswerAsync(offer, simulcast: false);

    /// <summary>
    /// The answer with the sizes of the offer taken, as the SFU takes them (RFC 8853 section 5.3): the library's own answers agree to
    /// no simulcast.
    /// </summary>
    public static string TakingSimulcast(string offer, string answer)
    {
        var taken = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string section in offer.Split("\r\nm=").Skip(1))
        {
            string[] lines = section.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            string? sent = lines.FirstOrDefault(line => line.StartsWith("a=simulcast:send ", StringComparison.Ordinal));
            if (sent is not null)
            {
                string rids = sent["a=simulcast:send ".Length..];
                taken[lines.Single(line => line.StartsWith("a=mid:", StringComparison.Ordinal))] =
                    string.Concat(rids.Split(';').Select(rid => "a=rid:" + rid + " recv\r\n")) + "a=simulcast:recv " + rids + "\r\n";
            }
        }

        foreach ((string mid, string lines) in taken)
        {
            answer = answer.Replace(mid + "\r\n", mid + "\r\n" + lines, StringComparison.Ordinal);
        }

        return answer;
    }

    /// <summary>
    /// Answers an offer as the SFU: every new m-line is answered in the opposite direction (the SFU sends where the client
    /// receives), and the answer carries <paramref name="midToTrack"/>.
    /// </summary>
    public async Task<string> AnswerAsync(SessionDescription offer, IReadOnlyDictionary<string, string>? midToTrack = null, uint? answerId = null, bool simulcast = true)
    {
        WebRtcRemoteOfferResult result = await Sfu.SetRemoteOfferAsync(offer.Sdp);
        Assert.Equal(WebRtcSessionStatus.Success, result.Status);
        Dictionary<string, SdpMediaDirection> offered = Directions(offer.Sdp);
        foreach (WebRtcTransceiver added in result.Added)
        {
            added.Direction = offered[added.Mid] switch
            {
                SdpMediaDirection.RecvOnly => SdpMediaDirection.SendOnly,
                SdpMediaDirection.SendOnly => SdpMediaDirection.RecvOnly,
                SdpMediaDirection.SendRecv => SdpMediaDirection.SendRecv,
                _ => SdpMediaDirection.Inactive
            };
        }

        WebRtcSessionDescription answer = await Sfu.CreateAnswerAsync();
        var message = new SessionDescription { Type = "answer", Sdp = answer.Sdp, Id = answerId ?? offer.Id };
        if (midToTrack is not null)
        {
            foreach ((string mid, string track) in midToTrack)
            {
                message.MidToTrackId[mid] = track;
            }
        }

        message.Sdp = simulcast ? TakingSimulcast(offer.Sdp, answer.Sdp) : answer.Sdp;
        await Session.SendAsync(new SignalResponse { Answer = message });
        return message.Sdp;
    }

    /// <summary>Waits for the next event of type <typeparamref name="T"/> that matches; others go to <see cref="Seen"/>.</summary>
    public async Task<T> NextEventAsync<T>(Func<T, bool>? match = null, TimeSpan? timeout = null)
        where T : LiveKitRoomEvent
    {
        using var cts = new CancellationTokenSource(timeout ?? Timeout);
        try
        {
            while (true)
            {
                LiveKitRoomEvent next = await events.Reader.ReadAsync(cts.Token);
                if (next is T typed && (match is null || match(typed)))
                {
                    return typed;
                }

                Seen.Add(next);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException)
        {
            throw new TimeoutException($"No {typeof(T).Name} arrived; seen: {string.Join(", ", Seen.Select(e => e.GetType().Name))}.");
        }
    }

    /// <summary>Returns the events that arrive within <paramref name="within"/>.</summary>
    public async Task<List<LiveKitRoomEvent>> CollectAsync(TimeSpan within)
    {
        var collected = new List<LiveKitRoomEvent>();
        using var cts = new CancellationTokenSource(within);
        try
        {
            while (true)
            {
                collected.Add(await events.Reader.ReadAsync(cts.Token));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException)
        {
            return collected;
        }
    }

    public static Dictionary<string, SdpMediaDirection> Directions(string sdp)
    {
        var directions = new Dictionary<string, SdpMediaDirection>(StringComparer.Ordinal);
        string? mid = null;
        SdpMediaDirection direction = SdpMediaDirection.SendRecv;
        foreach (string line in sdp.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                if (mid is not null)
                {
                    directions[mid] = direction;
                }

                mid = null;
                direction = SdpMediaDirection.SendRecv;
            }
            else if (line.StartsWith("a=mid:", StringComparison.Ordinal))
            {
                mid = line[6..];
            }
            else if (line is "a=sendonly" or "a=recvonly" or "a=sendrecv" or "a=inactive")
            {
                direction = line[2..] switch
                {
                    "sendonly" => SdpMediaDirection.SendOnly,
                    "recvonly" => SdpMediaDirection.RecvOnly,
                    "inactive" => SdpMediaDirection.Inactive,
                    _ => SdpMediaDirection.SendRecv
                };
            }
        }

        if (mid is not null)
        {
            directions[mid] = direction;
        }

        return directions;
    }

    /// <summary>Counts the m-lines of a kind (<c>audio</c>, <c>application</c>), and those with port 0.</summary>
    public static (int Live, int Rejected) Sections(string sdp, string kind)
    {
        int live = 0, rejected = 0;
        foreach (string line in sdp.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith($"m={kind} ", StringComparison.Ordinal))
            {
                if (line.StartsWith($"m={kind} 0 ", StringComparison.Ordinal))
                {
                    rejected++;
                }
                else
                {
                    live++;
                }
            }
        }

        return (live, rejected);
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        await Room.DisposeAsync();
        await Sfu.DisposeAsync();
        await Server.DisposeAsync();
        await eventPump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (Task pump in sfuPumps)
        {
            await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private void OnClientRequest(SignalRequest request)
    {
        switch (request.MessageCase)
        {
            case SignalRequest.MessageOneofCase.Offer:
                offers.Writer.TryWrite(request.Offer!);
                break;
            case SignalRequest.MessageOneofCase.Trickle:
                LiveKitCandidateInit init = JsonSerializer.Deserialize(request.Trickle!.CandidateInit, LiveKitJsonContext.Default.LiveKitCandidateInit)!;
                _ = Sfu.AddRemoteCandidateAsync(new WebRtcIceCandidate { Candidate = init.Candidate, SdpMid = init.SdpMid, UsernameFragment = init.UsernameFragment }).AsTask();
                break;
        }
    }

    private async Task PumpEventsAsync()
    {
        try
        {
            await foreach (LiveKitRoomEvent next in Room.ReadEventsAsync(stop.Token))
            {
                await events.Writer.WriteAsync(next);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            events.Writer.TryComplete();
        }
    }

    private async Task PumpSfuAsync(WebRtcPeerConnection sfu)
    {
        try
        {
            while (await sfu.ReadEventAsync(stop.Token) is { } next)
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
                    await Session.SendAsync(new SignalResponse { Trickle = new TrickleRequest { CandidateInit = json, Target = SignalTarget.Publisher } });
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException or IOException)
        {
        }
    }

    private sealed class SrtpProvider : IWebRtcPacketProtectorFactoryProvider
    {
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize) =>
            new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions { ReplayWindowSize = replayWindowSize });
    }
}
