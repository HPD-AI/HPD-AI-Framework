#nullable enable

using System.Collections.Concurrent;
using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.RealtimeMedia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// LiveKit calls through a real SFU (<c>livekit-server</c> 1.13.11 in Docker, design T-S9 sections 7 and 12): a hosted
/// application (<c>AddAudioCalls&lt;EchoHandler&gt;().AddLiveKit</c>) joins a room, and raw room clients play the users. A user
/// hears their own echo at the T-S7 bar (SNR ≥ 30 dB) on a private track; a second user gets their own call and cannot hear
/// the first one's track; a recorder (egress) hears every track; users leaving, room deletion and host stop end the calls as
/// the ending table says; a host at <c>MaxCalls</c> refuses the second user.
/// </summary>
[Collection(LiveKitServerCollection.Name)]
public sealed class LiveKitCallsInteropTests(LiveKitServerFixture server, ITestOutputHelper output)
{
    private const int ToneFrames = 150;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [DockerFact]
    public async Task User_HearsTheirEcho_AtHighSnr_AndASecondUser_GetsTheirOwnCall_WithoutHearingTheFirst()
    {
        string room = NewRoom();
        await using HostedAgent agent = await HostedAgent.StartAsync(server, room, output);
        await using InteropParticipant alice = await JoinUserAsync(room, "alice");

        LiveKitAudioCall aliceCall = await agent.CallAsync(room, "alice");
        await aliceCall.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.Equal("livekit", aliceCall.Route);
        Assert.Equal("alice", aliceCall.From!.UserId);
        Assert.Equal($"livekit:{room}", aliceCall.To!.Uri);

        // alice speaks; the agent's call for her echoes it on her private track, which she hears.
        LiveKitRemoteAudioTrack echoTrack = (await alice.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.Info.Name == "hpd:alice", Timeout)).Track;
        await alice.Room.WaitForMediaConnectedAsync().WaitAsync(Timeout);
        LiveKitLocalAudioTrack aliceMic = await alice.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "alice-mic", Name = "alice" });
        var heard = new PcmCapture();
        await using RtpAudioSession aliceHears = await InteropAudio.StartSessionAsync(echoTrack.Transceiver, heard);
        await using RtpAudioSession aliceSpeaks = await InteropAudio.StartSessionAsync(aliceMic.Transceiver, null);
        await HostedAgent.WaitForTrackAsync(aliceCall);
        await InteropAudio.StreamToneAsync(aliceSpeaks.OutboundAudio!, 600, ToneFrames).WaitAsync(Timeout);
        await Task.Delay(800);
        double snr = InteropAudio.Snr(heard.Samples(), 600);
        output.WriteLine($"alice -> agent -> alice 600 Hz at {snr:F1} dB; the call received {aliceCall.Statistics.ReceivedPackets} packets");
        Assert.True(snr >= 30, $"alice's echo: {snr:F1} dB.");
        Assert.True(aliceCall.Statistics.ReceivedPackets > 0);

        // bob gets his own call and his own track, and may not subscribe to alice's.
        await using InteropParticipant bob = await JoinUserAsync(room, "bob");
        LiveKitAudioCall bobCall = await agent.CallAsync(room, "bob");
        await bobCall.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.Equal(2, agent.Host.ActiveCalls);
        await bob.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.Info.Name == "hpd:bob", Timeout);
        Assert.False(await bob.ArrivesAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.Info.Name == "hpd:alice", TimeSpan.FromSeconds(4)),
            "bob subscribed to the track of alice's call.");
        Assert.DoesNotContain(bob.Room.RemoteAudioTracks, t => t.Info.Name == "hpd:alice");

        // alice leaves: her call ends as hung up by her; bob's goes on.
        await alice.Room.LeaveAsync();
        await aliceCall.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(AudioCallEnd.RemoteHungUp, aliceCall.End);
        Assert.Null(aliceCall.Failure);
        Assert.NotEqual(AudioCallState.Closed, bobCall.State);
    }

    [DockerFact]
    public async Task Recorder_CanSubscribeToEveryPrivateTrack()
    {
        string room = NewRoom();
        await using HostedAgent agent = await HostedAgent.StartAsync(server, room, output);
        await using InteropParticipant alice = await JoinUserAsync(room, "alice");
        await using InteropParticipant bob = await JoinUserAsync(room, "bob");
        await (await agent.CallAsync(room, "alice")).WaitForConnectedAsync().WaitAsync(Timeout);
        await (await agent.CallAsync(room, "bob")).WaitForConnectedAsync().WaitAsync(Timeout);

        await using InteropParticipant recorder = await InteropParticipant.JoinAsync(server, room, "recorder", output, options => options with
        {
            Token = LiveKitServerFixture.Token("recorder", room, LiveKitParticipantKind.Egress),
            SubscribeAudio = p => p.Kind == LiveKitParticipantKind.Agent
        });
        await recorder.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.Info.Name == "hpd:alice", Timeout);
        await recorder.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.Info.Name == "hpd:bob", Timeout);
        Assert.False(agent.Host.TryGetCall($"lk:{room}:recorder", out _));
    }

    [DockerFact]
    public async Task DeletingTheRoom_EndsTheCallsAsHungUpByTheFarEnd()
    {
        string room = NewRoom();
        await using HostedAgent agent = await HostedAgent.StartAsync(server, room, output);
        await using InteropParticipant alice = await JoinUserAsync(room, "alice");
        LiveKitAudioCall call = await agent.CallAsync(room, "alice");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);

        await server.DeleteRoomAsync(room);
        await call.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
        Assert.Null(call.Failure);
    }

    [DockerFact]
    public async Task StoppingTheHost_EndsTheCallsHostStopped_AndLeavesTheRoom()
    {
        string room = NewRoom();
        HostedAgent agent = await HostedAgent.StartAsync(server, room, output);
        await using InteropParticipant alice = await JoinUserAsync(room, "alice");
        LiveKitAudioCall call = await agent.CallAsync(room, "alice");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        string agentIdentity = call.To!.UserId!;

        await agent.DisposeAsync();
        Assert.Equal(AudioCallEnd.HostStopped, call.End);
        LiveKitParticipantLeftEvent left = await alice.NextEventAsync<LiveKitParticipantLeftEvent>(e => e.Participant.Identity == agentIdentity, Timeout);
        Assert.Equal(LiveKitDisconnectReason.ClientInitiated, left.Reason);
    }

    [DockerFact]
    public async Task HostAtMaxCalls_RefusesTheSecondUser()
    {
        string room = NewRoom();
        await using HostedAgent agent = await HostedAgent.StartAsync(server, room, output, maxCalls: 1);
        await using InteropParticipant alice = await JoinUserAsync(room, "alice");
        await (await agent.CallAsync(room, "alice")).WaitForConnectedAsync().WaitAsync(Timeout);

        await using InteropParticipant bob = await JoinUserAsync(room, "bob");
        await bob.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Kind == LiveKitParticipantKind.Agent, Timeout);
        Assert.False(await bob.ArrivesAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.Info.Name == "hpd:bob", TimeSpan.FromSeconds(4)),
            "A track was published for the refused user.");
        Assert.Equal(1, agent.Host.ActiveCalls);
        Assert.False(agent.Host.TryGetCall($"lk:{room}:bob", out _));
    }

    private Task<InteropParticipant> JoinUserAsync(string room, string identity) =>
        InteropParticipant.JoinAsync(server, room, identity, output, options => options with { SubscribeAudio = p => p.Kind == LiveKitParticipantKind.Agent });

    private static string NewRoom() => "hpd-calls-" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>Echoes what the caller says.</summary>
    private sealed class EchoHandler : IAudioCallHandler
    {
        public async Task HandleAsync(AudioCall call, CancellationToken cancellationToken)
        {
            await foreach (AudioFrame frame in call.ReadAudioAsync(cancellationToken))
            {
                call.OutboundAudio.TryWrite(frame);
            }
        }
    }

    /// <summary>A generic host running <see cref="EchoHandler"/> with <c>AddLiveKit</c>, joined to one configured room.</summary>
    private sealed class HostedAgent : IAsyncDisposable
    {
        private readonly IHost host;
        private bool stopped;

        private HostedAgent(IHost host)
        {
            this.host = host;
            Host = host.Services.GetRequiredService<AudioCallHost>();
        }

        public AudioCallHost Host { get; }

        public static async Task<HostedAgent> StartAsync(LiveKitServerFixture server, string room, ITestOutputHelper output, int? maxCalls = null)
        {
            var log = new EventCapture(line => output.WriteLine($"agent {line}"));
            HostApplicationBuilder builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
            builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(log);
            builder.Services.AddAudioCalls<EchoHandler>(options => options with { MaxCalls = maxCalls })
                .AddLiveKit(_ => new LiveKitOptions
                {
                    Url = server.Url,
                    ApiKey = LiveKitServerFixture.ApiKey,
                    ApiSecret = LiveKitServerFixture.ApiSecret,
                    Rooms = [room],
                    Calls = RealtimeMediaDefaults.LiveKit with { BindAddress = IPAddress.Loopback, JitterBuffer = new HPD.Media.Rtp.RtpJitterBufferOptions() }
                });
            IHost host = builder.Build();
            await host.StartAsync();
            LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
            Assert.Equal(LiveKitConfiguredRoomStatus.Joined, Assert.Single(rooms.ConfiguredRooms).Status);
            return new HostedAgent(host);
        }

        public async Task<LiveKitAudioCall> CallAsync(string room, string identity)
        {
            string id = $"lk:{room}:{identity}";
            using var timeout = new CancellationTokenSource(Timeout);
            AudioCall? call;
            while (!Host.TryGetCall(id, out call))
            {
                await Task.Delay(20, timeout.Token);
            }

            return (LiveKitAudioCall)call;
        }

        /// <summary>Waits until the call's room receives the participant's track.</summary>
        public static async Task WaitForTrackAsync(LiveKitAudioCall call)
        {
            using var timeout = new CancellationTokenSource(Timeout);
            while (!call.Room.RemoteTracksOf(call.Participant.Identity).Any())
            {
                await Task.Delay(20, timeout.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (stopped)
            {
                return;
            }

            stopped = true;
            await host.StopAsync();
            host.Dispose();
        }
    }
}
