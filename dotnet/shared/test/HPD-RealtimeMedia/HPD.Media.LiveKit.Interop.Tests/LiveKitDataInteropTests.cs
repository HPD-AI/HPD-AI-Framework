#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// LiveKit data through a real SFU (<c>livekit-server</c> 1.13.11 in Docker, design T-S9 sections 6.3, 6.4, 7.4 and 12):
/// this side's SCTP against the SFU's (pion/sctp), with LiveKit's negotiated <c>_reliable</c> and <c>_lossy</c> channels.
/// Two HPD clients exchange 1000 reliable messages in order (60 KiB ones among them) and lossy ones;
/// <c>destination_identities</c> is honored; the server API's <c>SendData</c> arrives without a sender; a hosted application's
/// calls send and read data; data sent across a resume arrives once and in order, and after a full rejoin on fresh channels.
/// </summary>
[Collection(LiveKitServerCollection.Name)]
public sealed class LiveKitDataInteropTests(LiveKitServerFixture server, ITestOutputHelper output)
{
    private const int DataReplayed = 5469;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    [DockerFact]
    public async Task TwoClients_ExchangeData_ReliableInOrder_With60KiBMessages_AndLossy()
    {
        string room = NewRoom();
        await using InteropParticipant alice = await InteropParticipant.JoinAsync(server, room, "alice", output);
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);
        await alice.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "bob");
        await Task.WhenAll(alice.Room.WaitForDataChannelsAsync(), bob.Room.WaitForDataChannelsAsync()).WaitAsync(Timeout);
        output.WriteLine($"the SFU accepts messages up to {alice.Room.Peer.Sctp!.RemoteMaxMessageSize} bytes");

        // 1000 reliable messages, every 50th one 60 KiB; then a few back from bob.
        const int Count = 1000;
        var clock = Stopwatch.StartNew();
        Task<List<LiveKitDataMessage>> atBob = CollectAsync(bob, Count, m => m.SenderIdentity == "alice" && m.Topic == "bulk");
        for (int i = 0; i < Count; i++)
        {
            await alice.Room.SendDataAsync(Message(i, i % 50 == 49 ? 60 * 1024 : 16), topic: "bulk").WaitAsync(Timeout);
        }

        TimeSpan sent = clock.Elapsed;
        List<LiveKitDataMessage> received = await atBob.WaitAsync(TimeSpan.FromMinutes(3));
        long bytes = received.Sum(m => (long)m.Payload.Length);
        output.WriteLine($"1000 reliable messages ({bytes / 1024} KiB): sent in {sent.TotalMilliseconds:F0} ms, received in {clock.Elapsed.TotalMilliseconds:F0} ms");
        for (int i = 0; i < Count; i++)
        {
            AssertMessage(received[i], i, i % 50 == 49 ? 60 * 1024 : 16);
            Assert.Equal(LiveKitDataChannelKind.Reliable, received[i].Channel);
            Assert.StartsWith("PA_", received[i].SenderSid, StringComparison.Ordinal);
        }

        Task<List<LiveKitDataMessage>> atAlice = CollectAsync(alice, 10, m => m.SenderIdentity == "bob");
        for (int i = 0; i < 10; i++)
        {
            await bob.Room.SendDataAsync(Message(i, 32));
        }

        List<LiveKitDataMessage> back = await atAlice.WaitAsync(Timeout);
        Assert.Equal(Enumerable.Range(0, 10), back.Select(m => Index(m.Payload.Span)));

        // Lossy: unordered and sent once; on loopback nearly all arrive.
        const int LossyCount = 200;
        var lossy = new HashSet<int>();
        Task collecting = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                while (lossy.Count < LossyCount)
                {
                    LiveKitDataMessage message = (await bob.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "lossy", TimeSpan.FromSeconds(15))).Message;
                    Assert.Equal(LiveKitDataChannelKind.Lossy, message.Channel);
                    lossy.Add(Index(message.Payload.Span));
                }
            }
            catch (TimeoutException)
            {
            }
        });
        for (int i = 0; i < LossyCount; i++)
        {
            await alice.Room.SendDataAsync(Message(i, 64), topic: "lossy", reliable: false);
            await Task.Delay(2);
        }

        await collecting;
        output.WriteLine($"lossy: {lossy.Count} of {LossyCount} arrived; alice dropped {alice.Room.DroppedDataMessages}, bob dropped {bob.Room.DroppedDataMessages}");
        Assert.True(lossy.Count >= LossyCount * 9 / 10, $"Only {lossy.Count} of {LossyCount} lossy messages arrived.");
        Assert.Equal(0, bob.Room.DroppedDataMessages);
    }

    [DockerFact]
    public async Task DestinationIdentities_AreHonored_AndServerApiDataHasNoSender()
    {
        string room = NewRoom();
        await using InteropParticipant alice = await InteropParticipant.JoinAsync(server, room, "alice", output);
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);
        await using InteropParticipant carol = await InteropParticipant.JoinAsync(server, room, "carol", output);
        await alice.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "carol");
        await Task.WhenAll(alice.Room.WaitForDataChannelsAsync(), bob.Room.WaitForDataChannelsAsync(), carol.Room.WaitForDataChannelsAsync()).WaitAsync(Timeout);

        await alice.Room.SendDataAsync("for bob"u8.ToArray(), topic: "private", destinationIdentities: ["bob"]);
        LiveKitDataMessage atBob = (await bob.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "private")).Message;
        Assert.Equal("alice", atBob.SenderIdentity);
        Assert.Equal(["bob"], atBob.DestinationIdentities);
        await alice.Room.SendDataAsync("lossy for bob"u8.ToArray(), topic: "private-lossy", destinationIdentities: ["bob"], reliable: false);
        await bob.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "private-lossy");
        Assert.False(await carol.ArrivesAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic is "private" or "private-lossy", TimeSpan.FromSeconds(1)),
            "carol received data addressed to bob.");

        using var api = new LiveKitServerClient(new LiveKitServerOptions { Url = server.Url, ApiKey = LiveKitServerFixture.ApiKey, ApiSecret = LiveKitServerFixture.ApiSecret });
        await api.SendDataAsync(new LiveKitSendData { Room = room, Data = "from the server"u8.ToArray(), Topic = "ops", DestinationIdentities = ["carol"] });
        LiveKitDataMessage atCarol = (await carol.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "ops")).Message;
        Assert.Null(atCarol.SenderIdentity);
        Assert.Null(atCarol.SenderSid);
        Assert.Equal("from the server", System.Text.Encoding.UTF8.GetString(atCarol.Payload.Span));
        Assert.False(await bob.ArrivesAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "ops", TimeSpan.FromSeconds(1)), "bob received data addressed to carol.");

        await api.SendDataAsync(new LiveKitSendData { Room = room, Data = "to all, lossy"u8.ToArray(), Topic = "ops-lossy", Reliable = false });
        foreach (InteropParticipant everyone in new[] { alice, bob, carol })
        {
            LiveKitDataMessage message = (await everyone.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "ops-lossy")).Message;
            Assert.Equal((LiveKitDataChannelKind.Lossy, (string?)null), (message.Channel, message.SenderIdentity));
        }
    }

    [DockerFact]
    public async Task AHostedApplicationsCall_SendsAndReadsData_AndItsRoomReadsTheRest()
    {
        string room = NewRoom();
        var log = new EventCapture(line => output.WriteLine($"agent {line}"));
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerFactory>(log);
        builder.Services.AddAudioCalls((call, ct) => call.WaitForEndAsync(ct))
            .AddLiveKit(_ => new LiveKitOptions
            {
                Url = server.Url,
                ApiKey = LiveKitServerFixture.ApiKey,
                ApiSecret = LiveKitServerFixture.ApiSecret,
                Rooms = [room],
                Calls = RealtimeMediaDefaults.LiveKit with { BindAddress = IPAddress.Loopback }
            });
        using IHost host = builder.Build();
        await host.StartAsync();
        try
        {
            LiveKitRooms rooms = host.Services.GetRequiredService<LiveKitRooms>();
            AudioCallHost calls = host.Services.GetRequiredService<AudioCallHost>();
            await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);
            LiveKitAudioCall call = await CallAsync(calls, $"lk:{room}:bob");
            await call.WaitForConnectedAsync().WaitAsync(Timeout);
            LiveKitRoom joined = call.Room;
            Assert.True(joined.DataEnabled);
            await bob.Room.WaitForDataChannelsAsync().WaitAsync(Timeout);
            Channel<LiveKitRoomEvent> roomEvents = Collect(joined.ReadEventsAsync());

            // The call's participant gets the call's messages, reliable and lossy.
            await call.SendDataAsync("to bob"u8.ToArray(), topic: "call").AsTask().WaitAsync(Timeout);
            LiveKitDataMessage atBob = (await bob.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "call")).Message;
            Assert.Equal(joined.LocalParticipant.Identity, atBob.SenderIdentity);
            Assert.Equal(["bob"], atBob.DestinationIdentities);
            await call.SendDataAsync("lossy to bob"u8.ToArray(), topic: "call-lossy", reliable: false);
            await bob.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "call-lossy");

            // bob's messages reach his call, in order.
            await using IAsyncEnumerator<LiveKitDataMessage> reading = call.ReadDataAsync().GetAsyncEnumerator();
            Task<bool> next = reading.MoveNextAsync().AsTask();
            for (int i = 0; i < 20; i++)
            {
                await bob.Room.SendDataAsync(Message(i, 100), topic: "from-bob");
            }

            for (int i = 0; i < 20; i++)
            {
                Assert.True(await next.WaitAsync(Timeout));
                Assert.Equal(("bob", "from-bob", i), (reading.Current.SenderIdentity, reading.Current.Topic, Index(reading.Current.Payload.Span)));
                if (i < 19)
                {
                    next = reading.MoveNextAsync().AsTask();
                }
            }

            // The server API's message has no sender: a room event.
            using var api = new LiveKitServerClient(new LiveKitServerOptions { Url = server.Url, ApiKey = LiveKitServerFixture.ApiKey, ApiSecret = LiveKitServerFixture.ApiSecret });
            await api.SendDataAsync(new LiveKitSendData { Room = room, Data = "notice"u8.ToArray(), Topic = "ops" });
            using var timeout = new CancellationTokenSource(Timeout);
            LiveKitDataReceivedEvent? notice = null;
            while (notice is null)
            {
                if (await roomEvents.Reader.ReadAsync(timeout.Token) is LiveKitDataReceivedEvent { Message.Topic: "ops" } data)
                {
                    notice = data;
                }
            }

            Assert.Null(notice.Message.SenderIdentity);
            await joined.SendDataAsync("room-wide"u8.ToArray(), topic: "room");
            Assert.Empty((await bob.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "room")).Message.DestinationIdentities);
            Assert.False(call.CanSendDtmf, "A standard participant has no phone keys.");
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [DockerFact]
    public async Task ReliableData_AcrossAResume_ArrivesOnce_InOrder()
    {
        string room = NewRoom();
        await using InteropParticipant alice = await InteropParticipant.JoinAsync(server, room, "alice", output);
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);
        await alice.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "bob");
        await Task.WhenAll(alice.Room.WaitForDataChannelsAsync(), bob.Room.WaitForDataChannelsAsync()).WaitAsync(Timeout);

        const int Count = 400;
        Task<List<LiveKitDataMessage>> atBob = CollectAsync(bob, Count, m => m.SenderIdentity == "alice" && m.Topic == "resume");
        Task<List<LiveKitDataMessage>> atAlice = CollectAsync(alice, Count, m => m.SenderIdentity == "bob" && m.Topic == "resume");
        for (int i = 0; i < Count; i++)
        {
            if (i == Count / 3)
            {
                // The signal connection drops: alice resumes (same participant, an ICE restart) while both keep sending.
                alice.Room.SimulateSignalLoss();
            }

            await Task.WhenAll(
                alice.Room.SendDataAsync(Message(i, 200), topic: "resume"),
                bob.Room.SendDataAsync(Message(i, 200), topic: "resume")).WaitAsync(Timeout);
        }

        List<LiveKitDataMessage> fromAlice = await atBob.WaitAsync(Timeout);
        List<LiveKitDataMessage> fromBob = await atAlice.WaitAsync(Timeout);
        LiveKitReconnectedEvent resumed = await alice.NextEventAsync<LiveKitReconnectedEvent>(timeout: Timeout);
        Assert.Equal(LiveKitReconnectKind.Resume, resumed.Kind);
        Assert.Equal(Enumerable.Range(0, Count), fromAlice.Select(m => Index(m.Payload.Span)));
        Assert.Equal(Enumerable.Range(0, Count), fromBob.Select(m => Index(m.Payload.Span)));
        Assert.False(await bob.ArrivesAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "resume", TimeSpan.FromSeconds(1)), "A message arrived twice.");
        output.WriteLine($"replays logged by alice: {alice.Log.Count(DataReplayed)}; dropped at bob {bob.Room.DroppedDataMessages}, at alice {alice.Room.DroppedDataMessages}");
    }

    [DockerFact]
    public async Task AfterAFullRejoin_DataFlowsOnFreshChannels_Once()
    {
        string room = NewRoom();
        await using InteropParticipant alice = await InteropParticipant.JoinAsync(server, room, "alice", output);
        await using InteropParticipant bob = await InteropParticipant.JoinAsync(server, room, "bob", output);
        await alice.NextEventAsync<LiveKitParticipantJoinedEvent>(e => e.Participant.Identity == "bob");
        await Task.WhenAll(alice.Room.WaitForDataChannelsAsync(), bob.Room.WaitForDataChannelsAsync()).WaitAsync(Timeout);
        await alice.Room.SendDataAsync(Message(0, 10), topic: "rejoin");
        await bob.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "rejoin");
        string firstSid = alice.Room.LocalParticipant.Sid;

        await alice.Room.SimulateServerLeaveAsync(LiveKitLeaveAction.Reconnect, LiveKitDisconnectReason.StateMismatch);
        await alice.NextEventAsync<LiveKitReconnectingEvent>(timeout: Timeout);

        // Sent while rejoining: queued, then sent on the fresh channels.
        await alice.Room.SendDataAsync(Message(1, 10), topic: "rejoin").WaitAsync(Timeout);
        Assert.Equal(LiveKitReconnectKind.Rejoin, (await alice.NextEventAsync<LiveKitReconnectedEvent>(timeout: Timeout)).Kind);
        Assert.NotEqual(firstSid, alice.Room.LocalParticipant.Sid);
        await alice.Room.SendDataAsync(Message(2, 10), topic: "rejoin");

        LiveKitDataMessage queued = (await bob.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "rejoin", Timeout)).Message;
        LiveKitDataMessage after = (await bob.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "rejoin", Timeout)).Message;
        Assert.Equal((1, 2), (Index(queued.Payload.Span), Index(after.Payload.Span)));
        Assert.Equal(alice.Room.LocalParticipant.Sid, after.SenderSid);
        Assert.False(await bob.ArrivesAsync<LiveKitDataReceivedEvent>(e => e.Message.Topic == "rejoin", TimeSpan.FromSeconds(1)), "A message arrived twice.");
    }

    private static string NewRoom() => "hpd-data-" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>A message of <paramref name="size"/> bytes: its index, then a pattern derived from it.</summary>
    private static byte[] Message(int index, int size)
    {
        byte[] message = new byte[Math.Max(size, 4)];
        BinaryPrimitives.WriteInt32BigEndian(message, index);
        for (int i = 4; i < message.Length; i++)
        {
            message[i] = (byte)(index + i);
        }

        return message;
    }

    private static int Index(ReadOnlySpan<byte> message) => BinaryPrimitives.ReadInt32BigEndian(message);

    private static void AssertMessage(LiveKitDataMessage message, int index, int size)
    {
        Assert.Equal(index, Index(message.Payload.Span));
        Assert.Equal(Message(index, size), message.Payload.ToArray());
    }

    private static async Task<List<LiveKitDataMessage>> CollectAsync(InteropParticipant participant, int count, Func<LiveKitDataMessage, bool> match)
    {
        var messages = new List<LiveKitDataMessage>(count);
        while (messages.Count < count)
        {
            messages.Add((await participant.NextEventAsync<LiveKitDataReceivedEvent>(e => match(e.Message), TimeSpan.FromMinutes(3))).Message);
        }

        return messages;
    }

    private static async Task<LiveKitAudioCall> CallAsync(AudioCallHost host, string id)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        AudioCall? call;
        while (!host.TryGetCall(id, out call))
        {
            await Task.Delay(20, timeout.Token);
        }

        return (LiveKitAudioCall)call;
    }

    private static Channel<T> Collect<T>(IAsyncEnumerable<T> source)
    {
        // The first MoveNextAsync runs on this thread up to the reader's subscription, so nothing sent after this returns is missed.
        var channel = Channel.CreateUnbounded<T>();
        IAsyncEnumerator<T> reader = source.GetAsyncEnumerator();
        ValueTask<bool> first = reader.MoveNextAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                for (bool more = await first; more; more = await reader.MoveNextAsync())
                {
                    channel.Writer.TryWrite(reader.Current);
                }
            }
            finally
            {
                channel.Writer.TryComplete();
                await reader.DisposeAsync();
            }
        });
        return channel;
    }
}
