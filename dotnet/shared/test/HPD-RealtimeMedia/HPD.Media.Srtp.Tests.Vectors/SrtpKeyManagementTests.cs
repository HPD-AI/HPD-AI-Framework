#nullable enable

using HPD.Media.Transport;

namespace HPD.Media.Srtp.Tests.Vectors;

/// <summary>
/// Per-direction master key identifiers (SDES gives each side its own, RFC 4568 section 6.1) and
/// master key lifetimes (RFC 3711 section 9.2) across every profile.
/// </summary>
public sealed class SrtpKeyManagementTests
{
    private const uint Ssrc = 0x1234ABCD;

    public static TheoryData<SrtpProtectionProfile> AllProfiles => new()
    {
        SrtpProtectionProfile.Aes128CmHmacSha1_80,
        SrtpProtectionProfile.Aes128CmHmacSha1_32,
        SrtpProtectionProfile.Aes192CmHmacSha1_80,
        SrtpProtectionProfile.Aes192CmHmacSha1_32,
        SrtpProtectionProfile.Aes256CmHmacSha1_80,
        SrtpProtectionProfile.Aes256CmHmacSha1_32,
        SrtpProtectionProfile.AeadAes128Gcm,
        SrtpProtectionProfile.AeadAes256Gcm
    };

