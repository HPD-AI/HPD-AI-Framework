#nullable enable

using System.Net;
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.RealtimeMedia;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// The server API client against a real LiveKit server (<c>livekit-server</c> 1.14.1 <c>--dev</c> in Docker, design T-S9
/// sections 6.6 and 12): rooms created, listed, updated and deleted; participants listed, read, updated, muted, subscribed and
/// removed; data sent; errors as the server reports them. The server runs without Redis, so its SIP service answers
/// <c>internal</c> ("sip not connected"): the dialer is checked up to that answer (room created, joined, call admitted and
/// failed, room cleaned up); dialing through a SIP bridge needs Redis, which is not part of this fixture.
/// </summary>
[Collection(LiveKitServerCollection.Name)]
public sealed class LiveKitServerApiInteropTests(LiveKitServerFixture server, ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private LiveKitServerClient Client(string secret = LiveKitServerFixture.ApiSecret) => new(new LiveKitServerOptions
    {
        Url = server.Url,
        ApiKey = LiveKitServerFixture.ApiKey,
        ApiSecret = secret
    });

    [DockerFact]
    public async Task Rooms_AreCreatedListedUpdatedAndDeleted()
    {
        using LiveKitServerClient client = Client();
        string name = NewRoom();
        LiveKitRoomInfo created = await client.CreateRoomAsync(new LiveKitCreateRoom
        {
            Name = name,
            EmptyTimeout = TimeSpan.FromMinutes(2),
            DepartureTimeout = TimeSpan.FromSeconds(30),
            MaxParticipants = 5,
            Metadata = "first"
        });
        Assert.StartsWith("RM_", created.Sid, StringComparison.Ordinal);
        Assert.Equal(name, created.Name);
        Assert.Equal(120u, created.EmptyTimeout);
        Assert.Equal(30u, created.DepartureTimeout);
        Assert.Equal(5u, created.MaxParticipants);
        Assert.Equal("first", created.Metadata);

        // CreateRoom returns the room when it exists (which is what makes it safe to retry).
        Assert.Equal(created.Sid, (await client.CreateRoomAsync(new LiveKitCreateRoom { Name = name })).Sid);
        Assert.Contains((await client.ListRoomsAsync()).Select(room => room.Name), listed => listed == name);
        Assert.Equal(created.Sid, Assert.Single(await client.ListRoomsAsync([name])).Sid);
        Assert.Equal("second", (await client.UpdateRoomMetadataAsync(name, "second")).Metadata);

        await client.DeleteRoomAsync(name);
        Assert.Empty(await client.ListRoomsAsync([name]));
        LiveKitServerException missing = await Assert.ThrowsAsync<LiveKitServerException>(() => client.DeleteRoomAsync(name));
        output.WriteLine($"DeleteRoom of a deleted room: {missing.Code} {missing.StatusCode} {missing.ServerMessage}");
        Assert.True(missing.IsNotFound);
    }

    [DockerFact]
    public async Task Participants_AreListedReadUpdatedMutedSubscribedSentDataAndRemoved()
    {
        using LiveKitServerClient client = Client();
        string room = NewRoom();
        await using InteropParticipant alice = await InteropParticipant.JoinAsync(server, room, "alice", output);
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);
        await Task.WhenAll(alice.Room.WaitForMediaConnectedAsync(), bob.Room.WaitForMediaConnectedAsync()).WaitAsync(Timeout);
        LiveKitLocalTrack track = await alice.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "alice-mic", Name = "alice" });

        IReadOnlyList<LiveKitParticipantInfo> listed = await client.ListParticipantsAsync(room);
        Assert.Equal(["alice", "bob"], listed.Select(p => p.Identity).Order());
        LiveKitParticipantInfo read = await client.GetParticipantAsync(room, "alice");
        Assert.Equal(alice.Room.LocalParticipant.Sid, read.Sid);

        // The server answers a publish when it takes the request, and stores the track for its API only later (participant.go
        // AddTrack; roommanager.go OnParticipantChanged).
        for (long from = Environment.TickCount64; read.Tracks.All(t => t.Sid != track.Sid); read = await client.GetParticipantAsync(room, "alice"))
        {
            Assert.True(Environment.TickCount64 - from < Timeout.TotalMilliseconds, "The server's API never listed the published track.");
            await Task.Delay(50);
        }

        LiveKitParticipantInfo updated = await client.UpdateParticipantAsync(new LiveKitUpdateParticipant
        {
            Room = room,
            Identity = "alice",
            Name = "Alice A.",
            Metadata = "agent-note",
            Attributes = new Dictionary<string, string> { ["lang"] = "fr" }
        });
        Assert.Equal("Alice A.", updated.Name);
        Assert.Equal("agent-note", updated.Metadata);
        Assert.Equal("fr", updated.Attributes["lang"]);
        await bob.NextEventAsync<LiveKitParticipantUpdatedEvent>(e => e.Participant.Identity == "alice" && e.Participant.Attributes.GetValueOrDefault("lang") == "fr");

        LiveKitTrackInfo muted = await client.MutePublishedTrackAsync(room, "alice", track.Sid, muted: true);
        Assert.Equal(track.Sid, muted.Sid);
        Assert.True(muted.Muted);
        await bob.NextEventAsync<LiveKitParticipantUpdatedEvent>(e => e.Participant.Identity == "alice" && e.Participant.FindTrack(track.Sid)?.Muted == true);

        await client.UpdateSubscriptionsAsync(new LiveKitUpdateSubscriptions { Room = room, Identity = "bob", TrackSids = [track.Sid], Subscribe = true });

        // Receiving data needs the data channels (a later step); the call itself is accepted by the server.
        await client.SendDataAsync(new LiveKitSendData { Room = room, Data = "hello"u8.ToArray(), Topic = "test", DestinationIdentities = ["bob"] });
        await client.SendDataAsync(new LiveKitSendData { Room = room, Data = "hello"u8.ToArray(), Reliable = false });

        // bob publishes, so the server reports him at once (participants that publish nothing are batched for 3 s).
        await bob.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "bob-mic", Name = "bob" });
        Assert.Equal("bob", (await alice.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "bob")).Participant.Identity);

        await client.RemoveParticipantAsync(room, "bob");
        LiveKitConnectionStateChangedEvent ended = await bob.NextEventAsync<LiveKitConnectionStateChangedEvent>(e => e.State == LiveKitRoomConnectionState.Disconnected);
        Assert.Equal(LiveKitDisconnectReason.ParticipantRemoved, ended.Disconnect!.Reason);
        LiveKitParticipantLeftEvent left = await alice.NextEventAsync<LiveKitParticipantLeftEvent>(e => e.Participant.Identity == "bob");
        Assert.Equal(LiveKitDisconnectReason.ParticipantRemoved, left.Reason);
        Assert.DoesNotContain(await client.ListParticipantsAsync(room), p => p.Identity == "bob");

        // carol publishes nothing and is removed inside the server's 3 s batching window: her join is never sent, and
        // her departure is the first alice hears of her. It is still reported as a leave.
        await using (InteropParticipant carol = await InteropParticipant.JoinAsync(server, room, "carol", output))
        {
            await client.RemoveParticipantAsync(room, "carol");
            LiveKitParticipantLeftEvent carolLeft = await alice.NextEventAsync<LiveKitParticipantLeftEvent>(e => e.Participant.Identity == "carol");
            Assert.Equal(LiveKitDisconnectReason.ParticipantRemoved, carolLeft.Reason);
        }

        LiveKitServerException gone = await Assert.ThrowsAsync<LiveKitServerException>(() => client.GetParticipantAsync(room, "bob"));
        Assert.True(gone.IsNotFound);
        await server.DeleteRoomAsync(room);
    }

    [DockerFact]
    public async Task AWrongSecret_IsUnauthenticated()
    {
        using LiveKitServerClient client = Client("not-the-secret-of-this-server-at-all");
        LiveKitServerException refused = await Assert.ThrowsAsync<LiveKitServerException>(() => client.ListRoomsAsync());
        output.WriteLine($"{refused.Code} {refused.StatusCode} {refused.ServerMessage}");
        Assert.True(refused.IsUnauthenticated);
        Assert.Equal(401, refused.StatusCode);
    }

    [DockerFact]
    public async Task SipWithoutRedis_IsAnInternalError_AsTheServerReportsIt()
    {
        using LiveKitServerClient client = Client();
        LiveKitServerException refused = await Assert.ThrowsAsync<LiveKitServerException>(() => client.CreateSipParticipantAsync(new LiveKitCreateSipParticipant
        {
            TrunkId = "ST_missing",
            CallTo = "+15551234567",
            Room = NewRoom()
        }));
        output.WriteLine($"{refused.Code} {refused.StatusCode} {refused.ServerMessage}");
        Assert.Equal(LiveKitServerErrorCode.Internal, refused.Code);
        Assert.Contains("sip not connected", refused.ServerMessage, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task Dialing_CreatesAndJoinsTheRoom_AdmitsTheCall_FailsItAsLiveKitSays_AndDeletesTheRoom()
    {
        var log = new EventCapture(line => output.WriteLine($"agent {line}"));
        await using var host = new CallHost(static (call, ct) => call.WaitForEndAsync(CancellationToken.None), new CallHostOptions { LoggerFactory = log });
        await using var rooms = new LiveKitRooms(host, new LiveKitOptions
        {
            Url = server.Url,
            ApiKey = LiveKitServerFixture.ApiKey,
            ApiSecret = LiveKitServerFixture.ApiSecret,
            Calls = RealtimeMediaDefaults.LiveKit with { BindAddress = IPAddress.Loopback },
            Sip = new LiveKitSipOptions { TrunkId = "ST_interop", DialRoomPrefix = "hpd-dial" },
            LoggerFactory = log
        });
        var dialer = new LiveKitDialer(rooms);
        Call call = await dialer.DialAsync(new CallDialRequest { To = "+15551234567", Id = "interop-" + Guid.NewGuid().ToString("N")[..8] }).AsTask().WaitAsync(Timeout);
        string room = "hpd-dial-" + call.Id;
        Assert.Equal(CallDirection.Outbound, call.Direction);

        CallException failure = await Assert.ThrowsAsync<CallException>(() => call.WaitForConnectedAsync().WaitAsync(Timeout));
        output.WriteLine($"dial failed: {failure.Reason} {failure.Message}");
        Assert.Equal(CallFailure.Unreachable, failure.Reason);
        await dialer.Background.WaitAsync(TimeSpan.FromSeconds(60));
        using LiveKitServerClient client = Client();
        Assert.Empty(await client.ListRoomsAsync([room]));
        Assert.Empty(rooms.Rooms);
    }

    private static string NewRoom() => "hpd-api-" + Guid.NewGuid().ToString("N")[..8];
}
