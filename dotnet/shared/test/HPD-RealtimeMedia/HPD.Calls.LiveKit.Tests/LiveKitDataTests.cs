#nullable enable

using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using HPD.Calls;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.Sctp;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>
/// Data and DTMF on LiveKit calls (design T-S9 section 7.4), against the scripted SFU running real SCTP with LiveKit's
/// negotiated channels: a phone participant's <c>sip_dtmf</c> packets read with <see cref="CallDtmf.ReadAsync"/>
/// (<see cref="DtmfSource.DataChannel"/>, each once), <see cref="CallDtmf.SendAsync"/> as one <c>sip_dtmf</c> per digit
/// to the participant spaced by the tone plus 50 ms, which calls can send DTMF, data per call both ways, room data (other
/// senders, the server API, chat, transcriptions) as room events, the per-reader bound, and data turned off.
/// </summary>
public sealed class LiveKitDataTests
{
    private static ParticipantInfo Phone(string identity = "phone")
    {
        ParticipantInfo info = FakeRoom.Participant("PA_" + identity, identity, 1, ParticipantInfo.Types.Kind.Sip);
        info.Attributes["sip.phoneNumber"] = "+15551234567";
        info.Attributes["sip.callStatus"] = "active";
        return info;
    }

    private static async Task<(CallsHarness Harness, ScriptedSfu Sfu)> JoinAsync(
        Func<LiveKitOptions, LiveKitOptions>? configure = null,
        LiveKitJoinOptions? join = null)
    {
        CallsHarness harness = CallsHarness.Create(configure);
        JoinResponse response = FakeRoom.Join(0, 0, Phone(), FakeRoom.Participant("PA_b", "bob"),
            FakeRoom.Participant("PA_a", "other-agent", kind: ParticipantInfo.Types.Kind.Agent));
        ScriptedSfu sfu = await harness.JoinAsync(response, join);
        return (harness, sfu);
    }

    [Fact]
    public async Task APhoneParticipantsKeys_AreReadAsDtmf_FromTheDataChannel_EachPacketOnce()
    {
        (CallsHarness harness, ScriptedSfu sfu) = await JoinAsync(o => o with { Calls = o.Calls with { Audio = new CallAudioOptions { DetectInBandDtmf = true } } });
        await using CallsHarness owned = harness;
        LiveKitCall phone = await harness.CallAsync("phone");
        await phone.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        Channel<DtmfEvent> digits = Collect(phone.Dtmf.ReadAsync());
        DataChannel reliable = await sfu.Reliable.WaitAsync(CallsHarness.Timeout);

        DateTimeOffset before = DateTimeOffset.UtcNow;
        await reliable.SendAsync(Dtmf("PA_phone", "phone", 1, 5, "5").ToByteArray());
        await reliable.SendAsync(Dtmf("PA_phone", "phone", 1, 5, "5").ToByteArray());
        await reliable.SendAsync(Dtmf("PA_phone", "phone", 2, 11, "#").ToByteArray());
        await reliable.SendAsync(Dtmf("PA_phone", "phone", 3, 12, "").ToByteArray());
        await reliable.SendAsync(Dtmf("PA_phone", "phone", 4, 9, "x").ToByteArray());
        await reliable.SendAsync(Dtmf("PA_phone", "phone", 5, 0, "d").ToByteArray());

        var received = new List<DtmfEvent>();
        using var timeout = new CancellationTokenSource(CallsHarness.Timeout);
        while (received.Count < 4)
        {
            received.Add(await digits.Reader.ReadAsync(timeout.Token));
        }

        Assert.Equal([DtmfDigit.Five, DtmfDigit.Pound, DtmfDigit.A, DtmfDigit.D], received.Select(d => d.Digit));
        Assert.All(received, d =>
        {
            Assert.Equal(DtmfSource.DataChannel, d.Source);
            Assert.Null(d.Duration);
            Assert.InRange(d.StartedAt, before, DateTimeOffset.UtcNow);
        });

        await Task.Delay(400);
        Assert.False(digits.Reader.TryRead(out _), "The repeat and the packet naming no key deliver nothing.");
        Assert.Equal(4, harness.Logs.WithEvent(5530).Count);
        Assert.Single(harness.Logs.WithEvent(5531));
        Assert.DoesNotContain(harness.Logs.Entries, log => log.Event.Id is >= 5530 and <= 5533 && log.Message.Contains('#', StringComparison.Ordinal));
    }

