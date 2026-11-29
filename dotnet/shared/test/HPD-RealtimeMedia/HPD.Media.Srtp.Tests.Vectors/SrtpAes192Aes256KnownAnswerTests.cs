#nullable enable

using HPD.Media.Diagnostics;
using HPD.Media.Transport;

namespace HPD.Media.Srtp.Tests.Vectors;

/// <summary>
/// Known answers for the AES-192 and AES-256 profiles: RFC 6188 section 7 (AES-256-CM and
/// AES-192-CM keystreams, AES_256_CM_PRF and AES_192_CM_PRF key derivation) and RFC 7714 sections
/// 16.2 and 17.2 (AEAD_AES_256_GCM SRTP and SRTCP). The keystream vectors also appear in libsrtp's
/// cipher self-test (pjproject third_party/srtp/crypto/cipher/cipher_test_cases.c,
/// srtp_aes_icm_192_test_case_0 and srtp_aes_icm_256_test_case_0) and in libre (re/test/srtp.c,
/// test_srtp_aescm256 and test_srtp_keys256).
/// </summary>
public sealed class SrtpAes192Aes256KnownAnswerTests
{
    // RFC 6188 sections 7.1 and 7.3: the session salt "already shifted", so with SSRC 0, ROC 0 and
    // sequence 0 the counter blocks are F0F1...FCFD0000 onward and a zero payload is the keystream.
    private static readonly byte[] KeystreamSessionSalt = Convert.FromHexString("F0F1F2F3F4F5F6F7F8F9FAFBFCFD");

    [Fact]
    public void Aes256CmPrf_DerivesTheRfc6188Section7_2SessionKeys()
    {
        byte[] masterKey = Convert.FromHexString("f0f04914b513f2763a1b1fa130f10e2998f6f6e43e4309d1e622a0e332b9f1b6");
        byte[] masterSalt = Convert.FromHexString("3b04803de51ee7c96423ab5b78d2");

        Assert.Equal(
            Convert.FromHexString("5ba1064e30ec51613cad926c5a28ef731ec7fb397f70a960653caf06554cd8c4"),
            AesCmSha1KeyDerivation.Derive(masterKey, masterSalt, 0x00, 32));
        Assert.Equal(
            Convert.FromHexString("fa31791685ca444a9e07c6c64e93"),
            AesCmSha1KeyDerivation.Derive(masterKey, masterSalt, 0x02, 14));
        Assert.Equal(
            Convert.FromHexString("fd9c32d39ed5fbb5a9dc96b30818454d1313dc05"),
            AesCmSha1KeyDerivation.Derive(masterKey, masterSalt, 0x01, 20));

        // RFC 6188 section 6: the session encryption key is as long as the master key, the
        // authentication key 160 bits, and the salt 112 bits.
        AesCmSha1SessionKeys keys = AesCmSha1KeyDerivation.DeriveRtp(masterKey, masterSalt);
        Assert.Equal(Convert.FromHexString("5ba1064e30ec51613cad926c5a28ef731ec7fb397f70a960653caf06554cd8c4"), keys.EncryptionKey);
        Assert.Equal(Convert.FromHexString("fd9c32d39ed5fbb5a9dc96b30818454d1313dc05"), keys.AuthenticationKey);
        Assert.Equal(Convert.FromHexString("fa31791685ca444a9e07c6c64e93"), keys.Salt);
    }

    [Fact]
    public void Aes192CmPrf_DerivesTheRfc6188Section7_4SessionKeys()
    {
        byte[] masterKey = Convert.FromHexString("73edc66c4fa15776fb57f9505c17136550ffda71f3e8e5f1");
        byte[] masterSalt = Convert.FromHexString("c8522f3acd4ce86d5add78edbb11");

        AesCmSha1SessionKeys keys = AesCmSha1KeyDerivation.DeriveRtp(masterKey, masterSalt);

        Assert.Equal(Convert.FromHexString("31874736a8f1143870c26e4857d8a5b2c4a354407faadabb"), keys.EncryptionKey);
        Assert.Equal(Convert.FromHexString("2372b82d639b6d8503a47adc0a6c"), keys.Salt);
        Assert.Equal(Convert.FromHexString("355b10973cd95b9eacf4061c7e1a7151e7cfbfcb"), keys.AuthenticationKey);
    }

