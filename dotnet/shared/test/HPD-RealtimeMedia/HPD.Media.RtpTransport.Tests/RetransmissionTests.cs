#nullable enable

using System.Buffers;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>The plaintext retransmission store and the re-protect resend path (design section 3.3, step 5).</summary>
public sealed class RetransmissionTests
{
    private const long Frequency = TimeSpan.TicksPerSecond;
    private static readonly RtpRetransmissionOptions Audio = RtpRetransmissionOptions.AudioDefault;

    private static byte[] Packet(ushort seq) => Wire.Rtp(Wire.LocalSsrc, seq, seq * 960u, payloadLength: 10, fill: (byte)seq);

    /// <summary>Keeps a packet and records that it went out, as the egress loop does.</summary>
    private static void StoreSent(RtpRetransmissionStore store, ushort seq, ulong extended, byte[] packet, in RtpExtensionValues values, long now)
    {
        store.Store(seq, extended, packet, values, now);
        Assert.True(store.RecordTransmission(seq, RtpHeaderExtensionMap.Empty, default));
    }

    private static RetransmissionLookup Take(RtpRetransmissionStore store, ushort seq, long now, ulong latest, out byte[] packet, out RtpExtensionValues values)
    {
        byte[] buffer = new byte[256];
        RetransmissionLookup result = store.TryTakeForResend(seq, now, buffer, latest, RtpHeaderExtensionMap.Empty, out int length, out values, out _, out _);
        packet = buffer[..length];
        return result;
    }

    [Fact]
    public void Store_KeepsThePlaintextPacketAndItsExtensionValues()
    {
        using var store = new RtpRetransmissionStore(Audio, Frequency);
        var values = new RtpExtensionValues { AudioLevel = new RtpAudioLevel(40, voice: true) };

        StoreSent(store, 100, 100, Packet(100), values, now: 0);

        Assert.Equal(RetransmissionLookup.Found, Take(store, 100, 10, 100, out byte[] packet, out RtpExtensionValues kept));
        Assert.Equal(Packet(100), packet);
        Assert.Equal(40, kept.AudioLevel.Level);
        Assert.True(kept.AudioLevel.Voice);
    }

    [Fact]
    public void Audio_IsSizedByTimeAndCount_512PacketsOrTenSeconds()
    {
        Assert.Equal(512, RtpRetransmissionOptions.AudioDefault.MaxPackets);
        Assert.Equal(TimeSpan.FromSeconds(10), RtpRetransmissionOptions.AudioDefault.MaxAge);
        Assert.Equal(2048, RtpRetransmissionOptions.VideoDefault.MaxPackets);
        Assert.Equal(TimeSpan.FromSeconds(1), RtpRetransmissionOptions.VideoDefault.MaxAge);
        using var store = new RtpRetransmissionStore(Audio, Frequency);
        Assert.Equal(512, store.Capacity);
    }

    [Fact]
    public void Store_ForgetsAPacketOlderThanTheMaximumAge()
    {
        using var store = new RtpRetransmissionStore(Audio, Frequency);
        StoreSent(store, 5, 5, Packet(5), default, now: 0);

        Assert.Equal(RetransmissionLookup.Found, Take(store, 5, 9 * Frequency, 5, out _, out _));
        StoreSent(store, 6, 6, Packet(6), default, now: 0);
        Assert.Equal(RetransmissionLookup.NotStored, Take(store, 6, (10 * Frequency) + 1, 6, out _, out _));
    }

    [Fact]
    public void Store_ReusesASlotAfter512Packets_SoTheOlderOneIsGone()
    {
        using var store = new RtpRetransmissionStore(Audio, Frequency);
        StoreSent(store, 1, 1, Packet(1), default, now: 0);
        StoreSent(store, 513, 513, Packet(513), default, now: 0);

        Assert.Equal(RetransmissionLookup.NotStored, Take(store, 1, 1, 513, out _, out _));
        Assert.Equal(RetransmissionLookup.Found, Take(store, 513, 1, 513, out _, out _));
    }

    [Fact]
    public void Resend_IsThrottledTo100Milliseconds_PerPacket()
    {
        using var store = new RtpRetransmissionStore(Audio, Frequency);
        StoreSent(store, 7, 7, Packet(7), default, now: 0);
        StoreSent(store, 8, 8, Packet(8), default, now: 0);

        long start = 5 * Frequency;
        Assert.Equal(RetransmissionLookup.Found, Take(store, 7, start, 8, out _, out _));
        Assert.Equal(RetransmissionLookup.Throttled, Take(store, 7, start + (99 * Frequency / 1000), 8, out _, out _));
        Assert.Equal(RetransmissionLookup.Found, Take(store, 8, start + (50 * Frequency / 1000), 8, out _, out _));
        Assert.Equal(RetransmissionLookup.Found, Take(store, 7, start + (100 * Frequency / 1000), 8, out _, out _));
        Assert.Equal(TimeSpan.FromMilliseconds(100), RtpTransportLimits.MinResendInterval);
    }

