#nullable enable

using System.Collections.Concurrent;
using System.Net;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.RealtimeMedia;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// Session recovery against a real SFU (<c>livekit-server</c> 1.14.1 in Docker, design T-S9 sections 6.4 and 12; the
/// clients use the server's TURN only, through the fixture's relay, so a test can cut media alone): an echo
/// agent's LiveKit call with a user survives (1) a cut signal connection (resume), (2) media dropped long enough for ICE
/// consent to fail (resume with an ICE restart), and (3) a forced full rejoin (the server's <c>RECONNECT</c> with
/// <c>STATE_MISMATCH</c>, injected through a test hook), and the user hears their echo at the T-S7 bar (SNR ≥ 30 dB)
/// afterwards; (4) with the server killed, the call fails with <see cref="CallFailure.ConnectionLost"/> once the
/// reconnect timeout passes.
/// </summary>
[Collection(LiveKitReconnectServerCollection.Name)]
public sealed class LiveKitReconnectionInteropTests(LiveKitReconnectServerFixture server, ITestOutputHelper output)
{
    private const int ToneFrames = 150;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [DockerFact]
    public async Task SignalConnectionCut_IsResumed_TheCallStays_AndTheEchoIsClearAfter()
    {
        await using EchoAgent agent = await EchoAgent.StartAsync(server, NewRoom(), output);
        await using EchoUser alice = await EchoUser.StartAsync(server, agent, "alice", output);
        double before = await alice.MeasureEchoAsync();
        output.WriteLine($"before: {before:F1} dB");

        var states = agent.WatchCallStates(alice.Call);

        // alice speaks throughout: the echo she hears shows how long the resume and its ICE restart interrupt the audio.
        long cut = System.Diagnostics.Stopwatch.GetTimestamp();
        Task speaking = alice.SpeakAsync(TimeSpan.FromSeconds(8));
        agent.Connection.SimulateSignalLoss();
        await WaitForAsync(() => agent.Log.Count(5487) >= 1, "the session to be recovered");
        Assert.Contains(agent.Log.Entries, e => e.Event.Id == 5487 && e.Message.Contains("Resume", StringComparison.Ordinal));
        await alice.Call.WaitForConnectedAsync().WaitAsync(Timeout);
        await WaitForAsync(() => alice.Call.State == CallState.Connected, "the call to connect again");
        Assert.Null(alice.Call.End);
        await WaitForAsync(() => states.Contains(CallState.Disconnected), "the call's disconnection to be read");
        Assert.Contains(CallState.Disconnected, states);

        // Media stayed on the old pair; the ICE restart moves it to the new one.
        await WaitForAsync(() => agent.Log.Count(5725) >= 1, "the ICE restart to select a new pair");
        await speaking.WaitAsync(Timeout);
        TimeSpan silence = alice.LongestSilence(cut);
        output.WriteLine($"the echo's longest silence across the resume: {silence.TotalMilliseconds:F0} ms; disturbed for {alice.DisturbedTime().TotalMilliseconds:F0} ms");
        Assert.True(silence < TimeSpan.FromMilliseconds(500), $"The echo stopped for {silence.TotalMilliseconds:F0} ms across the resume.");
        double after = await alice.MeasureEchoAsync();
        output.WriteLine($"after the resume: {after:F1} dB");
        Assert.True(after >= 30, $"alice's echo after the resume: {after:F1} dB.");
    }