    [Fact]
    public void Aes256Cm_KeystreamMatchesRfc6188Section7_1()
    {
        AssertKeystream(
            sessionKey: "57f82fe3613fd170a85ec93c40b1f0922ec4cb0dc025b58272147cc438944a98",
            first: "92bdd28a93c3f52511c677d08b5515a4" + "9da71b2378a854f67050756ded165bac" + "63c4868b7096d88421b563b8c94c9a31",
            last: "cea518c90fd91ced9cbb18c078a54711" + "3dbc4814f4da5f00a08772b63c6a046d" + "6eb246913062a16891433e97dd01a57f");
    }

    [Fact]
    public void Aes192Cm_KeystreamMatchesRfc6188Section7_3()
    {
        AssertKeystream(
            sessionKey: "eab234764e517b2d3d160d587d8c86219740f65f99b6bcf7",
            first: "35096cba4610028dc1b57503804ce37c" + "5de986291dcce161d5165ec4568f5c9a" + "474a40c77894bc17180202272a4c264d",
            last: "d108d1a31a00bad6367ec23eb044b415" + "c8f57129fdeb970b59f917b257662d4c" + "a5dab625811034e8cebdfeb6dc158dd3");
    }

    [Theory]
    [InlineData("57f82fe3613fd170a85ec93c40b1f0922ec4cb0dc025b58272147cc438944a98", "92bdd28a93c3f52511c677d08b5515a49da71b2378a854f67050756ded165bac63c4868b7096d88421b563b8c94c9a31")]
    [InlineData("eab234764e517b2d3d160d587d8c86219740f65f99b6bcf7", "35096cba4610028dc1b57503804ce37c5de986291dcce161d5165ec4568f5c9a474a40c77894bc17180202272a4c264d")]
    public void ProtectRtp_WithTheRfc6188SessionKey_EncryptsAZeroPayloadToTheKeystream(string sessionKey, string keystream)
    {
        var keys = new AesCmSha1SessionKeys(Convert.FromHexString(sessionKey), new byte[20], KeystreamSessionSalt);
        using var protector = new AesCmSha1RtpPacketProtector(
            keys, PacketDirection.Outbound, ssrc: 0, authenticationTagBytes: 10, replayWindowSize: 64, mki: [], default, hasTelemetry: false);
        byte[] packet = new byte[12 + 48 + 10];
        packet[0] = 0x80;

        Assert.Equal(PacketProtectionStatus.Success, protector.Protect(packet, 12 + 48, out int length));

        Assert.Equal(12 + 48 + 10, length);
        Assert.Equal(Convert.FromHexString(keystream), packet.AsSpan(12, 48).ToArray());
    }

