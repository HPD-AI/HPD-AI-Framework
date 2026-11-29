#nullable enable

using HPD.Media.Diagnostics;
using HPD.Media.Transport;

namespace HPD.Media.Srtp.Tests.Vectors;

/// <summary>
/// External known-answer vectors. Self round trips cannot catch a mistake made the same way on
/// both sides; these compare against RFC 3711 Appendix B.2, RFC 7714 sections 16 and 17, and the
/// reference packets libsrtp (the SRTP stack inside Chrome) validates itself against in
/// test/srtp_driver.c (srtp_validate, srtp_validate_mki, srtp_validate_gcm).
/// </summary>
public sealed class SrtpKnownAnswerTests
{
    // libsrtp test_key: master key (16 bytes) then master salt (14 bytes); also RFC 3711 B.3.
    private static readonly byte[] LibsrtpMasterKey = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139");
    private static readonly byte[] LibsrtpMasterSalt = Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6");

    // libsrtp test_key_gcm: master key (16 bytes) then master salt (12 bytes).
    private static readonly byte[] LibsrtpGcmMasterKey = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
    private static readonly byte[] LibsrtpGcmMasterSalt = Convert.FromHexString("A0A1A2A3A4A5A6A7A8A9AAAB");

    private const uint LibsrtpSsrc = 0xCAFEBABE;

    private static readonly byte[] LibsrtpRtpPlaintext = Convert.FromHexString(
        "800F1234DECAFBADCAFEBABE" + "ABABABABABABABABABABABABABABABAB");

    private static readonly byte[] LibsrtpRtcpPlaintext = Convert.FromHexString(
        "81C8000BCAFEBABE" + "ABABABABABABABABABABABABABABABAB");

    [Fact]
    public void AesCmKeystream_MatchesRfc3711AppendixB2()
    {
        // With SSRC 0, sequence 0, and ROC 0 the counter is the shifted session salt, so an
        // all-zero payload encrypts to the raw keystream.
        var keys = new AesCmSha1SessionKeys(
            Convert.FromHexString("2B7E151628AED2A6ABF7158809CF4F3C"),
            new byte[20],
            Convert.FromHexString("F0F1F2F3F4F5F6F7F8F9FAFBFCFD"));
        using var protector = new AesCmSha1RtpPacketProtector(
            keys, PacketDirection.Outbound, ssrc: 0, authenticationTagBytes: 10, replayWindowSize: 64, mki: [], default, hasTelemetry: false);
        byte[] packet = new byte[12 + 48 + 10];
        packet[0] = 0x80;

        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(packet, 12 + 48, out int length));

