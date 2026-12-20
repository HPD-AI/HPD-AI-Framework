#nullable enable

using HPD.Media.Srtp;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// A resend on the media SSRC repeats its original byte for byte (design 3.1, 3.5, R7; review finding I-06). It goes through
/// SRTP again under the same index, and the header is authenticated data: for an AEAD profile the same key and nonce with a
/// changed header would break GCM (RFC 7714 section 8.1), so the header must not change. The store keeps what the egress
/// loop wrote, and the egress loop writes exactly that.
/// </summary>
public sealed class SameSsrcResendTests
{
    private static readonly byte[] GcmKeyA = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
    private static readonly byte[] GcmKeyB = Convert.FromHexString("F0F1F2F3F4F5F6F7F8F9FAFBFCFDFEFF");
    private static readonly byte[] GcmSalt = Convert.FromHexString("A0A1A2A3A4A5A6A7A8A9AAAB");

    public static TheoryData<string> Profiles => new() { "AES-CM-HMAC-SHA1-80", "AEAD-AES-128-GCM" };

    private static (RtpKeying Left, RtpKeying Right) KeysFor(string profile)
    {
        if (profile == "AES-CM-HMAC-SHA1-80")
        {
            return Keys.Pair();
        }

        RtpKeying Make(byte[] outbound, byte[] inbound) => RtpKeying.Sdes(new SrtpProtectionMaterial
        {
            Profile = SrtpProtectionProfile.AeadAes128Gcm,
            OutboundMasterKey = outbound,
            OutboundMasterSalt = GcmSalt,
            InboundMasterKey = inbound,
            InboundMasterSalt = GcmSalt
        });
        return (Make(GcmKeyA, GcmKeyB), Make(GcmKeyB, GcmKeyA));
    }

    private static RtpHeaderExtension Ext(int id, string uri) => new() { Id = id, Uri = uri };