    [Fact]
    public void AeadAes256Gcm_ProtectAndUnprotectRtp_MatchRfc7714Section16_2()
    {
        // RFC 7714 section 16.2.1 (encryption) and 16.2.2 (decryption) use the session key and
        // salt directly, without key derivation.
        byte[] plain = Convert.FromHexString(
            "8040F17B8041F8D35501A0B2" +
            "47616C6C" + "69612065" + "7374206F" + "6D6E6973" + "20646976" +
            "69736120" + "696E2070" + "61727465" + "73207472" + "6573");
        byte[] expected = Convert.FromHexString(
            "8040F17B8041F8D35501A0B2" +
            "32B1DE78A822FE12EF9F78FA332E33AA" +
            "B18012389A58E2F3B50B2A0276FFAE0F" +
            "1BA63799B87B" +
            "7AA3DB36DFFFD6B0F9BB7878D7A76C13");
        AeadAesGcmSessionKeys keys = Rfc7714Aes256SessionKeys();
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
    public void AeadAes256Gcm_UnprotectRtcp_MatchesRfc7714Section17_2()
    {
        byte[] srtcp = Convert.FromHexString(
            "81C8000D4D617273" +
            "D50AE4D1F5CE5D304BA297E47D470C28" +
            "2C3ECE5DBFFE0A50A2EAA5C1110555BE" +
            "8415F658C61DE0476F1B6FAD" +
            "1D1EB30C4446839F57FF6F6CB26AC3BE" +
            "800005D4");
        using var inbound = new AeadAesGcmRtcpPacketProtector(Rfc7714Aes256SessionKeys(), PacketDirection.Inbound, 0x4D617273, 64, [], default, false);

        Assert.Equal(PacketProtectionStatus.Success, inbound.Unprotect(srtcp, srtcp.Length, out int plainLength));
        Assert.Equal(Rfc7714RtcpPlaintext(), srtcp[..plainLength]);
    }

    [Fact]
    public void AeadAes256Gcm_ProtectRtcp_MatchesRfc7714Section17_2()
    {
        byte[] plaintext = Rfc7714RtcpPlaintext();
        byte[] packet = new byte[128];
        plaintext.CopyTo(packet, 0);
        byte[] expected = Convert.FromHexString(
            "81C8000D4D617273" +
            "D50AE4D1F5CE5D304BA297E47D470C28" +
            "2C3ECE5DBFFE0A50A2EAA5C1110555BE" +
            "8415F658C61DE0476F1B6FAD" +
            "1D1EB30C4446839F57FF6F6CB26AC3BE" +
            "800005D4");
        using var outbound = new AeadAesGcmRtcpPacketProtector(
            Rfc7714Aes256SessionKeys(), PacketDirection.Outbound, 0x4D617273, 64, [], default, false, initialOutboundIndex: 0x5D4);

        Assert.Equal(PacketProtectionStatus.Success, outbound.Protect(packet, plaintext.Length, out int protectedLength));
        Assert.Equal(expected, packet[..protectedLength]);
    }

    [Theory]
    [InlineData(SrtpProtectionProfile.Aes192CmHmacSha1_80, 24, 14, 10)]
    [InlineData(SrtpProtectionProfile.Aes192CmHmacSha1_32, 24, 14, 4)]
    [InlineData(SrtpProtectionProfile.Aes256CmHmacSha1_80, 32, 14, 10)]
    [InlineData(SrtpProtectionProfile.Aes256CmHmacSha1_32, 32, 14, 4)]
    [InlineData(SrtpProtectionProfile.AeadAes256Gcm, 32, 12, 16)]
    public void NewProfiles_RoundTripRtpAndRtcpWithTheirTagLengths(SrtpProtectionProfile profile, int keyLength, int saltLength, int srtpTagBytes)
    {
        Assert.True(SrtpPacketProtectorFactoryBuilder.TryGetMasterLengths(profile, out int expectedKey, out int expectedSalt));
        Assert.Equal(keyLength, expectedKey);
        Assert.Equal(saltLength, expectedSalt);
        byte[] key = Pattern(keyLength, 0x11);
        byte[] salt = Pattern(saltLength, 0x77);
        var material = new SrtpProtectionMaterial
        {
            Profile = profile,
            OutboundMasterKey = key,
            OutboundMasterSalt = salt,
            InboundMasterKey = key,
            InboundMasterSalt = salt
        };
        Assert.True(SrtpPacketProtectorFactoryBuilder.IsSupported(material, new SrtpPacketProtectionOptions()));
        IPacketProtectorFactory factory = new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
        const uint Ssrc = 0x0BADCAFE;

        IPacketProtector rtpOut = factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc);
        IPacketProtector rtpIn = factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc);
        Assert.Equal(srtpTagBytes, rtpOut.MaximumExpansionBytes);
        byte[] rtp = new byte[200];
        rtp[0] = 0x80;
        rtp[1] = 0x00;
        rtp[3] = 0x05;
        rtp[8] = 0x0B;
        rtp[9] = 0xAD;
        rtp[10] = 0xCA;
        rtp[11] = 0xFE;
        for (int i = 12; i < 172; i++)
        {
            rtp[i] = (byte)(i * 3);
        }

        byte[] rtpPlain = rtp[..172];
        Assert.Equal(PacketProtectionStatus.Success, rtpOut.Protect(rtp, 172, out int rtpProtected));
        Assert.Equal(172 + srtpTagBytes, rtpProtected);
        Assert.NotEqual(rtpPlain[12..], rtp[12..172]);
        Assert.Equal(PacketProtectionStatus.Success, rtpIn.Unprotect(rtp, rtpProtected, out int rtpClear));
        Assert.Equal(rtpPlain, rtp[..rtpClear]);