    [Fact]
    public async Task SendDtmf_OnAPhoneCall_SendsOneSipDtmfPerDigit_ToTheParticipant_SpacedByTheTonePlus50Ms()
    {
        (CallsHarness harness, ScriptedSfu sfu) = await JoinAsync();
        await using CallsHarness owned = harness;
        LiveKitCall phone = await harness.CallAsync("phone");
        await phone.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        Assert.True(phone.Dtmf.CanSend);
        DataChannel reliable = await sfu.Reliable.WaitAsync(CallsHarness.Timeout);
        var clock = Stopwatch.StartNew();
        Task<List<(DataPacket Packet, TimeSpan At)>> arrivals = ReadPacketsAsync(reliable, 4, clock);
        await phone.Dtmf.SendAsync("1#aD", TimeSpan.FromMilliseconds(100)).AsTask().WaitAsync(CallsHarness.Timeout);
        TimeSpan took = clock.Elapsed;
        List<(DataPacket Packet, TimeSpan At)> packets = await arrivals.WaitAsync(CallsHarness.Timeout);

        Assert.Equal([(1u, "1"), (11u, "#"), (12u, "A"), (15u, "D")], packets.Select(p => (p.Packet.SipDtmf!.Code, p.Packet.SipDtmf.Digit)));
        Assert.All(packets, p => Assert.Equal(["phone"], p.Packet.DestinationIdentities));
        Assert.Equal([1u, 2, 3, 4], packets.Select(p => p.Packet.Sequence));
        Assert.True(took >= TimeSpan.FromMilliseconds(4 * 150 - 20), $"Four digits take at least 4 × 150 ms; took {took.TotalMilliseconds:F0} ms.");

        // The spacing is the sender's: digit i leaves no sooner than i × 150 ms after the first. A packet cannot arrive
        // before it left, so that bounds every arrival from below, whereas the gap between two arrivals shrinks whenever
        // this reader is late for the first of them.
        for (int i = 1; i < packets.Count; i++)
        {
            TimeSpan earliest = TimeSpan.FromMilliseconds((150 * i) - 20);
            Assert.True(packets[i].At >= earliest, $"Digit {i + 1} arrived {packets[i].At.TotalMilliseconds:F0} ms after the send began.");
        }

        Assert.Single(harness.Logs.WithEvent(5532));
    }

    [Fact]
    public async Task AStandardParticipant_CannotSendDtmf_AndTheirSipDtmfPacketsAreRoomEvents()
    {
        (CallsHarness harness, ScriptedSfu sfu) = await JoinAsync();
        await using CallsHarness owned = harness;
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        Assert.False(bob.Dtmf.CanSend);
        await Assert.ThrowsAsync<NotSupportedException>(() => bob.Dtmf.SendAsync("1").AsTask());

        Channel<LiveKitRoomEvent> events = Collect(sfu.Room.ReadEventsAsync());
        DataChannel reliable = await sfu.Reliable.WaitAsync(CallsHarness.Timeout);
        await reliable.SendAsync(Dtmf("PA_b", "bob", 1, 3, "3").ToByteArray());
        LiveKitSipDtmfReceivedEvent dtmf = await NextAsync<LiveKitSipDtmfReceivedEvent>(events);
        Assert.Equal(("bob", 3, "3"), (dtmf.SenderIdentity, dtmf.Code, dtmf.Digit));
    }

