#nullable enable

using System.Buffers.Binary;

namespace HPD.Media.Sctp.Tests;

public sealed class SctpAssociationStateTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public void OneSideInitiates_TheOtherAnswersStatelessly()
    {
        var sim = new SctpSimulator(1);
        sim.Start(aInitiates: true, bInitiates: false);
        sim.Establish();
        Assert.Equal(sim.A.Association.LocalVerificationTag, sim.B.Association.PeerVerificationTag);
        Assert.Equal(sim.B.Association.LocalVerificationTag, sim.A.Association.PeerVerificationTag);

        // The four-way handshake, then nothing more.
        Assert.Equal(1, Packets.Count(sim.A.Sent, SctpChunkType.Init));
        Assert.Equal(1, Packets.Count(sim.B.Sent, SctpChunkType.InitAck));
        Assert.Equal(1, Packets.Count(sim.A.Sent, SctpChunkType.CookieEcho));
        Assert.Equal(1, Packets.Count(sim.B.Sent, SctpChunkType.CookieAck));
        Assert.Equal(0u, Packets.Tag(sim.A.Sent[0]));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 3)]
    [InlineData(3, 7)]
    [InlineData(4, 15)]
    [InlineData(5, 40)]
    public void BothSidesInitiate_TheCollisionResolvesToOneAssociation(int seed, int skewMs)
    {
        var sim = new SctpSimulator(seed, new NetworkConditions { Delay = TimeSpan.FromMilliseconds(10) });
        sim.A.Association.StartForTesting(sim.A, initiate: true);
        sim.Run(TimeSpan.FromMilliseconds(skewMs));
        sim.B.Association.StartForTesting(sim.B, initiate: true);
        sim.Establish();
        Assert.Equal(sim.A.Association.LocalVerificationTag, sim.B.Association.PeerVerificationTag);
        Assert.Equal(sim.B.Association.LocalVerificationTag, sim.A.Association.PeerVerificationTag);

        DataChannel a = Open(sim.A.Association, 1);
        DataChannel b = Open(sim.B.Association, 1);
        _ = a.SendAsync("ping"u8.ToArray());
        _ = b.SendAsync("pong"u8.ToArray());
        Assert.True(sim.RunUntil(() => a.Reader.Count == 1 && b.Reader.Count == 1, Limit));
        Assert.True(b.TryRead(out DataChannelMessage atB));
        Assert.Equal("ping"u8.ToArray(), atB.Data.ToArray());
    }

    [Fact]
    public void ACookieWithAnAlteredByte_IsIgnored()
    {
        var sim = new SctpSimulator(2);
        sim.A.Muted = true;
        sim.Start(aInitiates: true, bInitiates: false);
        sim.B.Association.HandlePacket(sim.A.Sent[0]);
        byte[] initAck = sim.B.Sent.Single();
        var (_, _, ackValue) = Packets.Chunks(initAck).Single();
        Assert.True(InitChunkView.TryParse(ackValue, out InitChunkView ack));
        byte[] cookie = ack.StateCookie.ToArray();
        cookie[20] ^= 1;
        sim.B.Association.HandlePacket(Packets.Build(ack.InitiateTag, Packets.Chunk((byte)SctpChunkType.CookieEcho, 0, cookie)));
        Assert.Equal(SctpAssociationState.New, sim.B.Association.State);
        Assert.Single(sim.B.Sent);
    }

    [Fact]
    public void AnExpiredCookie_IsAnsweredWithStaleCookie()
    {
        var sim = new SctpSimulator(3, configure: o => o with { CookieLifetime = TimeSpan.FromSeconds(2) });
        sim.A.Muted = true;
        sim.Start(aInitiates: true, bInitiates: false);
        sim.B.Association.HandlePacket(sim.A.Sent[0]);
        var (_, _, ackValue) = Packets.Chunks(sim.B.Sent.Single()).Single();
        Assert.True(InitChunkView.TryParse(ackValue, out InitChunkView ack));
        byte[] cookie = ack.StateCookie.ToArray();
        sim.Time.Advance(TimeSpan.FromSeconds(3));
        sim.B.Association.HandlePacket(Packets.Build(ack.InitiateTag, Packets.Chunk((byte)SctpChunkType.CookieEcho, 0, cookie)));
        Assert.Equal(SctpAssociationState.New, sim.B.Association.State);
        byte[] error = sim.B.Sent.Last();
        var (type, _, value) = Packets.Chunks(error).Single();
        Assert.Equal((byte)SctpChunkType.Error, type);
        Assert.Equal(SctpErrorCause.StaleCookie, BinaryPrimitives.ReadUInt16BigEndian(value));
        Assert.True(BinaryPrimitives.ReadUInt32BigEndian(value.AsSpan(4)) >= 900_000);
    }

    [Fact]
    public void AStaleCookie_IsRetriedWithACookiePreservative()
    {
        // The network takes longer than the cookie lives: the first COOKIE ECHO is stale, the retry asks for more time.
        var sim = new SctpSimulator(4, new NetworkConditions { Delay = TimeSpan.FromMilliseconds(800) }, o => o with { CookieLifetime = TimeSpan.FromSeconds(1), RtoInitial = TimeSpan.FromSeconds(10), RtoMax = TimeSpan.FromSeconds(20) });
        sim.Start(aInitiates: true, bInitiates: false);
        sim.Establish(TimeSpan.FromSeconds(20));
        Assert.Equal(2, Packets.Count(sim.A.Sent, SctpChunkType.Init));
        Assert.Contains(sim.A.Sent.Where(p => Packets.Has(p, SctpChunkType.Init)).Skip(1), packet =>
            InitChunkView.TryParse(Packets.Chunks(packet).Single().Value, out InitChunkView init) && init.CookiePreservativeMs > 0);
    }

    [Fact]
    public void APeerThatNeverAnswers_FailsSetupAfterTheInitRetransmissions()
    {
        var sim = new SctpSimulator(5, new NetworkConditions { Loss = 1.0 }, o => o with { MaxInitRetransmissions = 3, RtoMax = TimeSpan.FromSeconds(4) });
        Task<DataChannel> open = sim.A.Association.OpenNegotiatedAsync(new DataChannelOptions { Id = 1, Label = "x" }).AsTask();
        sim.Start(aInitiates: true, bInitiates: false);
        Assert.True(sim.RunUntil(() => sim.A.Association.State == SctpAssociationState.Closed, TimeSpan.FromMinutes(1)));
        Assert.Equal(4, Packets.Count(sim.A.Sent, SctpChunkType.Init));
        Assert.Contains("did not answer INIT", sim.A.Association.CloseReason);
        Assert.Throws<AggregateException>(() => open.Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Abort_FromEitherSide_ClosesBothWithTheReason(bool aAborts)
    {
        var sim = new SctpSimulator(6);
        sim.Start();
        sim.Establish();
        SimulatedEndpoint aborting = aAborts ? sim.A : sim.B;
        SimulatedEndpoint other = aAborts ? sim.B : sim.A;
        DataChannel channel = Open(other.Association, 3);
        await aborting.Association.DisposeAsync();
        Assert.Equal(SctpAssociationState.Closed, aborting.Association.State);
        Assert.True(sim.RunUntil(() => other.Association.State == SctpAssociationState.Closed, Limit));
        Assert.Contains("user-initiated abort", other.Association.CloseReason);
        Assert.Contains("disposed", other.Association.CloseReason);
        Assert.Equal(DataChannelState.Closed, channel.State);
        await Assert.ThrowsAsync<SctpAssociationException>(() => channel.SendAsync(new byte[1]).AsTask());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Shutdown_FromEitherOrBothSides_DeliversQueuedDataThenCloses(bool aShuts, bool bShuts)
    {
        var sim = new SctpSimulator(7, new NetworkConditions { Loss = 0.1 });
        sim.Start();
        sim.Establish();
        DataChannel a = Open(sim.A.Association, 4);
        DataChannel b = Open(sim.B.Association, 4);
        for (int i = 0; i < 50; i++)
        {
            _ = a.SendAsync(BitConverter.GetBytes(i));
            _ = b.SendAsync(BitConverter.GetBytes(i));
        }

        Task? aDone = aShuts ? sim.A.Association.ShutdownAsync() : null;
        Task? bDone = bShuts ? sim.B.Association.ShutdownAsync() : null;
        Assert.True(sim.RunUntil(() => sim.A.Association.State == SctpAssociationState.Closed && sim.B.Association.State == SctpAssociationState.Closed, TimeSpan.FromMinutes(2)),
            $"A {sim.A.Association.State}, B {sim.B.Association.State}");
        Assert.Equal(50, a.Reader.Count);
        Assert.Equal(50, b.Reader.Count);
        Assert.Contains("shut down", sim.A.Association.CloseReason);
        Assert.Contains("shut down", sim.B.Association.CloseReason);
        Assert.True(Packets.Count(sim.A.Sent.Concat(sim.B.Sent), SctpChunkType.ShutdownComplete) >= 1);
        Assert.True(aDone?.IsCompletedSuccessfully ?? true);
        Assert.True(bDone?.IsCompletedSuccessfully ?? true);
    }

    [Fact]
    public void SendAfterShutdownStarted_IsRefused()
    {
        var sim = new SctpSimulator(8);
        sim.Start();
        sim.Establish();
        DataChannel a = Open(sim.A.Association, 4);
        _ = sim.A.Association.ShutdownAsync();
        Assert.ThrowsAny<Exception>(() => a.SendAsync(new byte[3]).AsTask().GetAwaiter().GetResult());
    }

    [Fact]
    public void UnknownChunkTypes_AreSkippedOrReportedByTheirHighBits()
    {
        var sim = new SctpSimulator(9);
        sim.Start();
        sim.Establish();
        uint tag = sim.B.Association.LocalVerificationTag;
        int before = sim.B.Sent.Count;

        // 0x40: stop and report; 0xC1: skip and report; 0x81: skip silently; 0x0D (CWR, not negotiated): stop silently.
        sim.B.Association.HandlePacket(Packets.Build(tag, Packets.Chunk(0x81, 0, [1, 2, 3, 4]), Packets.Chunk(0xC1, 0, [9]), Packets.Chunk(0x40, 0, [])));
        var reported = sim.B.Sent.Skip(before).SelectMany(Packets.Chunks).Where(c => c.Type == (byte)SctpChunkType.Error).ToList();
        Assert.Equal(2, reported.Count);
        Assert.All(reported, chunk => Assert.Equal(SctpErrorCause.UnrecognizedChunkType, BinaryPrimitives.ReadUInt16BigEndian(chunk.Value)));
        Assert.Equal(0xC1, reported[0].Value[4]);
        Assert.Equal(0x40, reported[1].Value[4]);
        Assert.Equal(SctpAssociationState.Established, sim.B.Association.State);
    }

    [Fact]
    public void Heartbeat_IsAnsweredWithItsInformation()
    {
        var sim = new SctpSimulator(10);
        sim.Start();
        sim.Establish();
        byte[] info = [0, 1, 0, 8, 0xDE, 0xAD, 0xBE, 0xEF];
        int before = sim.B.Sent.Count;
        sim.B.Association.HandlePacket(Packets.Build(sim.B.Association.LocalVerificationTag, Packets.Chunk((byte)SctpChunkType.Heartbeat, 0, info)));
        var ack = sim.B.Sent.Skip(before).SelectMany(Packets.Chunks).Single(c => c.Type == (byte)SctpChunkType.HeartbeatAck);
        Assert.Equal(info, ack.Value);
    }

    [Fact]
    public void PacketsWithABadChecksumWrongTagOrWrongPort_AreDiscarded()
    {
        var sim = new SctpSimulator(11);
        sim.Start();
        sim.Establish();
        uint tag = sim.B.Association.LocalVerificationTag;
        byte[] abort = Packets.Build(tag, Packets.Chunk((byte)SctpChunkType.Abort, 0, []));
        byte[] badChecksum = abort.ToArray();
        badChecksum[8] ^= 1;
        sim.B.Association.HandlePacket(badChecksum);
        sim.B.Association.HandlePacket(Packets.Build(tag + 1, Packets.Chunk((byte)SctpChunkType.Abort, 0, [])));
        sim.B.Association.HandlePacket(Packets.Build(tag, Packets.Chunk((byte)SctpChunkType.Abort, 1, []))); // T bit with our tag
        byte[] wrongPort = abort.ToArray();
        wrongPort[3] = 1;
        SctpCrc32c.Write(wrongPort);
        sim.B.Association.HandlePacket(wrongPort);
        Assert.Equal(SctpAssociationState.Established, sim.B.Association.State);
        sim.B.Association.HandlePacket(abort);
        Assert.Equal(SctpAssociationState.Closed, sim.B.Association.State);
    }

    [Fact]
    public void AnInitWithOtherChunksOrANonZeroTag_IsDiscarded()
    {
        var sim = new SctpSimulator(12);
        sim.A.Muted = true;
        sim.Start(aInitiates: true, bInitiates: false);
        byte[] init = sim.A.Sent[0];
        var (_, _, initValue) = Packets.Chunks(init).Single();
        sim.B.Association.HandlePacket(Packets.Build(5, Packets.Chunk((byte)SctpChunkType.Init, 0, initValue)));
        sim.B.Association.HandlePacket(Packets.Build(0, Packets.Chunk((byte)SctpChunkType.Init, 0, initValue), Packets.Chunk((byte)SctpChunkType.CookieAck, 0, [])));
        Assert.Empty(sim.B.Sent);
        sim.B.Association.HandlePacket(init);
        Assert.Single(sim.B.Sent);
    }

    [Fact]
    public void APeerRestart_IsRecognizedAndDataFlowsAgain()
    {
        var sim = new SctpSimulator(13);
        sim.Start();
        sim.Establish();
        DataChannel a = Open(sim.A.Association, 2);
        DataChannel b = Open(sim.B.Association, 2);
        _ = a.SendAsync(new byte[] { 1 });
        Assert.True(sim.RunUntil(() => b.Reader.Count == 1, Limit));
        uint oldPeerTag = sim.A.Association.PeerVerificationTag;

        // B restarts: a fresh association on the same endpoint initiates towards A, which still has its TCB.
        var restarted = new SctpAssociation(new SctpAssociationOptions { TimeProvider = sim.Time });
        var replacement = new SimulatedEndpoint(sim, "B'", restarted) { Peer = sim.A };
        sim.A.Peer = replacement;
        DataChannel b2 = Open(restarted, 2);
        restarted.StartForTesting(replacement, initiate: true);
        Assert.True(sim.RunUntil(() => restarted.State == SctpAssociationState.Established, Limit));
        Assert.Equal(SctpAssociationState.Established, sim.A.Association.State);
        Assert.NotEqual(oldPeerTag, sim.A.Association.PeerVerificationTag);
        Assert.Equal(restarted.LocalVerificationTag, sim.A.Association.PeerVerificationTag);

        _ = a.SendAsync(new byte[] { 2 });
        _ = b2.SendAsync(new byte[] { 3 });
        Assert.True(sim.RunUntil(() => b2.Reader.Count == 1 && a.Reader.Count == 1, Limit));
        Assert.True(b2.TryRead(out DataChannelMessage message));
        Assert.Equal(new byte[] { 2 }, message.Data.ToArray());
    }

    [Fact]
    public void AnInitWhileEstablished_IsAnsweredWithTieTagsAndChangesNothing()
    {
        var sim = new SctpSimulator(14);
        sim.Start();
        sim.Establish();
        byte[] init = new byte[InitChunkWriter.ValueLength(0, 0, false)];
        InitChunkWriter.Write(init, 0x5555, 100000, 10, 10, 1, [], [], 0);
        int before = sim.B.Sent.Count;
        sim.B.Association.HandlePacket(Packets.Build(0, Packets.Chunk((byte)SctpChunkType.Init, 0, init)));
        byte[] reply = sim.B.Sent.Skip(before).Single();
        Assert.Equal(0x5555u, Packets.Tag(reply));
        Assert.True(InitChunkView.TryParse(Packets.Chunks(reply).Single().Value, out InitChunkView ack));
        Assert.NotEqual(sim.B.Association.LocalVerificationTag, ack.InitiateTag);
        Assert.Equal(SctpAssociationState.Established, sim.B.Association.State);
    }

    [Fact]
    public void ADataChunkWithoutUserData_AbortsWithNoUserData()
    {
        var sim = new SctpSimulator(15);
        sim.Start();
        sim.Establish();
        byte[] value = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(value, sim.B.Association.ReceivedCumulativeTsn + 1);
        sim.B.Association.HandlePacket(Packets.Build(sim.B.Association.LocalVerificationTag, Packets.Chunk(0, 3, value)));
        Assert.Equal(SctpAssociationState.Closed, sim.B.Association.State);
        var abort = Packets.Chunks(sim.B.Sent.Last()).Single();
        Assert.Equal((byte)SctpChunkType.Abort, abort.Type);
        Assert.Equal(SctpErrorCause.NoUserData, BinaryPrimitives.ReadUInt16BigEndian(abort.Value));
    }

    [Fact]
    public void ASackForAnUnsentTsn_AbortsWithProtocolViolation()
    {
        var sim = new SctpSimulator(16);
        sim.Start();
        sim.Establish();
        byte[] value = new byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(value, sim.B.Association.NextTsn + 10);
        BinaryPrimitives.WriteUInt32BigEndian(value.AsSpan(4), 1000);
        sim.B.Association.HandlePacket(Packets.Build(sim.B.Association.LocalVerificationTag, Packets.Chunk((byte)SctpChunkType.Sack, 0, value)));
        Assert.Equal(SctpAssociationState.Closed, sim.B.Association.State);
        Assert.Contains("never sent", sim.B.Association.CloseReason);
    }

    internal static DataChannel Open(SctpAssociation association, ushort id, Func<DataChannelOptions, DataChannelOptions>? configure = null)
    {
        DataChannelOptions options = new() { Id = id, Label = "c" + id };
        options = configure?.Invoke(options) ?? options;
        ValueTask<DataChannel> open = association.OpenNegotiatedAsync(options);
        if (open.IsCompleted)
        {
            return open.Result;
        }

        // Before establishment the channel is registered at once; the task completes when the association comes up.
        _ = open.AsTask().ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
        return association.FindChannelForTesting(id)!;
    }
}