        // RFC 6188 section 6 and RFC 5764 section 4.1.2: SRTCP keeps the 80-bit tag for _32.
        int srtcpTagBytes = profile == SrtpProtectionProfile.AeadAes256Gcm ? 16 : 10;
        IPacketProtector rtcpOut = factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, Ssrc);
        IPacketProtector rtcpIn = factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Inbound, Ssrc);
        Assert.Equal(4 + srtcpTagBytes, rtcpOut.MaximumExpansionBytes);
        byte[] rtcp = new byte[100];
        rtcp[0] = 0x80;
        rtcp[1] = 0xC9;
        rtcp[3] = 0x07;
        rtcp[4] = 0x0B;
        rtcp[5] = 0xAD;
        rtcp[6] = 0xCA;
        rtcp[7] = 0xFE;
        for (int i = 8; i < 32; i++)
        {
            rtcp[i] = (byte)(i * 5);
        }

        byte[] rtcpPlain = rtcp[..32];
        Assert.Equal(PacketProtectionStatus.Success, rtcpOut.Protect(rtcp, 32, out int rtcpProtected));
        Assert.Equal(32 + 4 + srtcpTagBytes, rtcpProtected);
        Assert.Equal(PacketProtectionStatus.Success, rtcpIn.Unprotect(rtcp, rtcpProtected, out int rtcpClear));
        Assert.Equal(rtcpPlain, rtcp[..rtcpClear]);
    }

    [Theory]
    [InlineData(SrtpProtectionProfile.Aes192CmHmacSha1_80, 16, 14)]
    [InlineData(SrtpProtectionProfile.Aes192CmHmacSha1_80, 24, 12)]
    [InlineData(SrtpProtectionProfile.Aes256CmHmacSha1_32, 24, 14)]
    [InlineData(SrtpProtectionProfile.AeadAes256Gcm, 32, 14)]
    [InlineData(SrtpProtectionProfile.AeadAes256Gcm, 16, 12)]
    [InlineData(SrtpProtectionProfile.AeadAes128Gcm, 32, 12)]
    [InlineData((SrtpProtectionProfile)99, 16, 14)]
    public void Create_WithAKeyOrSaltLengthTheProfileDoesNotUse_ReturnsUnsupportedProtectors(SrtpProtectionProfile profile, int keyLength, int saltLength)
    {
        var material = new SrtpProtectionMaterial
        {
            Profile = profile,
            OutboundMasterKey = new byte[keyLength],
            OutboundMasterSalt = new byte[saltLength],
            InboundMasterKey = new byte[keyLength],
            InboundMasterSalt = new byte[saltLength]
        };

        Assert.False(SrtpPacketProtectorFactoryBuilder.IsSupported(material, new SrtpPacketProtectionOptions()));
        IPacketProtector protector = new SrtpPacketProtectorFactoryBuilder()
            .Create(material, new SrtpPacketProtectionOptions())
            .Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, 1);
        byte[] packet = new byte[64];
        packet[0] = 0x80;
        packet[11] = 1;
        Assert.Equal(PacketProtectionStatus.UnsupportedProfile, protector.Protect(packet, 24, out _));
    }

    private static void AssertKeystream(string sessionKey, string first, string last)
    {
        // RFC 6188 lists the first three and last three blocks of a 1,044,512-octet segment (65,282
        // AES blocks); the 16-bit block counter runs 0000..FF01 over it.
        const int SegmentOctets = 1_044_512;
        var keys = new AesCmSha1SessionKeys(Convert.FromHexString(sessionKey), new byte[20], KeystreamSessionSalt);
        using var cipher = new KeystreamProbe(keys);
        byte[] segment = new byte[SegmentOctets];
        byte[] counterBase = new byte[16];
        KeystreamSessionSalt.CopyTo(counterBase, 0);

        cipher.Apply(counterBase, segment);

        Assert.Equal(Convert.FromHexString(first), segment[..48]);
        Assert.Equal(Convert.FromHexString(last), segment[^48..]);
    }

    private static AeadAesGcmSessionKeys Rfc7714Aes256SessionKeys()
    {
        return new AeadAesGcmSessionKeys(
            Convert.FromHexString("000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F"),
            Convert.FromHexString("517569642070726F2071756F"));
    }

    private static byte[] Rfc7714RtcpPlaintext()
    {
        return Convert.FromHexString(
            "81C8000D4D617273" +
            "4E545031" + "4E545032" + "52545020" + "0000042A" + "0000E930" + "4C756E61" +
            "DEADBEEFDEADBEEFDEADBEEFDEADBEEFDEADBEEF");
    }

    private static byte[] Pattern(int length, byte seed)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)(seed + (i * 13));
        }

        return bytes;
    }

    /// <summary>Exposes the AES-CM keystream so a whole RFC 6188 segment can be checked.</summary>
    private sealed class KeystreamProbe : AesCmSha1PacketProtector
    {
        public KeystreamProbe(AesCmSha1SessionKeys keys)
            : base(keys, authenticationTagBytes: 10, default(RealtimeMediaTelemetryEmitters), hasTelemetry: false)
        {
        }

        public override int MaximumExpansionBytes => 0;

        public void Apply(ReadOnlySpan<byte> counterBase, Span<byte> data) => ApplyCipher(counterBase, data);

        public override PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength) =>
            throw new NotSupportedException();

        public override PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength) =>
            throw new NotSupportedException();
    }
}
