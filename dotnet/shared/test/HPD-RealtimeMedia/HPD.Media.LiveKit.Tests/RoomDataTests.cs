#nullable enable

using System.Text;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.Sctp;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// LiveKit data over the room's SCTP data channels (design T-S9 sections 6.3, 6.4 and 7.4, findings 3.5), against the
/// scripted signal server with a real peer connection as the SFU running real SCTP and LiveKit's negotiated
/// <c>_reliable</c> (100) and <c>_lossy</c> (101) channels: packets both ways on both channels, reliable sequence numbering
/// from 1, packets from the server API (no sender), duplicates and packets addressed to others dropped, DTMF, chat and
/// transcription packets, malformed and unsupported packets, size limits, the receive back-pressure, the sync state's
/// channels and receive states, the replay above <c>last_message_seq</c> after a resume (with the bounded queue of packets
/// sent while recovering), lossy sends dropped while recovering, and fresh channels after a full rejoin.
/// </summary>
public sealed class RoomDataTests
{
    [Theory]
    [InlineData(16, true)]
    [InlineData(18, false)]
    public async Task AServerOlderThanProtocol18_IsWarnedAbout_WhenDataIsOn(int protocol, bool warned)
    {
        var logs = new WarningLog();
        JoinResponse join = FakeRoom.Join();
        join.ServerInfo!.Protocol = protocol;
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { LoggerFactory = logs }, join, data: true);
        await harness.NextOfferAsync();
        Assert.Equal(warned, logs.Ids.Contains(5475));
    }

    [Fact]
    public async Task Reliable_IsNumberedFromOne_AndCarriesTopicAndDestinations()
    {
        await using RoomHarness harness = await JoinWithDataAsync();
        DataChannel reliable = await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);

        await harness.Room.SendDataAsync("first"u8.ToArray(), topic: "chat", destinationIdentities: ["bob"]);
        await harness.Room.SendDataAsync("second"u8.ToArray());
        await harness.Room.SendSipDtmfAsync(11, "#", ["sip-phone"]);

        DataPacket first = await NextPacketAsync(reliable);
        Assert.Equal(1u, first.Sequence);
        Assert.Equal(DataPacket.Types.Kind.Reliable, first.Kind);
        Assert.Equal("first", Encoding.UTF8.GetString(first.User!.Payload.Span));
        Assert.Equal("chat", first.User.Topic);
        Assert.Equal(["bob"], first.DestinationIdentities);
        Assert.Equal("", first.ParticipantIdentity);

        DataPacket second = await NextPacketAsync(reliable);
        Assert.Equal(2u, second.Sequence);
        Assert.Null(second.User!.Topic);
        Assert.Empty(second.DestinationIdentities);

        DataPacket dtmf = await NextPacketAsync(reliable);
        Assert.Equal(3u, dtmf.Sequence);
        Assert.Equal((11u, "#"), (dtmf.SipDtmf!.Code, dtmf.SipDtmf.Digit));
        Assert.Equal(["sip-phone"], dtmf.DestinationIdentities);

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Room.SendSipDtmfAsync(11, "*"));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => harness.Room.SendSipDtmfAsync(16, "A"));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Room.SendDataAsync("x"u8.ToArray(), destinationIdentities: [""]));
    }

    [Fact]
    public async Task Lossy_IsSentUnnumbered_AndArrives()
    {
        await using RoomHarness harness = await JoinWithDataAsync();
        DataChannel lossy = await harness.SfuLossy!.WaitAsync(RoomHarness.Timeout);
        Assert.False(lossy.Options.Ordered);
        Assert.Equal(0, lossy.Options.MaxRetransmits);

        await harness.Room.SendDataAsync("fast"u8.ToArray(), topic: "pos", reliable: false);
        DataPacket packet = await NextPacketAsync(lossy);
        Assert.Equal(0u, packet.Sequence);
        Assert.Equal(DataPacket.Types.Kind.Lossy, packet.Kind);
        Assert.Equal("pos", packet.User!.Topic);

        await lossy.SendAsync(UserPacket("PA_b", "bob", "from bob", sequence: 0, topic: "pos").ToByteArray());
        LiveKitDataReceivedEvent received = await harness.NextEventAsync<LiveKitDataReceivedEvent>();
        Assert.Equal(LiveKitDataChannelKind.Lossy, received.Message.Channel);
        Assert.Equal("bob", received.Message.SenderIdentity);
        Assert.Equal("from bob", Encoding.UTF8.GetString(received.Message.Payload.Span));
    }

    [Fact]
    public async Task Received_UserPackets_HaveTheirSender_OrNoneFromTheServerApi()
    {
        await using RoomHarness harness = await JoinWithDataAsync();
        DataChannel reliable = await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);

        DataPacket fromBob = UserPacket("PA_b", "bob", "hello", sequence: 1, topic: "greeting");
        fromBob.User!.Id = "m-1";
        await reliable.SendAsync(fromBob.ToByteArray());
        LiveKitDataMessage message = (await harness.NextEventAsync<LiveKitDataReceivedEvent>()).Message;
        Assert.Equal(("bob", "PA_b", "greeting", "m-1"), (message.SenderIdentity, message.SenderSid, message.Topic, message.Id));
        Assert.Equal(LiveKitDataChannelKind.Reliable, message.Channel);
        Assert.Empty(message.DestinationIdentities);

        // The server API's SendData: no sender, no sequence.
        var fromServer = new DataPacket { User = new UserPacket { Payload = "notice"u8.ToArray(), Topic = "ops", Nonce = new byte[16] } };
        await reliable.SendAsync(fromServer.ToByteArray());
        message = (await harness.NextEventAsync<LiveKitDataReceivedEvent>()).Message;
        Assert.Null(message.SenderIdentity);
        Assert.Null(message.SenderSid);
        Assert.Equal("notice", Encoding.UTF8.GetString(message.Payload.Span));

        // An older server names the sender in the user packet only.
        var legacy = new DataPacket { Sequence = 2, ParticipantSid = "PA_b", User = new UserPacket { ParticipantIdentity = "bob", Payload = "old"u8.ToArray() } };
        await reliable.SendAsync(legacy.ToByteArray());
        Assert.Equal("bob", (await harness.NextEventAsync<LiveKitDataReceivedEvent>()).Message.SenderIdentity);
    }

    [Fact]
    public async Task Repeats_AndPacketsForOthers_AreDropped_PerPublisher()
    {
        await using RoomHarness harness = await JoinWithDataAsync();
        DataChannel reliable = await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);

        await reliable.SendAsync(UserPacket("PA_b", "bob", "b3", sequence: 3).ToByteArray());
        await reliable.SendAsync(UserPacket("PA_b", "bob", "b3 again", sequence: 3).ToByteArray());
        await reliable.SendAsync(UserPacket("PA_b", "bob", "b2 late", sequence: 2).ToByteArray());
        await reliable.SendAsync(UserPacket("PA_c", "carol", "c1", sequence: 1).ToByteArray());
        DataPacket elsewhere = UserPacket("PA_b", "bob", "for dave", sequence: 4);
        elsewhere.DestinationIdentities.Add("dave");
        await reliable.SendAsync(elsewhere.ToByteArray());
        DataPacket forUs = UserPacket("PA_b", "bob", "for us", sequence: 5);
        forUs.DestinationIdentities.AddRange(["dave", FakeRoom.LocalIdentity]);
        await reliable.SendAsync(forUs.ToByteArray());
        DataPacket legacyAddressed = UserPacket("PA_b", "bob", "legacy for dave", sequence: 6);
        legacyAddressed.User!.DestinationIdentities.Add("dave");
        await reliable.SendAsync(legacyAddressed.ToByteArray());
        await reliable.SendAsync(UserPacket("PA_b", "bob", "last", sequence: 7).ToByteArray());

        var texts = new List<string>();
        while (texts.Count < 4)
        {
            texts.Add(Encoding.UTF8.GetString((await harness.NextEventAsync<LiveKitDataReceivedEvent>()).Message.Payload.Span));
        }

        Assert.Equal(["b3", "c1", "for us", "last"], texts);
        Assert.Equal(4, harness.Room.DroppedDataMessages);
        await Assert.ThrowsAsync<TimeoutException>(() => harness.NextEventAsync<LiveKitDataReceivedEvent>(timeout: TimeSpan.FromMilliseconds(400)));
    }

    [Fact]
    public async Task DtmfChatAndTranscriptionPackets_AreEvents_AndOthersAreIgnored()
    {
        await using RoomHarness harness = await JoinWithDataAsync();
        DataChannel reliable = await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);

        await reliable.SendAsync(new DataPacket { Sequence = 1, ParticipantSid = "PA_s", ParticipantIdentity = "sip-1", SipDtmf = new SipDTMF { Code = 5, Digit = "5" } }.ToByteArray());
        LiveKitSipDtmfReceivedEvent dtmf = await harness.NextEventAsync<LiveKitSipDtmfReceivedEvent>();
        Assert.Equal(("sip-1", "PA_s", 5, "5"), (dtmf.SenderIdentity, dtmf.SenderSid, dtmf.Code, dtmf.Digit));

        var chat = new ChatMessage { Id = "c-1", Timestamp = 1764500000123, EditTimestamp = 1764500000999, Message = "hi there", Generated = true };
        await reliable.SendAsync(new DataPacket { Sequence = 1, ParticipantSid = "PA_b", ParticipantIdentity = "bob", ChatMessage = chat }.ToByteArray());
        LiveKitChatMessage received = (await harness.NextEventAsync<LiveKitChatMessageReceivedEvent>()).Message;
        Assert.Equal(("c-1", "hi there", true, false, "bob"), (received.Id, received.Text, received.Generated, received.Deleted, received.SenderIdentity));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1764500000123), received.Timestamp);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1764500000999), received.EditedAt);

        var transcription = new Transcription { TranscribedParticipantIdentity = "bob", TrackId = "TR_b" };
        transcription.Segments.Add(new TranscriptionSegment { Id = "s1", Text = "hello", StartTime = 10, EndTime = 20, Final = true, Language = "en" });
        await reliable.SendAsync(new DataPacket { Sequence = 1, ParticipantSid = "PA_agent", ParticipantIdentity = "agent", Transcription = transcription }.ToByteArray());
        LiveKitTranscription text = (await harness.NextEventAsync<LiveKitTranscriptionReceivedEvent>()).Transcription;
        Assert.Equal(("bob", "TR_b", "agent"), (text.TranscribedParticipantIdentity, text.TrackSid, text.SenderIdentity));
        Assert.Equal(new LiveKitTranscriptionSegment("s1", "hello", 10, 20, true, "en"), Assert.Single(text.Segments));

        // Malformed bytes and RPC (not supported) are dropped; the channel goes on.
        await reliable.SendAsync(new byte[] { 0x0A, 0xFF });
        await reliable.SendAsync(new DataPacket { Sequence = 2, ParticipantSid = "PA_b", ParticipantIdentity = "bob", RpcRequest = new RpcRequest { Id = "r", Method = "m" } }.ToByteArray());
        await reliable.SendAsync(UserPacket("PA_b", "bob", "still here", sequence: 3).ToByteArray());
        Assert.Equal("still here", Encoding.UTF8.GetString((await harness.NextEventAsync<LiveKitDataReceivedEvent>()).Message.Payload.Span));
        Assert.Equal(2, harness.Room.DroppedDataMessages);
    }

    [Fact]
    public async Task PacketsLargerThanTheServerAccepts_AreRefused_AndDataOffRefusesSends()
    {
        await using (RoomHarness harness = await JoinWithDataAsync())
        {
            await harness.Room.WaitForDataChannelsAsync().WaitAsync(RoomHarness.Timeout);
            Assert.Equal(262144, harness.Room.Peer.Sctp!.RemoteMaxMessageSize);
            ArgumentException tooLarge = await Assert.ThrowsAsync<ArgumentException>(() => harness.Room.SendDataAsync(new byte[262144]));
            Assert.Contains("262144", tooLarge.Message, StringComparison.Ordinal);

            // Just under the limit goes through, on both channels.
            await harness.Room.SendDataAsync(new byte[60 * 1024]);
            Assert.Equal(60 * 1024, (await NextPacketAsync(await harness.SfuReliable!)).User!.Payload.Length);
        }

        await using RoomHarness off = await RoomHarness.StartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => off.Room.SendDataAsync("x"u8.ToArray()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => off.Room.WaitForDataChannelsAsync());
    }

    [Fact]
    public async Task ASlowReader_StopsTheChannels_WithoutLosingMessages()
    {
        await using RoomHarness harness = await JoinWithDataAsync(o => o with { DataReceiveCapacity = 4 }, readEvents: false);
        DataChannel reliable = await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);
        await Task.Delay(300);
        int before = harness.Room.PendingEvents;

        for (uint i = 1; i <= 40; i++)
        {
            await reliable.SendAsync(UserPacket("PA_b", "bob", $"m{i}", sequence: i).ToByteArray());
        }

        await Task.Delay(1000);
        Assert.Equal(before + 4, harness.Room.PendingEvents);

        var texts = new List<string>();
        using var cts = new CancellationTokenSource(RoomHarness.Timeout);
        await foreach (LiveKitRoomEvent next in harness.Room.ReadEventsAsync(cts.Token))
        {
            if (next is LiveKitDataReceivedEvent data)
            {
                texts.Add(Encoding.UTF8.GetString(data.Message.Payload.Span));
                if (texts.Count == 40)
                {
                    break;
                }
            }
        }

        Assert.Equal(Enumerable.Range(1, 40).Select(i => $"m{i}"), texts);
        Assert.Equal(0, harness.Room.DroppedDataMessages);
    }

    [Fact]
    public async Task Resume_ReportsChannelsAndReceiveStates_AndReplaysAboveLastMessageSeq_InOrder()
    {
        await using RoomHarness harness = await JoinWithDataAsync();
        DataChannel reliable = await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);
        for (int i = 1; i <= 5; i++)
        {
            await harness.Room.SendDataAsync(Encoding.UTF8.GetBytes($"m{i}"));
        }

        for (uint i = 1; i <= 5; i++)
        {
            Assert.Equal(i, (await NextPacketAsync(reliable)).Sequence);
        }

        await reliable.SendAsync(UserPacket("PA_b", "bob", "b", sequence: 7).ToByteArray());
        await reliable.SendAsync(UserPacket("PA_c", "carol", "c", sequence: 2).ToByteArray());
        await harness.NextEventAsync<LiveKitDataReceivedEvent>(e => e.Message.SenderIdentity == "carol");

        harness.Session.Abort();
        FakeSignalSession resumed = await harness.NextSessionAsync();
        Assert.True(resumed.Join.Reconnect);

        // Sent while recovering: numbered and queued, then lossy ones are dropped.
        await harness.Room.SendDataAsync("during"u8.ToArray()).WaitAsync(RoomHarness.Timeout);
        long dropped = harness.Room.DroppedDataMessages;
        await harness.Room.SendDataAsync("lossy"u8.ToArray(), reliable: false);
        Assert.Equal(dropped + 1, harness.Room.DroppedDataMessages);
        Assert.Equal([1u, 2, 3, 4, 5, 6], harness.Room.ReplaySequences);

        await resumed.SendAsync(new SignalResponse { Reconnect = new ReconnectResponse { LastMessageSeq = 3 } });
        SyncState sync = (await resumed.NextAsync(SignalRequest.MessageOneofCase.SyncState)).SyncState!;
        Assert.Equal([("_reliable", 100u, SignalTarget.Publisher), ("_lossy", 101u, SignalTarget.Publisher)],
            sync.DataChannels.Select(c => (c.Label, c.Id, c.Target)));
        Assert.Equal([("PA_b", 7u), ("PA_c", 2u)], sync.DatachannelReceiveStates.Select(s => (s.PublisherSid, s.LastSeq)).OrderBy(s => s.PublisherSid));

        await harness.AnswerAsync(await harness.NextOfferAsync());
        await harness.NextEventAsync<LiveKitReconnectedEvent>();

        // The replay: what the server had not received, then what was queued, in order; then new sends continue.
        Assert.Equal(["m4", "m5", "during"], await TextsAsync(reliable, 3, expectFirstSequence: 4));
        await harness.Room.SendDataAsync("after"u8.ToArray());
        DataPacket after = await NextPacketAsync(reliable);
        Assert.Equal((7u, "after"), (after.Sequence, Encoding.UTF8.GetString(after.User!.Payload.Span)));
        Assert.Equal([4u, 5, 6, 7], harness.Room.ReplaySequences);
    }

    [Fact]
    public async Task WhileRecovering_ReliableSendsQueueUpToTheReplayBuffer_ThenWait()
    {
        await using RoomHarness harness = await JoinWithDataAsync();
        DataChannel reliable = await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);

        harness.Session.Abort();
        FakeSignalSession resumed = await harness.NextSessionAsync();
        for (int i = 1; i <= LiveKitReliableReplay.MaxPackets; i++)
        {
            await harness.Room.SendDataAsync(Encoding.UTF8.GetBytes($"q{i}")).WaitAsync(RoomHarness.Timeout);
        }

        Task waiting = harness.Room.SendDataAsync("one too many"u8.ToArray());
        await Task.Delay(300);
        Assert.False(waiting.IsCompleted, "The send waits while the queue is full.");

        await resumed.SendAsync(new SignalResponse { Reconnect = new ReconnectResponse() });
        await resumed.NextAsync(SignalRequest.MessageOneofCase.SyncState);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await waiting.WaitAsync(RoomHarness.Timeout);

        List<string> texts = await TextsAsync(reliable, LiveKitReliableReplay.MaxPackets + 1, expectFirstSequence: 1);
        Assert.Equal(Enumerable.Range(1, LiveKitReliableReplay.MaxPackets).Select(i => $"q{i}").Append("one too many"), texts);
    }

    [Fact]
    public async Task FullRejoin_OpensFreshChannels_RenumbersQueuedPackets_AndForgetsReceiveStates()
    {
        await using RoomHarness harness = await JoinWithDataAsync();
        DataChannel oldReliable = await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);
        await harness.Room.SendDataAsync("before"u8.ToArray());
        Assert.Equal(1u, (await NextPacketAsync(oldReliable)).Sequence);
        await oldReliable.SendAsync(UserPacket("PA_b", "bob", "b9", sequence: 9).ToByteArray());
        await harness.NextEventAsync<LiveKitDataReceivedEvent>();

        await harness.Session.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.NextSessionAsync();
        Assert.False(rejoin.Join.Reconnect);
        await harness.Room.SendDataAsync("queued"u8.ToArray()).WaitAsync(RoomHarness.Timeout);
        await harness.ReplaceSfuAsync();

        JoinResponse join = DataJoin();
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        await rejoin.SendAsync(new SignalResponse { Join = join });
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await harness.NextEventAsync<LiveKitReconnectedEvent>();
        DataChannel fresh = await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);
        Assert.NotSame(oldReliable, fresh);

        // Only the queued packet goes out, numbered again from 1; "before" went to the old participant.
        DataPacket queued = await NextPacketAsync(fresh);
        Assert.Equal((1u, "queued"), (queued.Sequence, Encoding.UTF8.GetString(queued.User!.Payload.Span)));
        await harness.Room.SendDataAsync("after"u8.ToArray());
        Assert.Equal(2u, (await NextPacketAsync(fresh)).Sequence);

        // bob's sequence starts over for the new participant: no longer a repeat.
        await fresh.SendAsync(UserPacket("PA_b", "bob", "b1", sequence: 1).ToByteArray());
        Assert.Equal("b1", Encoding.UTF8.GetString((await harness.NextEventAsync<LiveKitDataReceivedEvent>()).Message.Payload.Span));
    }

    private static async Task<RoomHarness> JoinWithDataAsync(Func<LiveKitRoomOptions, LiveKitRoomOptions>? configure = null, bool readEvents = true)
    {
        RoomHarness harness = await RoomHarness.StartAsync(configure, DataJoin(), readEvents, data: true);
        SessionDescription offer = await harness.NextOfferAsync();
        Assert.Equal((1, 0), RoomHarness.Sections(offer.Sdp, "application"));
        await harness.AnswerAsync(offer);
        await harness.Room.WaitForDataChannelsAsync().WaitAsync(RoomHarness.Timeout);
        return harness;
    }

    private static JoinResponse DataJoin()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob"), FakeRoom.Participant("PA_c", "carol"));
        return join;
    }

    private static DataPacket UserPacket(string sid, string identity, string text, uint sequence, string? topic = null) => new()
    {
        Sequence = sequence,
        ParticipantSid = sid,
        ParticipantIdentity = identity,
        User = new UserPacket { Payload = Encoding.UTF8.GetBytes(text), Topic = topic }
    };

    private static async Task<DataPacket> NextPacketAsync(DataChannel channel)
    {
        using var cts = new CancellationTokenSource(RoomHarness.Timeout);
        await foreach (DataChannelMessage message in channel.ReadAsync(cts.Token))
        {
            return DataPacket.Parse(message.Data.Span);
        }

        throw new InvalidOperationException($"The SFU's {channel.Label} channel closed.");
    }

    private static async Task<List<string>> TextsAsync(DataChannel channel, int count, uint expectFirstSequence)
    {
        var texts = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            DataPacket packet = await NextPacketAsync(channel);
            Assert.Equal(expectFirstSequence + (uint)i, packet.Sequence);
            texts.Add(Encoding.UTF8.GetString(packet.User!.Payload.Span));
        }

        return texts;
    }

    /// <summary>Records the event ids of warnings.</summary>
    private sealed class WarningLog : Microsoft.Extensions.Logging.ILoggerFactory, Microsoft.Extensions.Logging.ILogger
    {
        public System.Collections.Concurrent.ConcurrentBag<int> Ids { get; } = [];

        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
        {
        }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Ids.Add(eventId.Id);
            }
        }

        public void Dispose()
        {
        }
    }
}