        Assert.Equal(12 + 48 + 10, length);
        Assert.Equal(
            Convert.FromHexString(
                "E03EAD0935C95E80E166B16DD92B4EB4" +
                "D23513162B02D0F72A43A2FE4A5F97AB" +
                "41E95B3BB0A2E8DD477901E4FCA894C0"),
            packet.AsSpan(12, 48).ToArray());
    }

    [Fact]
    public void AesCm128HmacSha1_80_ProtectRtp_MatchesLibsrtp()
    {
        byte[] expected = Convert.FromHexString(
            "800F1234DECAFBADCAFEBABE" +
            "4E55DC4CE79978D88CA4D215949D2402" +
            "B78D6ACC99EA179B8DBB");

        byte[] actual = Protect(CreateFactory(SrtpProtectionProfile.Aes128CmHmacSha1_80), PacketProtectionPurpose.Rtp, LibsrtpRtpPlaintext);

        Assert.Equal(expected, actual);
        Assert.Equal(LibsrtpRtpPlaintext, Unprotect(CreateFactory(SrtpProtectionProfile.Aes128CmHmacSha1_80), PacketProtectionPurpose.Rtp, expected));
    }

    [Fact]
    public void AesCm128HmacSha1_80_UnprotectRtcp_MatchesLibsrtp()
    {
        byte[] srtcp = Convert.FromHexString(
            "81C8000BCAFEBABE" +
            "7128035BE487B9BDBEF89041F977A5A8" +
            "80000001" +
            "993E08CD54D6C1230798");

        Assert.Equal(LibsrtpRtcpPlaintext, Unprotect(CreateFactory(SrtpProtectionProfile.Aes128CmHmacSha1_80), PacketProtectionPurpose.Rtcp, srtcp));
    }

    [Fact]
    public void AesCm128HmacSha1_80_WithMki_ProtectRtpAndUnprotectRtcp_MatchLibsrtp()
    {
        byte[] mki = Convert.FromHexString("E1F97A0D");
        byte[] expectedRtp = Convert.FromHexString(
            "800F1234DECAFBADCAFEBABE" +
            "4E55DC4CE79978D88CA4D215949D2402" +
            "E1F97A0D" +
            "B78D6ACC99EA179B8DBB");
        byte[] srtcp = Convert.FromHexString(
            "81C8000BCAFEBABE" +
            "7128035BE487B9BDBEF89041F977A5A8" +
            "80000001" +
            "E1F97A0D" +
            "993E08CD54D6C1230798");

        Assert.Equal(expectedRtp, Protect(CreateFactory(SrtpProtectionProfile.Aes128CmHmacSha1_80, mki), PacketProtectionPurpose.Rtp, LibsrtpRtpPlaintext));
        Assert.Equal(LibsrtpRtcpPlaintext, Unprotect(CreateFactory(SrtpProtectionProfile.Aes128CmHmacSha1_80, mki), PacketProtectionPurpose.Rtcp, srtcp));
    }

    [Fact]
    public void AesCm128HmacSha1_32_ProtectRtp_UsesTheFirstFourTagBytes()
    {
        // The 32-bit tag is the HMAC-SHA1 output truncated to 4 bytes (RFC 3711 section 4.2), so it
        // is the prefix of libsrtp's 80-bit tag for the same packet.
        byte[] expected = Convert.FromHexString(
            "800F1234DECAFBADCAFEBABE" +
            "4E55DC4CE79978D88CA4D215949D2402" +
            "B78D6ACC");

        Assert.Equal(expected, Protect(CreateFactory(SrtpProtectionProfile.Aes128CmHmacSha1_32), PacketProtectionPurpose.Rtp, LibsrtpRtpPlaintext));
    }

    [Fact]
    public void AesCm128HmacSha1_32_UnprotectRtcp_UsesTheEightyBitTag()
    {
        // RFC 5764 section 4.1.2: SRTP_AES128_CM_HMAC_SHA1_32 shortens only the SRTP tag; the
        // SRTCP tag stays 80 bits. The packet is libsrtp's SHA1_80 SRTCP reference.
        byte[] srtcp = Convert.FromHexString(
            "81C8000BCAFEBABE" +
            "7128035BE487B9BDBEF89041F977A5A8" +
            "80000001" +
            "993E08CD54D6C1230798");

        Assert.Equal(LibsrtpRtcpPlaintext, Unprotect(CreateFactory(SrtpProtectionProfile.Aes128CmHmacSha1_32), PacketProtectionPurpose.Rtcp, srtcp));
    }

    [Fact]
    public void AeadAes128Gcm_ProtectRtp_MatchesLibsrtp()
    {
        byte[] expected = Convert.FromHexString(
            "800F1234DECAFBADCAFEBABE" +
            "C5002EDE04CFDD2EB91159E0880AA06E" +
            "D2976826F796B201DF3131A127E8A392");

        byte[] actual = Protect(CreateFactory(SrtpProtectionProfile.AeadAes128Gcm), PacketProtectionPurpose.Rtp, LibsrtpRtpPlaintext);

        Assert.Equal(expected, actual);
        Assert.Equal(LibsrtpRtpPlaintext, Unprotect(CreateFactory(SrtpProtectionProfile.AeadAes128Gcm), PacketProtectionPurpose.Rtp, expected));
    }

    [Fact]
    public void AeadAes128Gcm_UnprotectRtcp_MatchesLibsrtp()
    {
        byte[] srtcp = Convert.FromHexString(
            "81C8000BCAFEBABE" +
            "C98B8B5DF0392A55852B6C21AC8E7025" +
            "C52C6FBEA2B3B446EA31123BA88CE61E" +
            "80000001");

        Assert.Equal(LibsrtpRtcpPlaintext, Unprotect(CreateFactory(SrtpProtectionProfile.AeadAes128Gcm), PacketProtectionPurpose.Rtcp, srtcp));
    }

    [Fact]
    public void AeadAes128Gcm_ProtectAndUnprotectRtp_MatchRfc7714Section16_1()
    {
        // RFC 7714 uses the session key and salt directly, without key derivation.
        byte[] plain = Convert.FromHexString(
            "8040F17B8041F8D35501A0B2" +
            "47616C6C" + "69612065" + "7374206F" + "6D6E6973" + "20646976" +
            "69736120" + "696E2070" + "61727465" + "73207472" + "6573");
        byte[] expected = Convert.FromHexString(
            "8040F17B8041F8D35501A0B2" +
            "F24DE3A3FB34DE6CACBA861C9D7E4BCA" +
            "BE633BD50D294E6F42A5F47A51C7D19B" +
            "36DE3ADF8833" +
            "899D7F27BEB16A9152CF765EE4390CCE");
        AeadAesGcmSessionKeys keys = Rfc7714SessionKeys();
        using var outbound = new AeadAesGcmRtpPacketProtector(keys, PacketDirection.Outbound, 0x5501A0B2, 64, [], default, false);
        using var inbound = new AeadAesGcmRtpPacketProtector(keys, PacketDirection.Inbound, 0x5501A0B2, 64, [], default, false);

        byte[] packet = new byte[plain.Length + 16];
        plain.CopyTo(packet, 0);
        Assert.Equal(PacketProtectionStatus.Success, outbound.Protect(packet, plain.Length, out int protectedLength));
        Assert.Equal(expected, packet[..protectedLength]);

        Assert.Equal(PacketProtectionStatus.Success, inbound.Unprotect(packet, protectedLength, out int plainLength));
        Assert.Equal(plain, packet[..plainLength]);
    }

    [Fact]
    public void AeadAes128Gcm_UnprotectRtcp_MatchesRfc7714Section17_1()
    {
        byte[] srtcp = Convert.FromHexString(
            "81C8000D4D617273" +
            "63E94885DCDAB67CA727D7662F6B7E99" +
            "7FF5C0F76C06F32DC676A5F1730D6FDA" +
            "4CE09B4686303DED0BB9275B" +
            "C84AA45896CF4D2FC5ABF87245D9EADE" +
            "800005D4");
        byte[] expected = Convert.FromHexString(
            "81C8000D4D617273" +
            "4E545031" + "4E545032" + "52545020" + "0000042A" + "0000E930" + "4C756E61" +
            "DEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEF");
        using var inbound = new AeadAesGcmRtcpPacketProtector(Rfc7714SessionKeys(), PacketDirection.Inbound, 0x4D617273, 64, [], default, false);

        Assert.Equal(PacketProtectionStatus.Success, inbound.Unprotect(srtcp, srtcp.Length, out int plainLength));
        Assert.Equal(expected, srtcp[..plainLength]);
    }

    [Fact]
    public void AeadAes128Gcm_ProtectRtcp_MatchesRfc7714Section17_1()
    {
        // The associated data (header and SRTCP index) once shared scratch memory with the
        // plaintext copy, so protected SRTCP with a payload carried a tag no other peer accepted.
        byte[] packet = new byte[128];
        byte[] plaintext = Convert.FromHexString(
            "81C8000D4D617273" +
            "4E545031" + "4E545032" + "52545020" + "0000042A" + "0000E930" + "4C756E61" +
            "DEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEF");
        plaintext.CopyTo(packet, 0);
        byte[] expected = Convert.FromHexString(
            "81C8000D4D617273" +
            "63E94885DCDAB67CA727D7662F6B7E99" +
            "7FF5C0F76C06F32DC676A5F1730D6FDA" +
            "4CE09B4686303DED0BB9275B" +
            "C84AA45896CF4D2FC5ABF87245D9EADE" +
            "800005D4");
        using var outbound = new AeadAesGcmRtcpPacketProtector(
            Rfc7714SessionKeys(), PacketDirection.Outbound, 0x4D617273, 64, [], default, false, initialOutboundIndex: 0x5D4);

        Assert.Equal(PacketProtectionStatus.Success, outbound.Protect(packet, plaintext.Length, out int protectedLength));
        Assert.Equal(expected, packet[..protectedLength]);
    }

    private static AeadAesGcmSessionKeys Rfc7714SessionKeys()
    {
        return new AeadAesGcmSessionKeys(
            Convert.FromHexString("000102030405060708090A0B0C0D0E0F"),
            Convert.FromHexString("517569642070726F2071756F"));
    }

    private static IPacketProtectorFactory CreateFactory(SrtpProtectionProfile profile, byte[]? mki = null)
    {
        bool gcm = profile == SrtpProtectionProfile.AeadAes128Gcm;
        byte[] key = gcm ? LibsrtpGcmMasterKey : LibsrtpMasterKey;
        byte[] salt = gcm ? LibsrtpGcmMasterSalt : LibsrtpMasterSalt;
        return new SrtpPacketProtectorFactoryBuilder().Create(
            new SrtpProtectionMaterial
            {
                Profile = profile,
                OutboundMasterKey = key,
                OutboundMasterSalt = salt,
                InboundMasterKey = key,
                InboundMasterSalt = salt,
                OutboundMki = mki,
                InboundMki = mki
            },
            new SrtpPacketProtectionOptions { AllowMki = mki is not null });
    }

    private static byte[] Protect(IPacketProtectorFactory factory, PacketProtectionPurpose purpose, byte[] plain)
    {
        IPacketProtector protector = factory.Create(purpose, PacketDirection.Outbound, LibsrtpSsrc);
        byte[] packet = new byte[plain.Length + protector.MaximumExpansionBytes];
        plain.CopyTo(packet, 0);
        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(packet, plain.Length, out int length));
        return packet[..length];
    }

    private static byte[] Unprotect(IPacketProtectorFactory factory, PacketProtectionPurpose purpose, byte[] protectedPacket)
    {
        IPacketProtector protector = factory.Create(purpose, PacketDirection.Inbound, LibsrtpSsrc);
        byte[] packet = protectedPacket.ToArray();
        Assert.Equal(PacketProtectionStatus.Success, protector.Unprotect(packet, packet.Length, out int length));
        return packet[..length];
    }
}
