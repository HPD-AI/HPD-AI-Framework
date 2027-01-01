#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using HPD.Calls;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>
/// A <see cref="CallHost"/> and <see cref="LiveKitRooms"/> against the in-process signal server, each joined room served
/// by a <see cref="ScriptedSfu"/>. Handlers wait for their call to end unless the test gives its own.
/// </summary>
internal sealed class CallsHarness : IAsyncDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly List<ScriptedSfu> sfus = [];

    private CallsHarness(FakeLiveKitServer server, FakeTwirpServer twirp, CallHost host, LiveKitRooms rooms, LogCapture logs)
    {
        Server = server;
        Twirp = twirp;
        Host = host;
        Rooms = rooms;
        Logs = logs;
    }

    public FakeLiveKitServer Server { get; }

    /// <summary>Gets the server API (Twirp) the rooms' server client talks to, with the same API key and secret.</summary>
    public FakeTwirpServer Twirp { get; }

    public CallHost Host { get; }

    public LiveKitRooms Rooms { get; }

    public LogCapture Logs { get; }

    /// <summary>Gets every call that ended, in order (the host's <see cref="CallHostOptions.CallEnded"/>).</summary>
    public ConcurrentQueue<Call> Ended { get; } = new();

    public static CallsHarness Create(
        Func<LiveKitOptions, LiveKitOptions>? configure = null,
        Func<CallHostOptions, CallHostOptions>? host = null,
        CallHandler? handler = null)
    {
        var server = new FakeLiveKitServer();
        var logs = new LogCapture();
        CallsHarness? harness = null;
        var hostOptions = new CallHostOptions
        {
            LoggerFactory = logs,
            CallEnded = call => harness!.Ended.Enqueue(call)
        };
        hostOptions = host?.Invoke(hostOptions) ?? hostOptions;
        var audioHost = new CallHost(handler ?? (static (call, ct) => call.WaitForEndAsync(CancellationToken.None)), hostOptions);
        LiveKitOptions options = new()
        {
            Url = server.Url,
            ApiKey = "APItest",
            ApiSecret = "test-secret-of-at-least-thirty-two-characters",
            Calls = RealtimeMediaDefaults.LiveKit with { BindAddress = IPAddress.Loopback },
            LoggerFactory = logs
        };
        options = configure?.Invoke(options) ?? options;
        var twirp = new FakeTwirpServer();
        LiveKitServerClient? api = string.IsNullOrEmpty(options.ApiKey) || string.IsNullOrEmpty(options.ApiSecret)
            ? null
            : new LiveKitServerClient(new LiveKitServerOptions
            {
                Url = options.Url,
                ApiKey = options.ApiKey,
                ApiSecret = options.ApiSecret,
                HttpClient = twirp.Client,
                RetryDelay = TimeSpan.FromMilliseconds(1),
                LoggerFactory = logs
            });
        harness = new CallsHarness(server, twirp, audioHost, new LiveKitRooms(audioHost, options, api), logs);
        return harness;
    }

    /// <summary>
    /// Serves the next room join (one the code under test starts, such as a dial): accepts the signal connection, scripts its
    /// SFU, and answers with a join response for <paramref name="room"/> with <paramref name="others"/> in it.
    /// </summary>
    /// <remarks>
    /// The returned SFU's <see cref="ScriptedSfu.Room"/> is set once the room shows up in <see cref="LiveKitRooms.Rooms"/>
    /// when <paramref name="waitForRoom"/> is true; a caller whose room may already be gone again sets it itself.
    /// </remarks>
    public async Task<ScriptedSfu> AcceptRoomAsync(string room, bool waitForRoom, params ParticipantInfo[] others)
    {
        FakeSignalSession session = await Server.AcceptAsync(Timeout);
        var sfu = new ScriptedSfu(session);
        sfu.Start();
        JoinResponse join = FakeRoom.Join(0, 0, others);
        join.Room!.Name = room;
        join.Room.Sid = "RM_" + room;
        await session.SendAsync(new SignalResponse { Join = join });
        if (waitForRoom)
        {
            using var timeout = new CancellationTokenSource(Timeout);
            LiveKitRoom? joined;
            while ((joined = Rooms.Rooms.FirstOrDefault(r => r.Name == room)) is null)
            {
                await Task.Delay(20, timeout.Token);
            }

            sfu.Room = joined;
        }

        lock (sfus)
        {
            sfus.Add(sfu);
        }

        return sfu;
    }

    /// <summary>Joins a room on demand: the server's join response is <paramref name="join"/> (by default an empty room).</summary>
    public async Task<ScriptedSfu> JoinAsync(JoinResponse? join = null, LiveKitJoinOptions? options = null, Action<ScriptedSfu>? setup = null)
    {
        join ??= FakeRoom.Join();
        Task<LiveKitRoom> joining = Rooms.JoinAsync(join.Room!.Name, options).AsTask();
        Task<FakeSignalSession> accepting = Server.AcceptAsync();

        // A join that fails before it connects (no Opus, a bad token) fails the test with its own reason, not as a
        // signal connection that never arrived.
        if (await Task.WhenAny(accepting, joining) == joining && !accepting.IsCompleted)
        {
            await joining;
            throw new InvalidOperationException("The room joined without connecting to the signal server.");
        }

        FakeSignalSession session = await accepting;
        var sfu = new ScriptedSfu(session);
        setup?.Invoke(sfu);
        sfu.Start();
        await session.SendAsync(new SignalResponse { Join = join });
        sfu.Room = await joining.WaitAsync(Timeout);
        lock (sfus)
        {
            sfus.Add(sfu);
        }

        return sfu;
    }

    /// <summary>Waits until the host runs a call with the id, and returns it.</summary>
    public async Task<LiveKitCall> CallAsync(string identity, string room = FakeRoom.RoomName)
    {
        string id = $"lk:{room}:{identity}";
        using var timeout = new CancellationTokenSource(Timeout);
        while (!Host.TryGetCall(id, out _))
        {
            await Task.Delay(20, timeout.Token);
        }

        Host.TryGetCall(id, out Call? call);
        return (LiveKitCall)call!;
    }

    /// <summary>Waits until the call with the id has ended and returns it.</summary>
    public async Task<Call> EndedCallAsync(string identity, string room = FakeRoom.RoomName)
    {
        string id = $"lk:{room}:{identity}";
        using var timeout = new CancellationTokenSource(Timeout);
        while (true)
        {
            Call? ended = Ended.LastOrDefault(call => call.Id == id);
            if (ended is not null)
            {
                return ended;
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    public static async Task EventuallyAsync(Func<bool> condition, string because)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            try
            {
                await Task.Delay(20, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail(because);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Rooms.DisposeAsync();
        await Host.DisposeAsync();
        ScriptedSfu[] all;
        lock (sfus)
        {
            all = [.. sfus];
        }

        foreach (ScriptedSfu sfu in all)
        {
            await sfu.DisposeAsync();
        }

        await Server.DisposeAsync();
        Twirp.Dispose();
    }
}

/// <summary>
/// The server's side of one room membership, scripted like LiveKit's SFU: it answers every offer with a real peer
/// connection (sending on the m-lines the client receives on, receiving on the ones it publishes), maps subscribed tracks to
/// receive m-lines (asking for more with <c>MediaSectionsRequirement</c>), publishes added tracks at once (as the server
/// does, before the offer), answers metadata updates, opens the negotiated data channels <c>_reliable</c> and <c>_lossy</c> on
/// its SCTP association, and records every request for the test.
/// </summary>
internal sealed class ScriptedSfu : IAsyncDisposable
{
    private readonly Channel<SignalRequest> inbox = Channel.CreateUnbounded<SignalRequest>();
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<string, string> midToTrack = new(StringComparer.Ordinal);
    private readonly List<string> wanted = [];
    private readonly Dictionary<string, TaskCompletionSource> heldPublishes = new(StringComparer.Ordinal);
    private int trackCounter;
    private Task pump = Task.CompletedTask;
    private Task sfuEvents = Task.CompletedTask;

    public ScriptedSfu(FakeSignalSession session)
    {
        Session = session;
        Sfu = WebRtcPeerConnection.Create(RoomHarness.PeerOptions(data: true, video: true));
        (Reliable, Lossy) = RoomHarness.OpenServerChannels(Sfu);
        _ = Reliable.Exception;
        _ = Lossy.Exception;
        session.OnRequest = request => inbox.Writer.TryWrite(request);
    }

    /// <summary>Gets the SFU's <c>_reliable</c> channel, open once the client's data channel section is negotiated and SCTP is up.</summary>
    public Task<HPD.Media.Sctp.DataChannel> Reliable { get; }

    /// <summary>Gets the SFU's <c>_lossy</c> channel.</summary>
    public Task<HPD.Media.Sctp.DataChannel> Lossy { get; }

    /// <summary>Gets the current signal connection (a resume moves it: <see cref="Resume"/>).</summary>
    public FakeSignalSession Session { get; private set; }

    public WebRtcPeerConnection Sfu { get; }

    public LiveKitRoom Room { get; set; } = null!;

    /// <summary>Gets the requests as they arrived.</summary>
    public ConcurrentQueue<SignalRequest> Requests { get; } = new();

    /// <summary>Gets the track sids by cid of the tracks the client published.</summary>
    public ConcurrentDictionary<string, string> PublishedSids { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets a value indicating whether added tracks wait for <see cref="ReleasePublish"/> before they are published.</summary>
    public bool HoldPublishes { get; set; }

    /// <summary>Gets or sets the source whose added tracks wait for <see cref="ReleasePublish"/>, the others published at once.</summary>
    public TrackSource? HoldSource { get; set; }

    /// <summary>Gets or sets the source the server refuses to publish (<c>NOT_ALLOWED</c>, as a token without it gets), or null.</summary>
    public TrackSource? RefuseSource { get; set; }

    /// <summary>Gets or sets the reason metadata updates are refused with, or null to accept them.</summary>
    public RequestResponse.Types.Reason? RefuseMetadata { get; set; }

    public IEnumerable<SubscriptionPermission> Permissions => Requests.Where(r => r.SubscriptionPermission is not null).Select(r => r.SubscriptionPermission!);

    public IEnumerable<UpdateSubscription> Subscriptions => Requests.Where(r => r.Subscription is not null).Select(r => r.Subscription!);

    public IEnumerable<AddTrackRequest> AddedTracks => Requests.Where(r => r.AddTrack is not null).Select(r => r.AddTrack!);

    public SubscriptionPermission? LastPermission => Permissions.LastOrDefault();

    public void Start()
    {
        pump = PumpAsync();
        sfuEvents = PumpSfuAsync();
    }

    /// <summary>The client resumed on a new signal connection: the same SFU serves it from now on.</summary>
    public void Resume(FakeSignalSession resumed)
    {
        Session = resumed;
        resumed.OnRequest = request => inbox.Writer.TryWrite(request);
    }

    public Task SendAsync(SignalResponse response) => Session.SendAsync(response);

    public Task UpdateAsync(params ParticipantInfo[] participants) => Session.SendAsync(FakeRoom.Update(participants));

    /// <summary>Sends a participant's departure.</summary>
    public Task LeaveAsync(string sid, string identity, DisconnectReason reason, uint version = 100)
    {
        ParticipantInfo left = FakeRoom.Participant(sid, identity, version: version, state: ParticipantInfo.Types.State.Disconnected);
        left.DisconnectReason = reason;
        return UpdateAsync(left);
    }

    /// <summary>Publishes a held track.</summary>
    public void ReleasePublish(string cid)
    {
        lock (heldPublishes)
        {
            if (!heldPublishes.TryGetValue(cid, out TaskCompletionSource? held))
            {
                held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                heldPublishes[cid] = held;
            }

            held.TrySetResult();
        }
    }

    /// <summary>Gets the SFU's transceiver on the m-line of a client track (the client's mid).</summary>
    public WebRtcTransceiver TransceiverOf(string mid) => Sfu.Transceivers.Single(t => t.Mid == mid);

    /// <summary>Gets the mid the SFU sends a subscribed track on, once mapped.</summary>
    public async Task<string> MidOfAsync(string trackSid)
    {
        using var timeout = new CancellationTokenSource(CallsHarness.Timeout);
        while (true)
        {
            lock (midToTrack)
            {
                foreach ((string mid, string track) in midToTrack)
                {
                    if (track == trackSid)
                    {
                        return mid;
                    }
                }
            }

            await Task.Delay(20, timeout.Token);
        }
    }

    public async Task<SignalRequest> NextAsync(Func<SignalRequest, bool> match, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? CallsHarness.Timeout);
        while (true)
        {
            SignalRequest? found = Requests.FirstOrDefault(match);
            if (found is not null)
            {
                return found;
            }

            try
            {
                await Task.Delay(20, cts.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("No matching request arrived; seen: " + string.Join(", ", Requests.Select(r => r.MessageCase)));
            }
        }
    }

    public async Task<bool> ArrivesAsync(Func<SignalRequest, bool> match, TimeSpan within)
    {
        try
        {
            await NextAsync(match, within);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        inbox.Writer.TryComplete();
        await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Sfu.DisposeAsync();
        await sfuEvents.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task PumpAsync()
    {
        await foreach (SignalRequest request in inbox.Reader.ReadAllAsync())
        {
            Requests.Enqueue(request);
            try
            {
                await HandleAsync(request);
            }
            catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The client left; later requests have nothing to answer.
            }
        }
    }

    private async Task HandleAsync(SignalRequest request)
    {
        switch (request.MessageCase)
        {
            case SignalRequest.MessageOneofCase.Offer:
                await AnswerAsync(request.Offer!);
                break;
            case SignalRequest.MessageOneofCase.Trickle:
                LiveKitCandidateInit init = JsonSerializer.Deserialize(request.Trickle!.CandidateInit, LiveKitJsonContext.Default.LiveKitCandidateInit)!;
                await Sfu.AddRemoteCandidateAsync(new WebRtcIceCandidate { Candidate = init.Candidate, SdpMid = init.SdpMid, UsernameFragment = init.UsernameFragment });
                break;
            case SignalRequest.MessageOneofCase.AddTrack:
                _ = PublishAsync(request.AddTrack!);
                break;
            case SignalRequest.MessageOneofCase.Subscription:
                UpdateSubscription subscription = request.Subscription!;
                bool more = false;
                var added = new List<string>();
                lock (midToTrack)
                {
                    foreach (string sid in subscription.TrackSids)
                    {
                        if (subscription.Subscribe)
                        {
                            if (!wanted.Contains(sid))
                            {
                                wanted.Add(sid);
                                added.Add(sid);
                                more = true;
                            }
                        }
                        else
                        {
                            wanted.Remove(sid);
                        }
                    }
                }

                // The client re-offers on any requirement; the answer maps (or unmaps) the tracks.
                await Session.SendAsync(new SignalResponse { MediaSectionsRequirement = Requirement(more ? added : []) });
                break;
            case SignalRequest.MessageOneofCase.UpdateMetadata:
                await Session.SendAsync(new SignalResponse
                {
                    RequestResponse = new RequestResponse
                    {
                        RequestId = request.UpdateMetadata!.RequestId,
                        Reason = RefuseMetadata ?? RequestResponse.Types.Reason.Ok,
                        Message = RefuseMetadata is null ? "" : "refused by the test",
                        UpdateMetadata = request.UpdateMetadata
                    }
                });
                break;
        }
    }

    private async Task PublishAsync(AddTrackRequest add)
    {
        if (RefuseSource == add.Source)
        {
            await Session.SendAsync(new SignalResponse
            {
                RequestResponse = new RequestResponse { Reason = RequestResponse.Types.Reason.NotAllowed, Message = "refused by the test", AddTrack = add }
            });
            return;
        }

        if (HoldPublishes || HoldSource == add.Source)
        {
            TaskCompletionSource held;
            lock (heldPublishes)
            {
                if (!heldPublishes.TryGetValue(add.Cid, out held!))
                {
                    held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    heldPublishes[add.Cid] = held;
                }
            }

            await held.Task.WaitAsync(stop.Token);
        }

        string sid = "TR_pub" + Interlocked.Increment(ref trackCounter).ToString(System.Globalization.CultureInfo.InvariantCulture);
        PublishedSids[add.Cid] = sid;
        await Session.SendAsync(new SignalResponse
        {
            TrackPublished = new TrackPublishedResponse
            {
                Cid = add.Cid,
                Track = new TrackInfo { Sid = sid, Type = add.Type, Source = add.Source, Name = add.Name, MimeType = add.Type == TrackType.Video ? "video/vp8" : "audio/opus" }
            }
        });
    }

    private async Task AnswerAsync(SessionDescription offer)
    {
        WebRtcRemoteOfferResult result = await Sfu.SetRemoteOfferAsync(offer.Sdp);
        Assert.Equal(WebRtcSessionStatus.Success, result.Status);
        Dictionary<string, SdpMediaDirection> offered = RoomHarness.Directions(offer.Sdp);
        HashSet<string> rejected = RejectedMids(offer.Sdp);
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

        var deficit = new List<string>();
        Dictionary<string, string> kinds = MediaKinds(offer.Sdp);
        var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (midToTrack)
        {
            foreach (string mid in midToTrack.Keys.ToList())
            {
                if (!wanted.Contains(midToTrack[mid]) || rejected.Contains(mid) || !offered.ContainsKey(mid))
                {
                    midToTrack.Remove(mid);
                }
            }

            foreach (string sid in wanted)
            {
                if (midToTrack.ContainsValue(sid))
                {
                    continue;
                }

                string kind = IsVideoSid(sid) ? "video" : "audio";
                string? mid = offered
                    .Where(entry => entry.Value == SdpMediaDirection.RecvOnly && kinds.GetValueOrDefault(entry.Key) == kind &&
                        !rejected.Contains(entry.Key) && !midToTrack.ContainsKey(entry.Key))
                    .Select(entry => entry.Key)
                    .FirstOrDefault();
                if (mid is null)
                {
                    deficit.Add(sid);
                }
                else
                {
                    midToTrack[mid] = sid;
                }
            }

            foreach ((string mid, string sid) in midToTrack)
            {
                mapping[mid] = sid;
            }
        }

        WebRtcSessionDescription answer = await Sfu.CreateAnswerAsync();
        var message = new SessionDescription { Type = "answer", Sdp = RoomHarness.TakingSimulcast(offer.Sdp, answer.Sdp), Id = offer.Id };
        foreach ((string mid, string sid) in mapping)
        {
            message.MidToTrackId[mid] = sid;
        }

        await Session.SendAsync(new SignalResponse { Answer = message });
        if (deficit.Count > 0)
        {
            await Session.SendAsync(new SignalResponse { MediaSectionsRequirement = Requirement(deficit) });
        }
    }

    // A test's video track sids begin with TR_v: the SFU asks for a section of the right kind.
    private static bool IsVideoSid(string sid) => sid.StartsWith("TR_v", StringComparison.Ordinal);

    private static MediaSectionsRequirement Requirement(List<string> sids) => new()
    {
        NumAudios = (uint)sids.Count(sid => !IsVideoSid(sid)),
        NumVideos = (uint)sids.Count(IsVideoSid)
    };

    private static Dictionary<string, string> MediaKinds(string sdp)
    {
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        string kind = "";
        foreach (string line in sdp.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                kind = line[2..line.IndexOf(' ')];
            }
            else if (line.StartsWith("a=mid:", StringComparison.Ordinal))
            {
                kinds[line[6..]] = kind;
            }
        }

        return kinds;
    }

    private static HashSet<string> RejectedMids(string sdp)
    {
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        bool portZero = false;
        foreach (string line in sdp.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                string[] parts = line.Split(' ');
                portZero = parts.Length > 1 && parts[1] == "0";
            }
            else if (line.StartsWith("a=mid:", StringComparison.Ordinal) && portZero)
            {
                rejected.Add(line[6..]);
            }
        }

        return rejected;
    }

    private async Task PumpSfuAsync()
    {
        try
        {
            while (await Sfu.ReadEventAsync(stop.Token) is { } next)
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
}