    private static RtpTransportParameters Parameters(TransportKit kit, params RtpHeaderExtension[] extensions) => new()
    {
        HeaderExtensions = extensions,
        Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus(), Mid = "0" }],
        Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Codecs.Opus()], Mid = "0", RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
    };

    [Theory]
    [MemberData(nameof(Profiles))]
    public async Task Resend_IsByteIdentical_WhenTheIdsAreUnchangedAcrossARenegotiation(string profile)
    {
        (RtpKeying left, RtpKeying right) = KeysFor(profile);
        await using TransportKit kit = TransportKit.Create(left, negotiate: false);
        kit.Transport.Apply(Parameters(kit, Ext(1, RtpHeader.AudioLevel), Ext(4, RtpHeader.Mid)));
        for (uint i = 0; i < 3; i++)
        {
            await kit.SendAsync(i * 960, level: new RtpAudioLevel((byte)(10 + i), voice: true));
        }

        IReadOnlyList<byte[]> original = await kit.Path.WaitForSentAsync(3);

        // A re-offer keeps every identifier the packets carry and adds an extension: the peer still reads them as written.
        kit.Transport.Apply(Parameters(kit, Ext(1, RtpHeader.AudioLevel), Ext(4, RtpHeader.Mid), Ext(2, RtpHeader.AbsoluteSendTime)));
        kit.Process(RetransmissionTests.NackFromPeer(right, Wire.Sequence(original[0]), Wire.Sequence(original[2])));
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(5);

        Assert.Equal(original[0], sent[3]);
        Assert.Equal(original[2], sent[4]);
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Statistics.RetransmittedPackets == 2);
        Assert.Equal(0, kit.Sender.Statistics.RetransmissionsSkipped);
    }

    [Theory]
    [MemberData(nameof(Profiles))]
    public async Task Resend_IsSkippedAndCounted_WhenAnIdTheOriginalCarriesMovedInARenegotiation(string profile)
    {
        (RtpKeying left, RtpKeying right) = KeysFor(profile);
        await using TransportKit kit = TransportKit.Create(left, negotiate: false);
        kit.Transport.Apply(Parameters(kit, Ext(1, RtpHeader.AudioLevel), Ext(4, RtpHeader.Mid)));
        await kit.SendAsync(0, level: new RtpAudioLevel(10, voice: true));
        await kit.SendAsync(960, level: new RtpAudioLevel(11, voice: true));
        IReadOnlyList<byte[]> original = await kit.Path.WaitForSentAsync(2);

        // Id 1 now names the mid: a resend with the old header would be read as a bogus MID.
        kit.Transport.Apply(Parameters(kit, Ext(9, RtpHeader.AudioLevel), Ext(1, RtpHeader.Mid)));
        kit.Process(RetransmissionTests.NackFromPeer(right, Wire.Sequence(original[0])));
        await SendPathTests.WaitUntilAsync(() => kit.Sender.Statistics.RetransmissionsSkipped == 1);
        await FakePath.SettleAsync();
        Assert.Equal(2, kit.Path.SentCount);
        Assert.Equal(0, kit.Sender.Statistics.RetransmittedPackets);

        // A packet sent after the renegotiation carries the new ids and is resent.
        await kit.SendAsync(1920, level: new RtpAudioLevel(12, voice: true));
        byte[] fresh = (await kit.Path.WaitForSentAsync(3))[2];
        kit.Time.Advance(TimeSpan.FromMilliseconds(200));
        kit.Process(RetransmissionTests.NackFromPeer(right, Wire.Sequence(fresh)));
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(4);
        Assert.Equal(fresh, sent[3]);
    }

    [Theory]
    [MemberData(nameof(Profiles))]
    public async Task Resend_RepeatsTheMidOfTheOriginal_WhenTheSectionsMidChangedMeanwhile(string profile)
    {
        (RtpKeying left, RtpKeying right) = KeysFor(profile);
        await using TransportKit kit = TransportKit.Create(left, negotiate: false);
        RtpTransportParameters WithMid(string mid) => new()
        {
            HeaderExtensions = [Ext(1, RtpHeader.AudioLevel), Ext(4, RtpHeader.Mid)],
            Senders = [new RtpSenderParameters { Sender = kit.Sender, Codec = Codecs.Opus(), Mid = mid }],
            Receivers = [new RtpReceiverParameters { Receiver = kit.Receiver, Codecs = [Codecs.Opus()], Mid = mid, RemoteSources = [new RtpRemoteSource(Wire.PeerSsrc)] }]
        };

        kit.Transport.Apply(WithMid("m1"));
        await kit.SendAsync(960, level: new RtpAudioLevel(5, true));
        byte[] original = (await kit.Path.WaitForSentAsync(1))[0];

        // The first packet carries the audio level and the mid in the one-byte form (the header is in the clear under SRTP).
        Assert.True(RtpWire.TryParse(original, out RtpWireView view));
        RtpReceivedExtensionsSnapshot read = RtpReceivedExtensionsSnapshot.Of(RtpHeaderExtensionReader.Read(kit.Transport.ExtensionMap, original, view));
        Assert.Equal(5, read.Level.Level);
        Assert.Equal(Wire.Ascii("m1"), read.Mid);

        kit.Transport.Apply(WithMid("another-mid"));
        kit.Process(RetransmissionTests.NackFromPeer(right, Wire.Sequence(original)));
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(2);

        Assert.Equal(original, sent[1]);
    }

    [Fact]
    public async Task Resend_OfAPacketNotYetSent_IsSkipped_AndTheOriginalGoesOutOnce()
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        var gate = new TaskCompletionSource();
        var path = new FakePath { SendGate = gate.Task };
        await using TransportKit kit = TransportKit.Create(left, path: path);

        await kit.SendAsync(0);                                                    // held inside the path
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Audio) == 0);
        await kit.SendAsync(960);                                                  // queued behind it: not protected yet
        await SendPathTests.WaitUntilAsync(() => kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Audio) == 1);
        ushort second = kit.Sender.LastSequenceNumberForTesting;

        kit.Process(RetransmissionTests.NackFromPeer(right, second));
        await SendPathTests.WaitUntilAsync(() => kit.Sender.Statistics.RetransmissionsSkipped == 1);
        Assert.Equal(0, kit.Transport.Pacer.QueuedPackets(RtpPacketPriority.Retransmission));

        gate.SetResult();
        IReadOnlyList<byte[]> sent = await kit.Path.WaitForSentAsync(2);
        await FakePath.SettleAsync();
        Assert.Equal(2, kit.Path.SentCount);
        Assert.Equal(second, Wire.Sequence(sent[1]));
        Assert.Equal(0, kit.Sender.Statistics.RetransmittedPackets);
    }

    [Fact]
    public void Store_KeepsWhatTheEgressLoopWrote_AndOnlyOnce()
    {
        using var store = new RtpRetransmissionStore(RtpRetransmissionOptions.AudioDefault, TimeSpan.TicksPerSecond);
        RtpHeaderExtensionMap map = RtpHeaderExtensionMap.Create([Ext(4, RtpHeader.Mid)], allowMixed: false);
        var transport = new RtpTransportValues { Mid = Wire.Ascii("0"), HasTransportSequence = true, TransportSequence = 4242 };
        byte[] packet = Wire.Rtp(Wire.LocalSsrc, 9, 960, payloadLength: 10);
        store.Store(9, 9, packet, default, now: 0);
        byte[] buffer = new byte[256];

        Assert.Equal(RetransmissionLookup.NotSent, store.TryTakeForResend(9, 1, buffer, 9, RtpHeaderExtensionMap.Empty, out _, out _, out _, out _));

        Assert.True(store.RecordTransmission(9, map, transport, 0));
        Assert.False(store.RecordTransmission(9, RtpHeaderExtensionMap.Empty, default, 0));      // the first record stands
        Assert.False(store.RecordTransmission(10, map, transport, 0));                           // nothing stored under 10

        Assert.Equal(RetransmissionLookup.Found, store.TryTakeForResend(9, 1, buffer, 9, map, out int length, out _, out RtpHeaderExtensionMap? kept, out RtpTransportValues values));
        Assert.Equal(packet.Length, length);
        Assert.Same(map, kept);
        Assert.Equal(RetransmissionLookup.MapChanged, store.TryTakeForResend(9, 2, buffer, 9, RtpHeaderExtensionMap.Create([Ext(5, RtpHeader.Mid)], false), out _, out _, out _, out _));
        Assert.True(values.HasTransportSequence);
        Assert.Equal(4242, values.TransportSequence);
        Assert.Equal(Wire.Ascii("0"), values.Mid);
    }

    [Fact]
    public void Store_AReusedSlot_StartsWithoutARecord_AndAClearedStoreForgetsIt()
    {
        using var store = new RtpRetransmissionStore(RtpRetransmissionOptions.AudioDefault, TimeSpan.TicksPerSecond);
        byte[] buffer = new byte[256];
        store.Store(1, 1, Wire.Rtp(Wire.LocalSsrc, 1, 1, payloadLength: 10), default, now: 0);
        Assert.True(store.RecordTransmission(1, RtpHeaderExtensionMap.Empty, default, 0));

        store.Store(513, 513, Wire.Rtp(Wire.LocalSsrc, 513, 1, payloadLength: 10), default, now: 0);       // 512 slots: the same slot
        Assert.False(store.RecordTransmission(1, RtpHeaderExtensionMap.Empty, default, 0));                      // the old packet is gone
        Assert.Equal(RetransmissionLookup.NotSent, store.TryTakeForResend(513, 1, buffer, 513, RtpHeaderExtensionMap.Empty, out _, out _, out _, out _));

        Assert.True(store.RecordTransmission(513, RtpHeaderExtensionMap.Empty, default, 0));
        store.Clear();
        Assert.False(store.RecordTransmission(513, RtpHeaderExtensionMap.Empty, default, 0));
        Assert.Equal(RetransmissionLookup.NotStored, store.TryTakeForResend(513, 1, buffer, 513, RtpHeaderExtensionMap.Empty, out _, out _, out _, out _));
    }
}