    [Fact]
    public async Task CallData_GoesToAndFromTheParticipant_AndOtherDataIsARoomEvent()
    {
        (CallsHarness harness, ScriptedSfu sfu) = await JoinAsync();
        await using CallsHarness owned = harness;
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        Channel<LiveKitDataMessage> fromBob = Collect(bob.ReadDataAsync());
        Channel<LiveKitRoomEvent> events = Collect(sfu.Room.ReadEventsAsync());
        DataChannel reliable = await sfu.Reliable.WaitAsync(CallsHarness.Timeout);
        DataChannel lossy = await sfu.Lossy.WaitAsync(CallsHarness.Timeout);
        Assert.True(sfu.Room.DataEnabled);

        // To bob only, on both channels; and to the room.
        await bob.SendDataAsync("hi bob"u8.ToArray(), topic: "greeting");
        DataPacket toBob = (await ReadPacketsAsync(reliable, 1))[0].Packet;
        Assert.Equal(["bob"], toBob.DestinationIdentities);
        Assert.Equal(("greeting", "hi bob"), (toBob.User!.Topic, Encoding.UTF8.GetString(toBob.User.Payload.Span)));
        await bob.SendDataAsync("cursor"u8.ToArray(), reliable: false);
        DataPacket lossyToBob = (await ReadPacketsAsync(lossy, 1))[0].Packet;
        Assert.Equal(0u, lossyToBob.Sequence);
        Assert.Equal(["bob"], lossyToBob.DestinationIdentities);
        await sfu.Room.SendDataAsync("everyone"u8.ToArray(), topic: "all");
        DataPacket toRoom = (await ReadPacketsAsync(reliable, 1))[0].Packet;
        Assert.Empty(toRoom.DestinationIdentities);
        await sfu.Room.SendDataAsync("some"u8.ToArray(), to: ["bob", "phone"]);
        Assert.Equal(["bob", "phone"], (await ReadPacketsAsync(reliable, 1))[0].Packet.DestinationIdentities);

        // From bob: the call reads it. From an agent that is not a call, and from the server API: room events.
        await reliable.SendAsync(User("PA_b", "bob", "from bob", 1, "t1").ToByteArray());
        LiveKitDataMessage message = await fromBob.Reader.ReadAsync().AsTask().WaitAsync(CallsHarness.Timeout);
        Assert.Equal(("bob", "t1", "from bob"), (message.SenderIdentity, message.Topic, Encoding.UTF8.GetString(message.Payload.Span)));
        await reliable.SendAsync(User("PA_a", "other-agent", "from the agent", 1, null).ToByteArray());
        Assert.Equal("other-agent", (await NextAsync<LiveKitDataReceivedEvent>(events)).Message.SenderIdentity);
        await reliable.SendAsync(new DataPacket { User = new UserPacket { Payload = "from the server"u8.ToArray() } }.ToByteArray());
        LiveKitDataReceivedEvent server = await NextAsync<LiveKitDataReceivedEvent>(events);
        Assert.Null(server.Message.SenderIdentity);
        Assert.Equal("from the server", Encoding.UTF8.GetString(server.Message.Payload.Span));
        await reliable.SendAsync(new DataPacket { Sequence = 2, ParticipantSid = "PA_b", ParticipantIdentity = "bob", ChatMessage = new ChatMessage { Id = "c", Message = "typed" } }.ToByteArray());
        Assert.Equal("typed", (await NextAsync<LiveKitChatMessageReceivedEvent>(events)).Message.Text);
        await reliable.SendAsync(new DataPacket { Sequence = 2, ParticipantSid = "PA_a", ParticipantIdentity = "other-agent", Transcription = new Transcription { TranscribedParticipantIdentity = "bob" } }.ToByteArray());
        Assert.Equal("bob", (await NextAsync<LiveKitTranscriptionReceivedEvent>(events)).Transcription.TranscribedParticipantIdentity);
        Assert.False(fromBob.Reader.TryRead(out _), "Only bob's own messages reach his call.");
        Assert.DoesNotContain(harness.Logs.Entries, log => log.Message.Contains("from bob", StringComparison.Ordinal) || log.Message.Contains("hi bob", StringComparison.Ordinal));

        // The call's readers end with it; data cannot be sent after.
        await bob.HangUpAsync();
        await fromBob.Reader.Completion.WaitAsync(CallsHarness.Timeout);
        CallException ended = await Assert.ThrowsAsync<CallException>(() => bob.SendDataAsync("late"u8.ToArray()).AsTask());
        Assert.Equal(CallFailure.InvalidState, ended.Reason);
        await foreach (LiveKitDataMessage _ in bob.ReadDataAsync())
        {
            Assert.Fail("A reader that starts after the call ended ends at once.");
        }
    }

    [Fact]
    public async Task ACallsDataReader_KeepsTheNewest256_AndCountsTheRest()
    {
        (CallsHarness harness, ScriptedSfu sfu) = await JoinAsync();
        await using CallsHarness owned = harness;
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        await using IAsyncEnumerator<LiveKitDataMessage> reader = bob.ReadDataAsync().GetAsyncEnumerator();
        Task<bool> first = reader.MoveNextAsync().AsTask();
        DataChannel reliable = await sfu.Reliable.WaitAsync(CallsHarness.Timeout);

        await reliable.SendAsync(User("PA_b", "bob", "m0", 1, null).ToByteArray());
        Assert.True(await first.WaitAsync(CallsHarness.Timeout));
        Assert.Equal("m0", Encoding.UTF8.GetString(reader.Current.Payload.Span));

        // The reader is not reading now: 300 messages, of which the newest 256 wait.
        for (uint i = 1; i <= 300; i++)
        {
            await reliable.SendAsync(User("PA_b", "bob", $"m{i}", i + 1, null).ToByteArray());
        }

        await CallsHarness.EventuallyAsync(() => bob.DroppedDataMessages == 44, $"44 dropped (now {bob.DroppedDataMessages}).");
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("m45", Encoding.UTF8.GetString(reader.Current.Payload.Span));
        Assert.NotEmpty(harness.Logs.WithEvent(5533));
    }