    [Theory]
    [InlineData(0xFFF0UL, 0x10005UL, true)]        // from before the latest rollover: indexed with ROC - 1 (RFC 3711 section 3.3.1)
    [InlineData(0x10001UL, 0x10005UL, true)]
    [InlineData(100UL, 5000UL, true)]
    [InlineData(1UL, 0x8000UL, true)]              // 2^15 - 1 behind: still unambiguous
    [InlineData(0UL, 0x8000UL, false)]             // 2^15 behind: the index estimate is ambiguous
    [InlineData(5UL, 0x20005UL, false)]
    [InlineData(5000UL, 4999UL, false)]            // from the future
    public void CanProtectAgain_RequiresLessThan2To15Behind_AcrossRolloversToo(ulong packet, ulong latest, bool allowed)
    {
        Assert.Equal(allowed, RtpRetransmissionStore.CanProtectAgain(packet, latest));
    }

    [Fact]
    public void Store_ReportsTooOld_ForAPacket2To15OrMoreBehind_AndFoundAcrossARollover()
    {
        using var store = new RtpRetransmissionStore(Audio, Frequency);
        StoreSent(store, 0xFFF0, 0xFFF0, Packet(0xFFF0), default, now: 0);
        StoreSent(store, 1, 1, Packet(1), default, now: 0);

        Assert.Equal(RetransmissionLookup.Found, Take(store, 0xFFF0, 1, 0x10005, out _, out _));
        Assert.Equal(RetransmissionLookup.TooOld, Take(store, 1, 1, 0x8001, out _, out _));
    }

    [Fact]
    public async Task Nack_ResendsThePlaintextStoredPacketProtectedAgain_ByteForByteTheOriginal()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = TransportKit.Create(left);
        for (uint i = 0; i < 5; i++)
        {
            await kit.SendAsync(i * 960, level: new RtpAudioLevel((byte)(10 + i), voice: true));
        }

        IReadOnlyList<byte[]> original = await kit.Path.WaitForSentAsync(5);
        ushort wanted = Wire.Sequence(original[2]);
        ushort other = Wire.Sequence(original[3]);
        kit.Process(NackFromPeer(right, wanted, other));
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(7);