/// <summary>The store's lookup as the sender uses it, with the default round trip of 100 ms as the shortest time between two resends of a packet.</summary>
internal static class RetransmissionStoreExtensions
{
    public static RetransmissionLookup TryTakeForResend(
        this RtpRetransmissionStore store,
        ushort sequenceNumber,
        long now,
        Span<byte> destination,
        ulong latestExtendedSequenceNumber,
        RtpHeaderExtensionMap currentMap,
        out int length,
        out RtpExtensionValues values,
        out RtpHeaderExtensionMap? map,
        out RtpTransportValues transport)
    {
        values = default;
        map = null;
        transport = default;
        long minResend = TimeSpan.TicksPerSecond / 10;
        RetransmissionLookup lookup = store.Probe(sequenceNumber, now, store.ConfiguredMaxAgeTicks, minResend, 0, viaRtx: false, latestExtendedSequenceNumber, currentMap, out length, out _);
        if (lookup != RetransmissionLookup.Found)
        {
            length = 0;
            return lookup;
        }

        store.TakeForResend(sequenceNumber, now, destination, out length, out values, out map, out transport);
        return lookup;
    }
}

/// <summary>Short names for the extension URIs the tests use.</summary>
internal static class RtpHeader
{
    public const string AudioLevel = RtpHeaderExtension.AudioLevelUri;
    public const string Mid = RtpHeaderExtension.MidUri;
    public const string Rid = RtpHeaderExtension.RidUri;
    public const string AbsoluteSendTime = RtpHeaderExtension.AbsoluteSendTimeUri;
}