    [DockerFact]
    public async Task MediaDropped_UntilConsentFails_IsResumedWithAnIceRestart_AndTheEchoIsClearAfter()
    {
        await using EchoAgent agent = await EchoAgent.StartAsync(server, NewRoom(), output);
        await using EchoUser alice = await EchoUser.StartAsync(server, agent, "alice", output);
        output.WriteLine($"before: {await alice.MeasureEchoAsync():F1} dB");
        ConcurrentQueue<CallState> states = agent.WatchCallStates(alice.Call);

        // ICE consent is degraded after 8 s without responses; the agent resumes 2 s later and restarts ICE.
        server.BlockMedia = true;
        Task speaking;
        long unblocked;
        try
        {
            await WaitForAsync(() => agent.Log.Count(5484) >= 1, "the media loss to start a recovery", TimeSpan.FromSeconds(20));
            await Task.Delay(1000);

            // alice speaks from here on: how soon she hears her echo again shows how fast the audio recovers.
            speaking = alice.SpeakAsync(TimeSpan.FromSeconds(12));
        }
        finally
        {
            server.BlockMedia = false;
            unblocked = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        await WaitForAsync(() => agent.Log.Count(5487) >= 1, "the session to be recovered", TimeSpan.FromSeconds(40));
        Assert.Contains(agent.Log.Entries, e => e.Event.Id == 5484 && e.Message.Contains("media was disconnected", StringComparison.Ordinal));
        Assert.Contains(agent.Log.Entries, e => e.Event.Id == 5487 && e.Message.Contains("Resume", StringComparison.Ordinal));
        Assert.True(agent.Log.Count(5724) >= 1, "The agent's peer connection did not restart ICE.");
        await WaitForAsync(() => agent.Log.Count(5725) >= 1, "the ICE restart to select a new pair");
        await WaitForAsync(() => alice.Call.State == CallState.Connected, "the call to connect again");
        Assert.Null(alice.Call.End);
        await WaitForAsync(() => states.Contains(CallState.Disconnected), "the call's disconnection to be read");
        Assert.Contains(CallState.Disconnected, states);

        // alice's own session was lost too and recovers; then her echo is clear again.
        await WaitForAsync(() => alice.Participant.Room.State == LiveKitRoomConnectionState.Connected, "alice to recover", TimeSpan.FromSeconds(40));
        await speaking.WaitAsync(Timeout);
        TimeSpan back = alice.FirstLoudAfter(unblocked);
        output.WriteLine($"the echo was heard again {back.TotalMilliseconds:F0} ms after media was let through; then its longest silence was {alice.LongestSilence(unblocked).TotalMilliseconds:F0} ms");
        double after = await alice.MeasureEchoAsync();
        output.WriteLine($"after the media drop: {after:F1} dB");
        Assert.True(after >= 30, $"alice's echo after the media drop: {after:F1} dB.");
    }

    [DockerFact]
    public async Task ForcedFullRejoin_KeepsTheCallByIdentity_AndTheEchoIsClearOnTheRepublishedTrack()
    {
        await using EchoAgent agent = await EchoAgent.StartAsync(server, NewRoom(), output);
        await using EchoUser alice = await EchoUser.StartAsync(server, agent, "alice", output);
        output.WriteLine($"before: {await alice.MeasureEchoAsync():F1} dB");
        string participantSid = agent.Connection.LocalParticipant.Sid;
        string trackSid = alice.Call.PublishedTrack!.Sid;
        ConcurrentQueue<CallState> states = agent.WatchCallStates(alice.Call);

        await agent.Connection.SimulateServerLeaveAsync(LiveKitLeaveAction.Reconnect, LiveKitDisconnectReason.StateMismatch);
        await WaitForAsync(() => agent.Log.Count(5487) >= 1, "the rejoin to complete");
        Assert.Contains(agent.Log.Entries, e => e.Event.Id == 5487 && e.Message.Contains("Rejoin", StringComparison.Ordinal));
        await WaitForAsync(() => alice.Call.State == CallState.Connected, "the call to connect again");
        Assert.Null(alice.Call.End);
        Assert.Same(alice.Call, await agent.CallAsync("alice"));
        await WaitForAsync(() => states.Contains(CallState.Disconnected), "the call's disconnection to be read");
        Assert.Contains(CallState.Disconnected, states);
        Assert.NotEqual(participantSid, agent.Connection.LocalParticipant.Sid);
        Assert.NotEqual(trackSid, alice.Call.PublishedTrack!.Sid);
        Assert.Equal(1, agent.Log.Count(5529));

        // alice now hears the agent's republished track.
        await alice.FollowEchoTrackAsync();
        double after = await alice.MeasureEchoAsync();
        output.WriteLine($"after the rejoin: {after:F1} dB");
        Assert.True(after >= 30, $"alice's echo after the rejoin: {after:F1} dB.");
    }

    [DockerFact]
    public async Task ServerKilled_TheCallFailsWithConnectionLost_AfterTheReconnectTimeout()
    {
        await using EchoAgent agent = await EchoAgent.StartAsync(server, NewRoom(), output, reconnectTimeout: TimeSpan.FromSeconds(8));
        await using EchoUser alice = await EchoUser.StartAsync(server, agent, "alice", output);
        LiveKitCall call = alice.Call;
        try
        {
            await server.KillAsync();
            await WaitForAsync(() => call.State == CallState.Disconnected || call.End is not null, "the call to lose its session");
            await call.WaitForEndAsync().WaitAsync(Timeout);
            Assert.Equal(CallEnd.Failed, call.End);
            Assert.Equal(CallFailure.ConnectionLost, call.Failure);
            Assert.True(agent.Log.Count(5486) >= 2, "Fewer than two attempts failed.");
            Assert.Equal(1, agent.Log.Count(5488));
            Assert.Equal(LiveKitRoomDisconnectKind.ReconnectFailed, agent.Room.Disconnect!.Kind);
        }
        finally
        {
            await server.StartAsync();
        }
    }

    private static string NewRoom() => "hpd-reconnect-" + Guid.NewGuid().ToString("N")[..8];

    private static async Task WaitForAsync(Func<bool> condition, string what, TimeSpan? within = null)
    {
        using var timeout = new CancellationTokenSource(within ?? Timeout);
        while (!condition())
        {
            try
            {
                await Task.Delay(50, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }
        }
    }

    /// <summary>An agent that echoes what each caller says, in one room joined on demand.</summary>
    private sealed class EchoAgent : IAsyncDisposable
    {
        private EchoAgent(CallHost host, LiveKitRooms rooms, LiveKitRoom room, EventCapture log)
        {
            Host = host;
            Rooms = rooms;
            Room = room;
            Log = log;
        }

        public CallHost Host { get; }

        public LiveKitRooms Rooms { get; }

        public LiveKitRoom Room { get; }

        public EventCapture Log { get; }

        /// <summary>Gets the room client under the agent's room, for the test hooks.</summary>
        public LiveKitRoomConnection Connection => ((LiveKitConnectionMembership)Room.Membership).Connection;

        public static async Task<EchoAgent> StartAsync(LiveKitReconnectServerFixture server, string room, ITestOutputHelper output, TimeSpan? reconnectTimeout = null)
        {
            var log = new EventCapture(line => output.WriteLine($"agent {line}"));
            var host = new CallHost(EchoAsync, new CallHostOptions { LoggerFactory = log });
            var rooms = new LiveKitRooms(host, new LiveKitOptions
            {
                Url = server.Url,
                ApiKey = LiveKitServerFixture.ApiKey,
                ApiSecret = LiveKitServerFixture.ApiSecret,
                Calls = RealtimeMediaDefaults.LiveKit with
                {
                    BindAddress = IPAddress.Loopback,
                    JitterBuffer = new HPD.Media.Rtp.RtpJitterBufferOptions(),
                    IcePolicy = HPD.Media.WebRTC.IceGatheringPolicy.RelayOnly
                },
                ReconnectTimeout = reconnectTimeout ?? TimeSpan.FromMinutes(1),
                LoggerFactory = log
            });
            LiveKitRoom joined = await rooms.JoinAsync(room, new LiveKitJoinOptions { LeaveWhenEmpty = false });
            return new EchoAgent(host, rooms, joined, log);
        }

        public async Task<LiveKitCall> CallAsync(string identity)
        {
            string id = $"lk:{Room.Name}:{identity}";
            using var timeout = new CancellationTokenSource(Timeout);
            Call? call;
            while (!Host.TryGetCall(id, out call))
            {
                await Task.Delay(20, timeout.Token);
            }

            return (LiveKitCall)call;
        }

        /// <summary>Records every state the call takes from now on.</summary>
        /// <remarks>
        /// It reads the call's state changes rather than sampling <see cref="Call.State"/>: on a fast host a resume passes
        /// through <see cref="CallState.Disconnected"/> in a few milliseconds, between two samples.
        /// </remarks>
        public ConcurrentQueue<CallState> WatchCallStates(LiveKitCall call)
        {
            var states = new ConcurrentQueue<CallState>();
            IAsyncEnumerator<CallState> changes = call.ReadStateChangesAsync().GetAsyncEnumerator();

            // The first read subscribes and returns the current state, which is not a change; it completes at once.
            if (!changes.MoveNextAsync().AsTask().GetAwaiter().GetResult())
            {
                return states;
            }

            _ = Task.Run(async () =>
            {
                await using (changes)
                {
                    while (await changes.MoveNextAsync())
                    {
                        states.Enqueue(changes.Current);
                    }
                }
            });
            return states;
        }

        public async ValueTask DisposeAsync()
        {
            await Rooms.DisposeAsync();
            await Host.DisposeAsync();
        }

        private static async Task EchoAsync(Call call, CancellationToken cancellationToken)
        {
            await foreach (AudioFrame frame in call.Audio.ReadAsync(cancellationToken))
            {
                call.Audio.Outbound.TryWrite(frame);
            }
        }
    }

    /// <summary>A user in the agent's room: speaks a tone on their microphone and hears the agent's track for them.</summary>
    private sealed class EchoUser : IAsyncDisposable
    {
        private readonly EchoAgent agent;
        private readonly ITestOutputHelper output;
        private readonly PcmCapture heard = new();
        private AudioPipeline? hears;
        private AudioPipeline speaks = null!;
        private string echoTrackSid = "";

        private EchoUser(EchoAgent agent, InteropParticipant participant, ITestOutputHelper output)
        {
            this.agent = agent;
            this.output = output;
            Participant = participant;
        }

        public InteropParticipant Participant { get; }

        public LiveKitCall Call { get; private set; } = null!;

        public static async Task<EchoUser> StartAsync(LiveKitReconnectServerFixture server, EchoAgent agent, string identity, ITestOutputHelper output)
        {
            InteropParticipant participant = await InteropParticipant.JoinAsync(server.Url, agent.Room.Name, identity, output,
                options => options with
                {
                    Subscriptions = new() { Audio = new() { Participants = p => p.Kind == LiveKitParticipantKind.Agent } },
                    PeerConnection = options.PeerConnection with { IcePolicy = HPD.Media.WebRTC.IceGatheringPolicy.RelayOnly }
                });
            var user = new EchoUser(agent, participant, output);
            user.Call = await agent.CallAsync(identity);
            await user.Call.WaitForConnectedAsync().WaitAsync(Timeout);
            await user.FollowEchoTrackAsync();
            await participant.Room.WaitForMediaConnectedAsync().WaitAsync(Timeout);
            LiveKitLocalTrack mic = await participant.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = identity + "-mic", Name = identity });
            user.speaks = InteropAudio.StartPipeline(mic.Transceiver, null);
            using var timeout = new CancellationTokenSource(Timeout);
            while (!user.Call.Room.RemoteTracksOf(identity).Any())
            {
                await Task.Delay(20, timeout.Token);
            }

            return user;
        }

        /// <summary>Receives the agent's track for this user (again after the agent republished it).</summary>
        public async Task FollowEchoTrackAsync()
        {
            string name = "hpd:" + Participant.Identity;
            LiveKitRemoteTrack track = (await Participant.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>(
                e => e.Track.Info.Name == name && e.Track.TrackSid != echoTrackSid, Timeout)).Track;
            echoTrackSid = track.TrackSid;
            if (hears is not null)
            {
                await hears.DisposeAsync();
            }

            await Participant.Room.WaitForMediaConnectedAsync().WaitAsync(Timeout);
            hears = InteropAudio.StartPipeline(track.Transceiver, heard);
        }

        /// <summary>Speaks a 600 Hz tone for <paramref name="duration"/>, its echo captured from now on.</summary>
        public Task SpeakAsync(TimeSpan duration)
        {
            heard.Clear();
            return InteropAudio.StreamToneAsync(speaks.OutboundAudio!, 600, (int)(duration.TotalMilliseconds / 20));
        }

        /// <summary>Gets the longest time the echo was not heard from <paramref name="since"/> on (a <see cref="System.Diagnostics.Stopwatch"/> timestamp).</summary>
        public TimeSpan LongestSilence(long since) => heard.LongestSilence(since) ?? throw new InvalidOperationException("No echo was heard.");

        /// <summary>Gets the time from <paramref name="since"/> (a <see cref="System.Diagnostics.Stopwatch"/> timestamp) until the echo was heard.</summary>
        public TimeSpan FirstLoudAfter(long since) => heard.FirstLoudAfter(since) ?? throw new InvalidOperationException("No echo was heard.");

        /// <summary>Gets how long the echo captured since the last <see cref="SpeakAsync"/> was disturbed.</summary>
        public TimeSpan DisturbedTime() => InteropAudio.DisturbedTime(heard.Samples(), 600);

        /// <summary>Speaks a 600 Hz tone and returns the SNR of its echo.</summary>
        public async Task<double> MeasureEchoAsync()
        {
            heard.Clear();
            await InteropAudio.StreamToneAsync(speaks.OutboundAudio!, 600, ToneFrames).WaitAsync(Timeout);
            await Task.Delay(800);
            double snr = InteropAudio.Snr(heard.Samples(), 600);
            output.WriteLine($"{Participant.Identity} -> agent -> {Participant.Identity} 600 Hz at {snr:F1} dB; the call received {Call.Audio.Statistics.ReceivedPackets} packets");
            return snr;
        }

        public async ValueTask DisposeAsync()
        {
            if (hears is not null)
            {
                await hears.DisposeAsync();
            }

            if (speaks is not null)
            {
                await speaks.DisposeAsync();
            }

            await Participant.DisposeAsync();
        }
    }
}