    [Fact]
    public async Task WithDataOff_PhoneCallsCannotSendDtmf_AndRoomsRefuseData()
    {
        (CallsHarness harness, ScriptedSfu sfu) = await JoinAsync(join: new LiveKitJoinOptions { Data = false });
        await using CallsHarness owned = harness;
        LiveKitCall phone = await harness.CallAsync("phone");
        await phone.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        Assert.False(sfu.Room.DataEnabled);
        Assert.False(phone.Dtmf.CanSend);
        await Assert.ThrowsAsync<NotSupportedException>(() => phone.Dtmf.SendAsync("1").AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => sfu.Room.SendDataAsync("x"u8.ToArray()).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => phone.SendDataAsync("x"u8.ToArray()).AsTask());
        Assert.DoesNotContain(sfu.Requests, r => r.Offer is { } offer && offer.Sdp.Contains("m=application", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DataOffWhileDialing_IsAStartupWarning()
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with { Data = false, Sip = new LiveKitSipOptions { TrunkId = "ST_x" } });
        await harness.Rooms.StartAsync();
        CapturedLog warning = Assert.Single(harness.Logs.WithEvent(5570));
        Assert.Contains("Data is off while Sip:TrunkId is set", warning.Message, StringComparison.Ordinal);

        await using CallsHarness quiet = CallsHarness.Create(o => o with { Sip = new LiveKitSipOptions { TrunkId = "ST_x" } });
        await quiet.Rooms.StartAsync();
        Assert.Empty(quiet.Logs.WithEvent(5570));
    }

    [Fact]
    public async Task TheRoomClient_GetsDataAndIceTcp_FromTheOptions_AndTheJoin()
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with { Data = false, Calls = o.Calls with { IceTcp = HPD.Media.WebRTC.IceTcpPolicy.Disabled } });
        var seen = new List<LiveKitRoomOptions>();
        harness.Rooms.Connect = (options, ct) =>
        {
            lock (seen)
            {
                seen.Add(options);
            }

            return LiveKitConnectionMembership.ConnectAsync(options, ct);
        };

        ScriptedSfu off = await harness.JoinAsync();
        JoinResponse second = FakeRoom.Join();
        second.Room!.Name = "room-b";
        ScriptedSfu on = await harness.JoinAsync(second, new LiveKitJoinOptions { Data = true });
        Assert.Equal([(false, HPD.Media.WebRTC.IceTcpPolicy.Disabled), (true, HPD.Media.WebRTC.IceTcpPolicy.Disabled)], seen.Select(o => (o.Data, o.IceTcp)));
        Assert.False(off.Room.DataEnabled);
        Assert.True(on.Room.DataEnabled);
    }

    private static DataPacket Dtmf(string sid, string identity, uint sequence, uint code, string digit) => new()
    {
        Sequence = sequence,
        ParticipantSid = sid,
        ParticipantIdentity = identity,
        SipDtmf = new SipDTMF { Code = code, Digit = digit }
    };

    private static DataPacket User(string sid, string identity, string text, uint sequence, string? topic) => new()
    {
        Sequence = sequence,
        ParticipantSid = sid,
        ParticipantIdentity = identity,
        User = new UserPacket { Payload = Encoding.UTF8.GetBytes(text), Topic = topic }
    };

    private static async Task<List<(DataPacket Packet, TimeSpan At)>> ReadPacketsAsync(DataChannel channel, int count, Stopwatch? clock = null)
    {
        clock ??= Stopwatch.StartNew();
        var packets = new List<(DataPacket, TimeSpan)>(count);
        using var cts = new CancellationTokenSource(CallsHarness.Timeout);
        while (packets.Count < count)
        {
            await foreach (DataChannelMessage message in channel.ReadAsync(cts.Token))
            {
                packets.Add((DataPacket.Parse(message.Data.Span), clock.Elapsed));
                break;
            }
        }

        return packets;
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

    private static async Task<T> NextAsync<T>(Channel<LiveKitRoomEvent> events)
        where T : LiveKitRoomEvent
    {
        using var timeout = new CancellationTokenSource(CallsHarness.Timeout);
        while (true)
        {
            if (await events.Reader.ReadAsync(timeout.Token) is T match)
            {
                return match;
            }
        }
    }
}