        // RFC 3711 section 3.3: the same key and index give the same keystream and tag, so the packet on the wire is the same.
        Assert.Equal(original[2], sent[5]);
        Assert.Equal(original[3], sent[6]);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.RetransmittedPackets == 2);
        Assert.Equal(2, kit.Transport.Statistics.RetransmittedPackets);
        Assert.Equal(5, kit.Transport.Statistics.SentRtpPackets);
        Assert.Equal(2, kit.Sender.Statistics.RetransmittedPackets);
        Assert.Equal(1, kit.Sender.Statistics.NacksReceived);
        Assert.Equal(5u, kit.Sender.Statistics.PacketCount);
    }

    [Fact]
    public async Task Nack_ASecondRequestWithin100Milliseconds_IsThrottled_AndALaterOneResends()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = TransportKit.Create(left);
        await kit.SendAsync(0);
        ushort sequence = Wire.Sequence((await kit.Path.WaitForSentAsync(1))[0]);

        kit.Process(NackFromPeer(right, sequence));
        await kit.Path.WaitForSentAsync(2);
        kit.Time.Advance(TimeSpan.FromMilliseconds(60));
        kit.Process(NackFromPeer(right, sequence));
        await FakePath.SettleAsync();

        Assert.Equal(2, kit.Path.SentCount);
        Assert.Equal(1, kit.Sender.Statistics.RetransmissionsSkipped);

        kit.Time.Advance(TimeSpan.FromMilliseconds(60));
        kit.Process(NackFromPeer(right, sequence));
        await kit.Path.WaitForSentAsync(3);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.RetransmittedPackets == 2);
        Assert.Equal(2, kit.Transport.Statistics.RetransmittedPackets);
    }

    [Fact]
    public async Task Nack_ForAPacketNotStored_IsSkippedAndCounted()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = TransportKit.Create(left);
        await kit.SendAsync(0);
        ushort sequence = Wire.Sequence((await kit.Path.WaitForSentAsync(1))[0]);

        kit.Process(NackFromPeer(right, (ushort)(sequence + 100)));
        await FakePath.SettleAsync();

        Assert.Equal(1, kit.Path.SentCount);
        Assert.Equal(1, kit.Sender.Statistics.RetransmissionsSkipped);
    }

    [Fact]
    public async Task Nack_WithoutNackNegotiated_ResendsNothing()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        await using TransportKit kit = TransportKit.Create(left, nack: false);
        await kit.SendAsync(0);
        ushort sequence = Wire.Sequence((await kit.Path.WaitForSentAsync(1))[0]);

        kit.Process(NackFromPeer(right, sequence));
        await FakePath.SettleAsync();

        Assert.Equal(1, kit.Path.SentCount);
        Assert.Equal(1, kit.Sender.Statistics.NacksReceived);
    }

    [Fact]
    public async Task Nack_ForPacketsFromBeforeTheSequenceRollover_IsAnswered_ByteForByte_AndLaterPacketsStillAuthenticate()
    {
        await using LoopbackPair pair = LoopbackPair.Create();
        (_, RtpKeying right) = Keys.Pair();
        pair.Left.Sender.SetNextSequenceNumberForTesting(0xFFFC);
        for (uint i = 0; i < 8; i++)
        {
            await pair.Left.SendAsync(i * 960);
        }

        await WaitForPacketsAsync(pair.Right, 8);
        IReadOnlyList<byte[]> sentBefore = await pair.Left.Path.WaitForSentAsync(8);
        pair.Left.Process(NackFromPeer(right, 0xFFFD, 0x0001));
        await pair.Left.Path.WaitForSentAsync(10);
        await SendPathTests.WaitUntilAsync(() => pair.Left.Transport.Statistics.RetransmittedPackets == 2);

        // Packets from before the rollover are protected again with ROC - 1 (RFC 3711 section 3.3.1) and are the same bytes.
        Assert.Equal(0, pair.Left.Sender.Statistics.RetransmissionsSkipped);
        Assert.Equal(sentBefore[1], pair.Left.Path.Sent[8]);
        Assert.Equal(sentBefore[5], pair.Left.Path.Sent[9]);

        for (uint i = 8; i < 12; i++)
        {
            await pair.Left.SendAsync(i * 960);
        }

        await WaitForPacketsAsync(pair.Right, 12);
        Assert.Equal(12, pair.Right.Receiver.Statistics.PacketsReceived);
    }

    [Fact]
    public async Task Resend_GoesThroughThePacerAtRetransmissionPriority_AfterQueuedAudio()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        var gate = new TaskCompletionSource();
        var path = new FakePath { SendGate = gate.Task };
        await using TransportKit kit = TransportKit.Create(left, path: path);

        // The first packet is held inside the path; two more audio packets queue behind it.
        await kit.SendAsync(0);
        await PacketsInPacerAsync(kit, 0);
        gate.SetResult();
        ushort first = Wire.Sequence((await kit.Path.WaitForSentAsync(1))[0]);
        path.SendGate = new TaskCompletionSource().Task;
        await kit.SendAsync(960);
        await PacketsInPacerAsync(kit, 0);
        kit.Process(NackFromPeer(right, first));
        await kit.SendAsync(1920);
        Assert.Equal(1, kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Audio));
        Assert.Equal(1, kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Retransmission));
    }

    private static async Task PacketsInPacerAsync(TransportKit kit, int expected)
    {
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Audio) == expected || kit.Path.SentCount > 0);
        await Task.Delay(30);
    }

    private static async Task WaitForPacketsAsync(TransportKit kit, long count) =>
        await SendPathTests.WaitUntilAsync(() => kit.Receiver.Statistics.PacketsReceived >= count);

    /// <summary>An SRTCP compound the peer sends: a receiver report and a generic NACK for the local SSRC.</summary>
    internal static byte[] NackFromPeer(RtpKeying peerKeys, params ushort[] lost) => Protect(peerKeys, 0x66666666, Wire.Join(Wire.ReceiverReport(0x66666666), Wire.Nack(0x66666666, Wire.LocalSsrc, lost)));

    internal static byte[] Protect(RtpKeying peerKeys, uint ssrc, byte[] compound)
    {
        IPacketProtector protector = PeerContexts.GetOrAdd(peerKeys, ssrc);
        byte[] buffer = new byte[compound.Length + 64];
        compound.CopyTo(buffer, 0);
        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(buffer, compound.Length, out int length));
        return buffer[..length];
    }
}

/// <summary>The peer side's SRTCP contexts: one per keying and SSRC, so its index keeps counting.</summary>
internal static class PeerContexts
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RtpKeying, Dictionary<uint, IPacketProtector>> Contexts = new();

    public static IPacketProtector GetOrAdd(RtpKeying keying, uint ssrc)
    {
        Dictionary<uint, IPacketProtector> table = Contexts.GetOrCreateValue(keying);
        lock (table)
        {
            if (!table.TryGetValue(ssrc, out IPacketProtector? protector))
            {
                table[ssrc] = protector = keying.Factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, ssrc);
            }

            return protector;
        }
    }
}