    [Theory]
    [MemberData(nameof(AllProfiles))]
    public void PerDirectionMki_EachSideWritesItsOwnAndAcceptsThePeers(SrtpProtectionProfile profile)
    {
        byte[] aliceMki = [0x00, 0x00, 0x00, 0x01];
        byte[] bobMki = [0x07, 0x2A];
        (IPacketProtectorFactory alice, IPacketProtectorFactory bob) = CreatePair(profile, aliceMki, bobMki);

        // Alice -> Bob over RTP carries Alice's MKI right after the encrypted payload.
        byte[] rtp = RtpPacket(out byte[] rtpPlain);
        IPacketProtector aliceRtpOut = alice.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc);
        Assert.Equal(PacketProtectionStatus.Success, aliceRtpOut.Protect(rtp, rtpPlain.Length, out int protectedLength));
        int mkiOffset = IsAead(profile) ? rtpPlain.Length + 16 : rtpPlain.Length;
        Assert.Equal(aliceMki, rtp[mkiOffset..(mkiOffset + aliceMki.Length)]);
        Assert.Equal(rtpPlain.Length + aliceRtpOut.MaximumExpansionBytes, protectedLength);
        IPacketProtector bobRtpIn = bob.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc);
        Assert.Equal(aliceRtpOut.MaximumExpansionBytes, bobRtpIn.MaximumExpansionBytes);
        Assert.Equal(PacketProtectionStatus.Success, bobRtpIn.Unprotect(rtp, protectedLength, out int clearLength));
        Assert.Equal(rtpPlain, rtp[..clearLength]);

        // Bob -> Alice over RTCP carries Bob's shorter MKI after the E||index word (and tag for GCM).
        byte[] rtcp = RtcpPacket(out byte[] rtcpPlain);
        IPacketProtector bobRtcpOut = bob.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, Ssrc);
        Assert.Equal(PacketProtectionStatus.Success, bobRtcpOut.Protect(rtcp, rtcpPlain.Length, out int rtcpProtected));
        int rtcpMkiOffset = IsAead(profile) ? rtcpPlain.Length + 16 + 4 : rtcpPlain.Length + 4;
        Assert.Equal(bobMki, rtcp[rtcpMkiOffset..(rtcpMkiOffset + bobMki.Length)]);
        IPacketProtector aliceRtcpIn = alice.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Inbound, Ssrc);
        Assert.Equal(PacketProtectionStatus.Success, aliceRtcpIn.Unprotect(rtcp, rtcpProtected, out int rtcpClear));
        Assert.Equal(rtcpPlain, rtcp[..rtcpClear]);
    }

    [Theory]
    [MemberData(nameof(AllProfiles))]
    public void InboundMki_ThatDiffersFromTheExpectedOne_IsRejected(SrtpProtectionProfile profile)
    {
        (IPacketProtectorFactory alice, _) = CreatePair(profile, aliceMki: [0x00, 0x01], bobMki: []);
        (_, IPacketProtectorFactory expectsOtherMki) = CreatePair(profile, aliceMki: [0x00, 0x02], bobMki: []);

        byte[] rtp = RtpPacket(out byte[] plain);
        Assert.Equal(PacketProtectionStatus.Success, alice.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc).Protect(rtp, plain.Length, out int length));
        Assert.Equal(
            PacketProtectionStatus.AuthenticationFailed,
            expectsOtherMki.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc).Unprotect(rtp, length, out _));

        byte[] rtcp = RtcpPacket(out byte[] rtcpPlain);
        Assert.Equal(PacketProtectionStatus.Success, alice.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, Ssrc).Protect(rtcp, rtcpPlain.Length, out int rtcpLength));
        Assert.Equal(
            PacketProtectionStatus.AuthenticationFailed,
            expectsOtherMki.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Inbound, Ssrc).Unprotect(rtcp, rtcpLength, out _));
    }

    [Fact]
    public void OutboundOnlyMki_WritesItAndExpectsNoneInbound()
    {
        // One side signals an MKI, the other does not: each direction has its own expansion.
        (IPacketProtectorFactory alice, IPacketProtectorFactory bob) = CreatePair(SrtpProtectionProfile.Aes128CmHmacSha1_80, aliceMki: [0xEE, 0xFF, 0x00], bobMki: []);

        Assert.Equal(13, alice.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc).MaximumExpansionBytes);
        Assert.Equal(10, alice.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc).MaximumExpansionBytes);
        Assert.Equal(10, bob.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc).MaximumExpansionBytes);
        Assert.Equal(13, bob.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc).MaximumExpansionBytes);

        byte[] rtp = RtpPacket(out byte[] plain);
        Assert.Equal(PacketProtectionStatus.Success, bob.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc).Protect(rtp, plain.Length, out int length));
        Assert.Equal(plain.Length + 10, length);
        Assert.Equal(PacketProtectionStatus.Success, alice.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc).Unprotect(rtp, length, out int clear));
        Assert.Equal(plain, rtp[..clear]);
    }

    [Fact]
    public void Mki_IsUnsupportedWithoutAllowMkiOrLongerThan128Bytes()
    {
        SrtpProtectionMaterial inboundOnly = Material(SrtpProtectionProfile.Aes128CmHmacSha1_80) with { InboundMki = new byte[] { 1 } };
        Assert.False(SrtpPacketProtectorFactoryBuilder.IsSupported(inboundOnly, new SrtpPacketProtectionOptions()));
        Assert.True(SrtpPacketProtectorFactoryBuilder.IsSupported(inboundOnly, new SrtpPacketProtectionOptions { AllowMki = true }));

        SrtpProtectionMaterial longest = Material(SrtpProtectionProfile.Aes128CmHmacSha1_80) with { OutboundMki = new byte[128] };
        Assert.True(SrtpPacketProtectorFactoryBuilder.IsSupported(longest, new SrtpPacketProtectionOptions { AllowMki = true }));
        SrtpProtectionMaterial tooLong = Material(SrtpProtectionProfile.Aes128CmHmacSha1_80) with { OutboundMki = new byte[129] };
        Assert.False(SrtpPacketProtectorFactoryBuilder.IsSupported(tooLong, new SrtpPacketProtectionOptions { AllowMki = true }));
    }

    [Theory]
    [MemberData(nameof(AllProfiles))]
    public void OutboundLifetime_CountsPacketsOfEverySsrcAndThenReportsKeyExpired(SrtpProtectionProfile profile)
    {
        IPacketProtectorFactory factory = new SrtpPacketProtectorFactoryBuilder().Create(
            Material(profile) with { OutboundKeyLifetime = 3 },
            new SrtpPacketProtectionOptions());
        IPacketProtector first = factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc);
        IPacketProtector second = factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc + 1);

        Assert.Equal(PacketProtectionStatus.Success, ProtectRtp(first, Ssrc, 1));
        Assert.Equal(PacketProtectionStatus.Success, ProtectRtp(second, Ssrc + 1, 1));
        Assert.Equal(PacketProtectionStatus.Success, ProtectRtp(first, Ssrc, 2));

        // The lifetime counts per master key, not per SSRC (RFC 3711 section 9.2).
        byte[] packet = RtpPacket(out byte[] plain, sequenceNumber: 3, ssrc: Ssrc + 1);
        byte[] before = packet.ToArray();
        Assert.Equal(PacketProtectionStatus.KeyExpired, second.Protect(packet, plain.Length, out int length));
        Assert.Equal(0, length);
        Assert.Equal(before, packet);
        Assert.Equal(PacketProtectionStatus.KeyExpired, ProtectRtp(first, Ssrc, 3));

        // An expired key is expired for SRTCP as well ("whichever comes first").
        byte[] rtcp = RtcpPacket(out byte[] rtcpPlain);
        Assert.Equal(
            PacketProtectionStatus.KeyExpired,
            factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, Ssrc).Protect(rtcp, rtcpPlain.Length, out _));

        // The inbound key has its own (absent, so maximal) lifetime.
        Assert.Equal(PacketProtectionStatus.Success, ProtectRtp(
            new SrtpPacketProtectorFactoryBuilder().Create(Material(profile), new SrtpPacketProtectionOptions())
                .Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc), Ssrc, 9));
    }

    [Theory]
    [MemberData(nameof(AllProfiles))]
    public void SrtcpLifetime_ExpiresTheKeyForSrtpToo(SrtpProtectionProfile profile)
    {
        IPacketProtectorFactory factory = new SrtpPacketProtectorFactoryBuilder().Create(
            Material(profile) with { OutboundKeyLifetime = 2 },
            new SrtpPacketProtectionOptions());
        IPacketProtector rtcp = factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, Ssrc);
        for (int i = 0; i < 2; i++)
        {
            byte[] packet = RtcpPacket(out byte[] plain);
            Assert.Equal(PacketProtectionStatus.Success, rtcp.Protect(packet, plain.Length, out _));
        }

        byte[] third = RtcpPacket(out byte[] thirdPlain);
        Assert.Equal(PacketProtectionStatus.KeyExpired, rtcp.Protect(third, thirdPlain.Length, out _));
        Assert.Equal(PacketProtectionStatus.KeyExpired, ProtectRtp(factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc), Ssrc, 1));
    }

    [Theory]
    [MemberData(nameof(AllProfiles))]
    public void InboundLifetime_CountsOnlyAuthenticatedPackets(SrtpProtectionProfile profile)
    {
        IPacketProtectorFactory sender = new SrtpPacketProtectorFactoryBuilder().Create(Material(profile), new SrtpPacketProtectionOptions());
        IPacketProtectorFactory receiver = new SrtpPacketProtectorFactoryBuilder().Create(
            Material(profile) with { InboundKeyLifetime = 2 },
            new SrtpPacketProtectionOptions());
        IPacketProtector outbound = sender.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc);
        IPacketProtector inbound = receiver.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc);
        var protectedPackets = new List<byte[]>();
        for (ushort sequence = 1; sequence <= 4; sequence++)
        {
            byte[] packet = RtpPacket(out byte[] plain, sequence);
            Assert.Equal(PacketProtectionStatus.Success, outbound.Protect(packet, plain.Length, out int length));
            protectedPackets.Add(packet[..length]);
        }

        // Forged packets fail authentication and do not use up the key.
        for (int i = 0; i < 5; i++)
        {
            byte[] forged = protectedPackets[0].ToArray();
            forged[14] ^= 0x01;
            Assert.Equal(PacketProtectionStatus.AuthenticationFailed, inbound.Unprotect(forged, forged.Length, out _));
        }

        Assert.Equal(PacketProtectionStatus.Success, inbound.Unprotect(protectedPackets[0].ToArray(), protectedPackets[0].Length, out _));
        Assert.Equal(PacketProtectionStatus.Success, inbound.Unprotect(protectedPackets[1].ToArray(), protectedPackets[1].Length, out _));
        Assert.Equal(PacketProtectionStatus.KeyExpired, inbound.Unprotect(protectedPackets[2].ToArray(), protectedPackets[2].Length, out int expiredLength));
        Assert.Equal(0, expiredLength);
    }

    [Fact]
    public void ZeroLifetime_IsUnsupported()
    {
        Assert.False(SrtpPacketProtectorFactoryBuilder.IsSupported(
            Material(SrtpProtectionProfile.Aes128CmHmacSha1_80) with { OutboundKeyLifetime = 0 }, new SrtpPacketProtectionOptions()));
        Assert.False(SrtpPacketProtectorFactoryBuilder.IsSupported(
            Material(SrtpProtectionProfile.AeadAes256Gcm) with { InboundKeyLifetime = 0 }, new SrtpPacketProtectionOptions()));
        Assert.True(SrtpPacketProtectorFactoryBuilder.IsSupported(
            Material(SrtpProtectionProfile.AeadAes256Gcm) with { InboundKeyLifetime = ulong.MaxValue }, new SrtpPacketProtectionOptions()));
    }

    [Fact]
    public void KeyUsage_CapsTheLifetimeAtTheRfc3711Maxima()
    {
        // 2^48 SRTP packets and 2^31 SRTCP packets, whichever comes first (RFC 3711 section 9.2).
        var usage = new SrtpKeyUsage(1UL << 40);
        Assert.False(usage.IsExpired);
        Assert.Equal(1L << 48, SrtpKeyUsage.MaximumSrtpPackets);
        Assert.Equal(1L << 31, SrtpKeyUsage.MaximumSrtcpPackets);

        var one = new SrtpKeyUsage(1);
        Assert.True(one.TryReserve(isRtcp: true));
        Assert.True(one.IsExpired);
        Assert.False(one.TryReserve(isRtcp: false));
        one.Release(isRtcp: true);
        Assert.False(one.IsExpired);
        Assert.True(one.TryReserve(isRtcp: false));
        Assert.False(one.TryReserve(isRtcp: true));
    }

    private static PacketProtectionStatus ProtectRtp(IPacketProtector protector, uint ssrc, ushort sequenceNumber)
    {
        byte[] packet = RtpPacket(out byte[] plain, sequenceNumber, ssrc);
        return protector.Protect(packet, plain.Length, out _);
    }

    private static (IPacketProtectorFactory Alice, IPacketProtectorFactory Bob) CreatePair(SrtpProtectionProfile profile, byte[] aliceMki, byte[] bobMki)
    {
        SrtpPacketProtectorFactoryBuilder.TryGetMasterLengths(profile, out int keyLength, out int saltLength);
        byte[] aliceKey = Fill(keyLength, 0x10);
        byte[] aliceSalt = Fill(saltLength, 0x40);
        byte[] bobKey = Fill(keyLength, 0x90);
        byte[] bobSalt = Fill(saltLength, 0xC0);
        var options = new SrtpPacketProtectionOptions { AllowMki = true };
        var builder = new SrtpPacketProtectorFactoryBuilder();
        IPacketProtectorFactory alice = builder.Create(
            new SrtpProtectionMaterial
            {
                Profile = profile,
                OutboundMasterKey = aliceKey,
                OutboundMasterSalt = aliceSalt,
                OutboundMki = aliceMki,
                InboundMasterKey = bobKey,
                InboundMasterSalt = bobSalt,
                InboundMki = bobMki
            },
            options);
        IPacketProtectorFactory bob = builder.Create(
            new SrtpProtectionMaterial
            {
                Profile = profile,
                OutboundMasterKey = bobKey,
                OutboundMasterSalt = bobSalt,
                OutboundMki = bobMki,
                InboundMasterKey = aliceKey,
                InboundMasterSalt = aliceSalt,
                InboundMki = aliceMki
            },
            options);
        return (alice, bob);
    }

    private static SrtpProtectionMaterial Material(SrtpProtectionProfile profile)
    {
        SrtpPacketProtectorFactoryBuilder.TryGetMasterLengths(profile, out int keyLength, out int saltLength);
        byte[] key = Fill(keyLength, 0x21);
        byte[] salt = Fill(saltLength, 0x63);
        return new SrtpProtectionMaterial
        {
            Profile = profile,
            OutboundMasterKey = key,
            OutboundMasterSalt = salt,
            InboundMasterKey = key,
            InboundMasterSalt = salt
        };
    }

    private static bool IsAead(SrtpProtectionProfile profile) =>
        profile is SrtpProtectionProfile.AeadAes128Gcm or SrtpProtectionProfile.AeadAes256Gcm;

    private static byte[] RtpPacket(out byte[] plain, ushort sequenceNumber = 1, uint ssrc = Ssrc)
    {
        byte[] packet = new byte[256];
        packet[0] = 0x80;
        packet[1] = 0x00;
        packet[2] = (byte)(sequenceNumber >> 8);
        packet[3] = (byte)sequenceNumber;
        packet[7] = 0xA0;
        packet[8] = (byte)(ssrc >> 24);
        packet[9] = (byte)(ssrc >> 16);
        packet[10] = (byte)(ssrc >> 8);
        packet[11] = (byte)ssrc;
        for (int i = 12; i < 52; i++)
        {
            packet[i] = (byte)(i * 11);
        }

        plain = packet[..52];
        return packet;
    }

    private static byte[] RtcpPacket(out byte[] plain)
    {
        byte[] packet = new byte[128];
        packet[0] = 0x80;
        packet[1] = 0xC9;
        packet[3] = 0x01;
        packet[4] = 0x12;
        packet[5] = 0x34;
        packet[6] = 0xAB;
        packet[7] = 0xCD;
        plain = packet[..8];
        return packet;
    }

    private static byte[] Fill(int length, byte seed)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)(seed + i);
        }

        return bytes;
    }
}
