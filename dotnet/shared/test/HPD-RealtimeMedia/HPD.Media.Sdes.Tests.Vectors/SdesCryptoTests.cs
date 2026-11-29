#nullable enable

using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;

namespace HPD.Media.Sdes.Tests.Vectors;

/// <summary>
/// <c>a=crypto</c> vectors: the RFC 4568 examples (sections 4, 4.5, 6.1, 7.1.5), SIPSorcery's
/// parser vectors (<c>sipsorcery/test/unit/net/SDP/SDPSecurityDescriptionUnitTest.cs:30-140</c>)
/// including the MicroSIP INVITE (<c>:356-359</c>), and the error cases of every grammar rule.
/// </summary>
public sealed class SdesCryptoTests
{
    // ---------------------------------------------------------------- suite names

    [Theory]
    [InlineData("AES_CM_128_HMAC_SHA1_80", SdesCryptoSuite.AesCm128HmacSha1_80, 16, 14, SrtpProtectionProfile.Aes128CmHmacSha1_80)]
    [InlineData("AES_CM_128_HMAC_SHA1_32", SdesCryptoSuite.AesCm128HmacSha1_32, 16, 14, SrtpProtectionProfile.Aes128CmHmacSha1_32)]
    [InlineData("AES_192_CM_HMAC_SHA1_80", SdesCryptoSuite.Aes192CmHmacSha1_80, 24, 14, SrtpProtectionProfile.Aes192CmHmacSha1_80)]
    [InlineData("AES_192_CM_HMAC_SHA1_32", SdesCryptoSuite.Aes192CmHmacSha1_32, 24, 14, SrtpProtectionProfile.Aes192CmHmacSha1_32)]
    [InlineData("AES_256_CM_HMAC_SHA1_80", SdesCryptoSuite.Aes256CmHmacSha1_80, 32, 14, SrtpProtectionProfile.Aes256CmHmacSha1_80)]
    [InlineData("AES_256_CM_HMAC_SHA1_32", SdesCryptoSuite.Aes256CmHmacSha1_32, 32, 14, SrtpProtectionProfile.Aes256CmHmacSha1_32)]
    [InlineData("AEAD_AES_128_GCM", SdesCryptoSuite.AeadAes128Gcm, 16, 12, SrtpProtectionProfile.AeadAes128Gcm)]
    [InlineData("AEAD_AES_256_GCM", SdesCryptoSuite.AeadAes256Gcm, 32, 12, SrtpProtectionProfile.AeadAes256Gcm)]
    public void EverySuite_HasItsRegisteredNameLengthsAndProfile(string name, SdesCryptoSuite suite, int keyLength, int saltLength, SrtpProtectionProfile profile)
    {
        Assert.True(SdesCryptoSuites.TryParse(name, out SdesCryptoSuite parsed));
        Assert.Equal(suite, parsed);
        Assert.Equal(name, SdesCryptoSuites.GetName(suite));
        Assert.Equal(keyLength, SdesCryptoSuites.GetKeyLength(suite));
        Assert.Equal(saltLength, SdesCryptoSuites.GetSaltLength(suite));
        Assert.Equal(profile, SdesCryptoSuites.GetProfile(suite));
        Assert.True(SrtpPacketProtectorFactoryBuilder.TryGetMasterLengths(profile, out int profileKey, out int profileSalt));
        Assert.Equal(keyLength, profileKey);
        Assert.Equal(saltLength, profileSalt);
        Assert.True(SdesCryptoSuites.TryParse(name.ToLowerInvariant(), out SdesCryptoSuite lower));
        Assert.Equal(suite, lower);
    }

    [Theory]
    [InlineData("AES_CM_192_HMAC_SHA1_80", SdesCryptoSuite.Aes192CmHmacSha1_80)]
    [InlineData("AES_CM_192_HMAC_SHA1_32", SdesCryptoSuite.Aes192CmHmacSha1_32)]
    [InlineData("AES_CM_256_HMAC_SHA1_80", SdesCryptoSuite.Aes256CmHmacSha1_80)]
    [InlineData("AES_CM_256_HMAC_SHA1_32", SdesCryptoSuite.Aes256CmHmacSha1_32)]
    public void FreeSwitchAliases_ParseToTheRfc6188Suites(string alias, SdesCryptoSuite suite)
    {
        Assert.True(SdesCryptoSuites.TryParse(alias, out SdesCryptoSuite parsed));
        Assert.Equal(suite, parsed);

        SdesKeyParameter key = SdesCrypto.Generate(suite);
        string value = "1 " + alias + " inline:" + Convert.ToBase64String(Concat(key.Key, key.Salt));
        Assert.True(SdesCrypto.TryParse(value, out SdesCryptoAttribute? attribute, out SdesParseError error), error.ToString());
        Assert.Equal(suite, attribute!.Suite);
        Assert.Equal(alias, attribute.SuiteName);
    }

    [Theory]
    [InlineData("F8_128_HMAC_SHA1_80")]
    [InlineData("AES_CM_HMAC_SHA1_80")]
    [InlineData("NULL_HMAC_SHA1_80")]
    [InlineData("")]
    public void UnimplementedSuiteNames_DoNotParse(string name)
    {
        Assert.False(SdesCryptoSuites.TryParse(name, out _));
    }

    [Fact]
    public void All_ListsTheEightSuites()
    {
        Assert.Equal(8, SdesCryptoSuites.All.Length);
        Assert.Equal(Enum.GetValues<SdesCryptoSuite>(), SdesCryptoSuites.All.ToArray());
        Assert.Throws<ArgumentOutOfRangeException>(() => SdesCryptoSuites.GetName((SdesCryptoSuite)42));
    }

    // ---------------------------------------------------------------- RFC 4568 examples

    [Fact]
    public void Rfc4568Section4_Example_ParsesLifetimeAndA32ByteMki()
    {
        SdesCryptoAttribute attribute = Parse("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:32");

        Assert.Equal(1, attribute.Tag);
        Assert.Equal(SdesCryptoSuite.AesCm128HmacSha1_80, attribute.Suite);
        SdesKeyParameter key = Assert.Single(attribute.Keys);
        byte[] keySalt = Convert.FromBase64String("PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR");
        Assert.Equal(keySalt[..16], key.Key.ToArray());
        Assert.Equal(keySalt[16..], key.Salt.ToArray());
        Assert.Equal(1UL << 20, key.Lifetime);
        Assert.Equal(32, key.Mki.Length);
        Assert.Equal(1, key.Mki.Span[31]);
        Assert.True(key.Mki.Span[..31].ToArray().All(b => b == 0));
        Assert.Empty(attribute.SessionParameters);
        Assert.Equal("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:32", SdesCrypto.Format(attribute));
    }

    [Theory]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:d0RmdmcmVCspeEc3QGZiNWpVLFJhQX1cfHAwJSoj|2^20|1:32", SdesCryptoSuite.AesCm128HmacSha1_80)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_32 inline:NzB4d1BINUAvLEw6UzF3WSJ+PSdFcGdUJShpX1Zj|2^20|1:32", SdesCryptoSuite.AesCm128HmacSha1_32)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:WVNfX19zZW1jdGwgKCkgewkyMjA7fQp9CnVubGVz|2^20|1:4", SdesCryptoSuite.AesCm128HmacSha1_80)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:4", SdesCryptoSuite.AesCm128HmacSha1_80)]
    public void Rfc4568Sections4_5And7_1_5_Examples_RoundTrip(string value, SdesCryptoSuite suite)
    {
        SdesCryptoAttribute attribute = Parse(value);

        Assert.Equal(suite, attribute.Suite);
        Assert.Equal(value, SdesCrypto.Format(attribute));
        Assert.True(SdesCrypto.IsUsable(attribute, SdesCryptoSuites.All));
    }

    [Fact]
    public void Rfc4568Section7_1_5_F8MultiKeyLine_ParsesButIsNotUsable()
    {
        SdesCryptoAttribute attribute = Parse(
            "2 F8_128_HMAC_SHA1_80 inline:MTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5QUJjZGVm|2^20|1:4;inline:QUJjZGVmMTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5|2^20|2:4");

        Assert.Equal(2, attribute.Tag);
        Assert.Null(attribute.Suite);
        Assert.Equal("F8_128_HMAC_SHA1_80", attribute.SuiteName);
        Assert.Equal(2, attribute.Keys.Count);
        // An unimplemented suite has no known split: the whole key||salt is the key.
        Assert.Equal(30, attribute.Keys[0].Key.Length);
        Assert.Equal(0, attribute.Keys[0].Salt.Length);
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, attribute.Keys[0].Mki.ToArray());
        Assert.Equal(new byte[] { 0, 0, 0, 2 }, attribute.Keys[1].Mki.ToArray());
        Assert.False(SdesCrypto.IsUsable(attribute, SdesCryptoSuites.All));
        Assert.Equal(
            "2 F8_128_HMAC_SHA1_80 inline:MTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5QUJjZGVm|2^20|1:4;inline:QUJjZGVmMTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5|2^20|2:4",
            SdesCrypto.Format(attribute));
    }

    [Fact]
    public void Rfc4568Section6_1_MkiWithoutLifetime_Parses()
    {
        SdesCryptoAttribute attribute = Parse("1 AES_CM_128_HMAC_SHA1_80 inline:YUJDZGVmZ2hpSktMbW9QUXJzVHVWd3l6MTIzNDU2|1066:4");

        SdesKeyParameter key = Assert.Single(attribute.Keys);
        Assert.Null(key.Lifetime);
        Assert.Equal(new byte[] { 0x00, 0x00, 0x04, 0x2A }, key.Mki.ToArray());
        Assert.Equal("1 AES_CM_128_HMAC_SHA1_80 inline:YUJDZGVmZ2hpSktMbW9QUXJzVHVWd3l6MTIzNDU2|1066:4", SdesCrypto.Format(attribute));
    }

    // ---------------------------------------------------------------- SIPSorcery vectors

    [Fact]
    public void SipSorcery_c1_MultipleSpacesLifetimeMkiAndFecOrder()
    {
        SdesCryptoAttribute attribute = Parse("1 AES_CM_128_HMAC_SHA1_80  inline:WVNfX19zZW1jdGwgKCkgewkyMjA7fQp9CnVubGVz|2^20|1:4    FEC_ORDER=FEC_SRTP");

        Assert.Equal("1 AES_CM_128_HMAC_SHA1_80 inline:WVNfX19zZW1jdGwgKCkgewkyMjA7fQp9CnVubGVz|2^20|1:4 FEC_ORDER=FEC_SRTP", SdesCrypto.Format(attribute));
        Assert.Equal(1, attribute.Tag);
        SdesKeyParameter key = Assert.Single(attribute.Keys);
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, key.Mki.ToArray());
        Assert.Equal(1UL << 20, key.Lifetime);
        Assert.Equal(new[] { "FEC_ORDER=FEC_SRTP" }, attribute.SessionParameters);
        Assert.False(SdesCrypto.IsUsable(attribute, SdesCryptoSuites.All));
        Assert.Equal(SdesCrypto.Format(attribute), SdesCrypto.Format(Parse(SdesCrypto.Format(attribute))));
    }

    [Fact]
    public void SipSorcery_c2_MultiKeyF8WithSessionParameter()
    {
        SdesCryptoAttribute attribute = Parse(
            "2 F8_128_HMAC_SHA1_80  inline:MTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5QUJjZGVm|2^20|1:4;inline:QUJjZGVmMTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5|2^20|2:4     FEC_ORDER=FEC_SRTP");

        Assert.Equal(
            "2 F8_128_HMAC_SHA1_80 inline:MTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5QUJjZGVm|2^20|1:4;inline:QUJjZGVmMTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5|2^20|2:4 FEC_ORDER=FEC_SRTP",
            SdesCrypto.Format(attribute));
        Assert.Equal(2, attribute.Keys.Count);
        Assert.Equal(1UL << 20, attribute.Keys[1].Lifetime);
        Assert.Equal(new[] { "FEC_ORDER=FEC_SRTP" }, attribute.SessionParameters);
    }

    [Theory]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80  inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:4", "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:4", 1048576UL, 4)] // c3
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR", "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR", null, 0)] // c4
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20", "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20", 1048576UL, 0)] // c5
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:32", "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:32", null, 32)] // c6
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1048576", "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20", 1048576UL, 0)] // c9
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^48", "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^48", 281474976710656UL, 0)] // c16
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:4|2^20", "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:4", 1048576UL, 4)] // either order
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1000", "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1000", 1000UL, 0)]
    public void SipSorcery_OptionalFields_ParseAndFormat(string value, string formatted, ulong? lifetime, int mkiLength)
    {
        SdesCryptoAttribute attribute = Parse(value);

        SdesKeyParameter key = Assert.Single(attribute.Keys);
        Assert.Equal(lifetime, key.Lifetime);
        Assert.Equal(mkiLength, key.Mki.Length);
        Assert.Equal(formatted, SdesCrypto.Format(attribute));
        Assert.True(SdesCrypto.IsUsable(attribute, SdesCryptoSuites.All));
    }

    [Fact]
    public void SipSorcery_c7_Aes256WithPadding()
    {
        SdesCryptoAttribute attribute = Parse("1 AES_256_CM_HMAC_SHA1_80 inline:d0RmdmcmVCspeEc3QGZiNWpVLFJhQX1cfHAwJSoj/Jl+xZQ4qrEUAzDN67dOAQ==");

        Assert.Equal(SdesCryptoSuite.Aes256CmHmacSha1_80, attribute.Suite);
        Assert.Equal(32, attribute.Keys[0].Key.Length);
        Assert.Equal(14, attribute.Keys[0].Salt.Length);
    }

    [Fact]
    public void Base64WithoutPadding_Parses()
    {
        SdesCryptoAttribute attribute = Parse("1 AES_256_CM_HMAC_SHA1_80 inline:d0RmdmcmVCspeEc3QGZiNWpVLFJhQX1cfHAwJSoj/Jl+xZQ4qrEUAzDN67dOAQ");

        Assert.Equal(
            Convert.FromBase64String("d0RmdmcmVCspeEc3QGZiNWpVLFJhQX1cfHAwJSoj/Jl+xZQ4qrEUAzDN67dOAQ=="),
            Concat(attribute.Keys[0].Key, attribute.Keys[0].Salt));
    }

    [Theory]
    // SIPSorcery c8 (AEAD_AES_256_GCM) and c17 (AES_192_CM_HMAC_SHA1_80) carry 49 and 39 bytes where
    // the suites need 44 and 38; SIPSorcery ignores the extra bytes, RFC 4568 section 6.1 requires
    // the exact concatenated length.
    [InlineData("1 AEAD_AES_256_GCM inline:d0RmdmcmVCspeEc3QGZiNWpVLFJhQX1cfHAwJSoj/Jl+xZQ4qrEUAzDN67dOAUm8tQ==")]
    [InlineData("1 AES_192_CM_HMAC_SHA1_80 inline:0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123")]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:d0RmdmcmVCspeEc3QGZiNWpVLFJhQX1cfHAwJSoj/Jl+xZQ4qrEUAzDN67dOAQ==")]
    [InlineData("1 AES_256_CM_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR")]
    [InlineData("1 AEAD_AES_128_GCM inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR")]
    public void WrongKeyLength_IsRejected(string value)
    {
        AssertError(value, SdesParseError.KeyLength);
    }

    [Theory]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR KDR=10")] // c10
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR UNENCRYPTED_SRTP")] // c12
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR UNENCRYPTED_SRTCP")] // c13
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR UNAUTHENTICATED_SRTP")] // c14
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR FEC_KEY=inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR")]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR WSH=32")]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR WSH=128 X-VENDOR=1")]
    public void SessionParameters_OtherThanWshOf64OrMore_MakeTheLineUnusable(string value)
    {
        SdesCryptoAttribute attribute = Parse(value);

        Assert.NotEmpty(attribute.SessionParameters);
        Assert.False(SdesCrypto.IsUsable(attribute, SdesCryptoSuites.All));
        Assert.Equal(value, SdesCrypto.Format(attribute));
    }

    [Theory]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR WSH=128")] // c11
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR WSH=64")]
    public void WindowSizeHintOf64OrMore_KeepsTheLineUsable(string value)
    {
        Assert.True(SdesCrypto.IsUsable(Parse(value), SdesCryptoSuites.All));
    }

    [Fact]
    public void SipSorcery_c15_NineDigitTag()
    {
        Assert.Equal(999_999_999, Parse("999999999 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR").Tag);
    }

    [Theory]
    [InlineData("inline:MTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5QUJjZGVm|2^20|1:4;inline:QUJjZGVmMTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5|2^20|2:4", SdesParseError.Tag)]
    [InlineData(" AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:4", SdesParseError.Tag)]
    [InlineData("1  inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:4", SdesParseError.Syntax)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 ", SdesParseError.Syntax)]
    [InlineData("", SdesParseError.Syntax)]
    [InlineData("   ", SdesParseError.Syntax)]
    [InlineData("1", SdesParseError.Syntax)]
    [InlineData("0 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR", SdesParseError.Tag)]
    [InlineData("1234567890 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR", SdesParseError.Tag)]
    [InlineData("-1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR", SdesParseError.Tag)]
    [InlineData("1 AES-CM-128 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR", SdesParseError.Syntax)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 uri:sip:keys@example.com", SdesParseError.KeyMethod)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 INLINE:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR", SdesParseError.KeyMethod)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR", SdesParseError.Syntax)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:", SdesParseError.Base64)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVB!", SdesParseError.Base64)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBRA", SdesParseError.Base64)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1u=CVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR", SdesParseError.Base64)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^49", SdesParseError.Lifetime)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^", SdesParseError.Lifetime)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|0", SdesParseError.Lifetime)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|281474976710657", SdesParseError.Lifetime)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|3^20", SdesParseError.Lifetime)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|2^10", SdesParseError.Lifetime)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|", SdesParseError.Lifetime)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:0", SdesParseError.Mki)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:129", SdesParseError.Mki)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|256:1", SdesParseError.Mki)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|:4", SdesParseError.Mki)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:", SdesParseError.Mki)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:4|2:4", SdesParseError.Mki)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:4|5", SdesParseError.Syntax)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR;inline:WVNfX19zZW1jdGwgKCkgewkyMjA7fQp9CnVubGVz", SdesParseError.Mki)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:4;inline:WVNfX19zZW1jdGwgKCkgewkyMjA7fQp9CnVubGVz|2:2", SdesParseError.Mki)]
    [InlineData("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:4;", SdesParseError.Syntax)]
    public void InvalidValues_ReportTheRuleTheyBreak(string value, SdesParseError expected)
    {
        AssertError(value, expected);
    }

    [Theory]
    [InlineData("1 AES_CM_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:4")]
    [InlineData("1 1 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:4")]
    public void UnknownSuites_ParseWithoutASuiteAndAreNotUsable(string value)
    {
        // SIPSorcery rejects these lines outright; RFC 4568 section 7.1.1 has an answerer skip
        // suites it does not support, so they parse with Suite null.
        SdesCryptoAttribute attribute = Parse(value);

        Assert.Null(attribute.Suite);
        Assert.False(SdesCrypto.IsUsable(attribute, SdesCryptoSuites.All));
        Assert.Throws<ArgumentException>(() => SdesCrypto.CreateMaterial(attribute, attribute));
    }

    [Fact]
    public void TabsBetweenFields_AreTolerated()
    {
        SdesCryptoAttribute attribute = Parse("7\tAES_CM_128_HMAC_SHA1_32 \t inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR\tWSH=256  ");

        Assert.Equal(7, attribute.Tag);
        Assert.Equal(new[] { "WSH=256" }, attribute.SessionParameters);
        Assert.Equal("7 AES_CM_128_HMAC_SHA1_32 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR WSH=256", SdesCrypto.Format(attribute));
    }

    [Fact]
    public void LargeMkiValues_UseTheirWholeSignaledLength()
    {
        SdesCryptoAttribute attribute = Parse("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|18446744073709551616:9");

        Assert.Equal(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }, attribute.Keys[0].Mki.ToArray());
        Assert.Equal("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|18446744073709551616:9", SdesCrypto.Format(attribute));
        AssertError("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|18446744073709551616:8", SdesParseError.Mki);
        Assert.Equal(new byte[] { 0, 0 }, Parse("1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|0:2").Keys[0].Mki.ToArray());
    }

    // ---------------------------------------------------------------- Read from an SDP media section

    [Fact]
    public void Read_MicroSipOffer_ReturnsTheCryptoLinesInOrderAndSkipsBadOnes()
    {
        // The four a=crypto lines of the MicroSIP 3.19.8 INVITE in
        // sipsorcery/test/unit/net/SDP/SDPSecurityDescriptionUnitTest.cs:356-359, plus a malformed
        // line and unrelated attributes.
        var media = new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            Protocol = "RTP/AVP",
            Port = 4000,
            Attributes = new SdpAttribute[]
            {
                new() { Name = "rtcp", Value = "4001 IN IP4 10.2.19.102" },
                new() { Name = "sendrecv" },
                new() { Name = "ssrc", Value = "370289018 cname:089912e5446c1847" },
                new() { Name = "crypto", Value = "1 AES_256_CM_HMAC_SHA1_80 inline:i/aQZXuTQXF8NcIPG/8ClKLXjzJZiZkFqNerJJaWtX9ShjuamMQgFocXUEkWCQ==" },
                new() { Name = "crypto", Value = "2 AES_256_CM_HMAC_SHA1_32 inline:WEXYOzOomH16+KpVRc8RKHkGUEW6DdvYHWSFKePVy9RzC5DB2Ciw+4t9huV8KA==" },
                new() { Name = "crypto", Value = "9 AES_CM_128_HMAC_SHA1_80 inline:not*base64" },
                new() { Name = "crypto" },
                new() { Name = "crypto", Value = "3 AES_CM_128_HMAC_SHA1_80 inline:6wGxadTFLGO9iKPSC8XfRQsOFDRFgJdmpBfdWp9r" },
                new() { Name = "crypto", Value = "4 AES_CM_128_HMAC_SHA1_32 inline:SdihJallj5frjwWc5yeXbMZlJSLlS+o2bkH3Jsle" }
            }
        };

        IReadOnlyList<SdesCryptoAttribute> lines = SdesCrypto.Read(media);

        Assert.Equal(new[] { 1, 2, 3, 4 }, lines.Select(line => line.Tag));
        Assert.Equal(
            new[] { SdesCryptoSuite.Aes256CmHmacSha1_80, SdesCryptoSuite.Aes256CmHmacSha1_32, SdesCryptoSuite.AesCm128HmacSha1_80, SdesCryptoSuite.AesCm128HmacSha1_32 },
            lines.Select(line => line.Suite!.Value));
        Assert.Empty(lines[0].SessionParameters);
        Assert.Equal(Convert.FromBase64String("6wGxadTFLGO9iKPSC8XfRQsOFDRFgJdmpBfdWp9r")[..16], lines[2].Keys[0].Key.ToArray());
        Assert.All(lines, line => Assert.True(SdesCrypto.IsUsable(line, SdesCryptoSuites.All)));
    }

    [Fact]
    public void Read_WithoutCryptoLines_ReturnsEmpty()
    {
        var media = new SdpMediaSection { Kind = SdpMediaKind.Audio, Attributes = new SdpAttribute[] { new() { Name = "ptime", Value = "20" } } };

        Assert.Empty(SdesCrypto.Read(media));
        Assert.Empty(SdesCrypto.Read(new SdpMediaSection { Kind = SdpMediaKind.Audio }));
    }

    // ---------------------------------------------------------------- selection

    [Fact]
    public void IsUsable_HonorsTheAcceptedSuitesAndKeyCount()
    {
        SdesCryptoAttribute aes256 = Parse("1 AES_256_CM_HMAC_SHA1_80 inline:d0RmdmcmVCspeEc3QGZiNWpVLFJhQX1cfHAwJSoj/Jl+xZQ4qrEUAzDN67dOAQ==");

        Assert.True(SdesCrypto.IsUsable(aes256, [SdesCryptoSuite.Aes256CmHmacSha1_80]));
        Assert.False(SdesCrypto.IsUsable(aes256, [SdesCryptoSuite.AesCm128HmacSha1_80, SdesCryptoSuite.AesCm128HmacSha1_32]));
        Assert.False(SdesCrypto.IsUsable(aes256, []));

        SdesCryptoAttribute twoKeys = Parse(
            "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:4;inline:WVNfX19zZW1jdGwgKCkgewkyMjA7fQp9CnVubGVz|2:4");
        Assert.Equal(2, twoKeys.Keys.Count);
        Assert.False(SdesCrypto.IsUsable(twoKeys, SdesCryptoSuites.All));

        // A hand-built line whose key does not match its suite is not usable either.
        var mismatched = new SdesCryptoAttribute(1, "AES_256_CM_HMAC_SHA1_80", SdesCryptoSuite.Aes256CmHmacSha1_80,
            [new SdesKeyParameter(new byte[16], new byte[14], null, ReadOnlyMemory<byte>.Empty)], []);
        Assert.False(SdesCrypto.IsUsable(mismatched, SdesCryptoSuites.All));
    }

    [Fact]
    public void Selection_PicksTheFirstUsableOfferedLineInOfferOrder()
    {
        // The rule the SIP profile applies (design section 6): the first offered line that is
        // supported, configured, and usable.
        string[] offer =
        [
            "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR KDR=1",
            "2 F8_128_HMAC_SHA1_80 inline:MTIzNDU2Nzg5QUJDREUwMTIzNDU2Nzg5QUJjZGVm",
            "3 AEAD_AES_128_GCM inline:AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGw==",
            "4 AES_256_CM_HMAC_SHA1_80 inline:d0RmdmcmVCspeEc3QGZiNWpVLFJhQX1cfHAwJSoj/Jl+xZQ4qrEUAzDN67dOAQ==",
            "5 AES_CM_128_HMAC_SHA1_32 inline:SdihJallj5frjwWc5yeXbMZlJSLlS+o2bkH3Jsle"
        ];
        SdesCryptoSuite[] configured = [SdesCryptoSuite.AesCm128HmacSha1_80, SdesCryptoSuite.Aes256CmHmacSha1_80, SdesCryptoSuite.AesCm128HmacSha1_32];

        SdesCryptoAttribute? chosen = offer.Select(Parse).FirstOrDefault(line => SdesCrypto.IsUsable(line, configured));

        Assert.NotNull(chosen);
        Assert.Equal(4, chosen!.Tag);
    }

    // ---------------------------------------------------------------- generate, format, material

    [Theory]
    [MemberData(nameof(Suites))]
    public void Generate_MakesFreshKeysOfTheSuiteLengthsThatFormatAndParseBack(SdesCryptoSuite suite)
    {
        SdesKeyParameter first = SdesCrypto.Generate(suite);
        SdesKeyParameter second = SdesCrypto.Generate(suite);

        Assert.Equal(SdesCryptoSuites.GetKeyLength(suite), first.Key.Length);
        Assert.Equal(SdesCryptoSuites.GetSaltLength(suite), first.Salt.Length);
        Assert.Null(first.Lifetime);
        Assert.True(first.Mki.IsEmpty);
        Assert.NotEqual(first.Key.ToArray(), second.Key.ToArray());

        var attribute = new SdesCryptoAttribute(3, SdesCryptoSuites.GetName(suite), suite, [first], []);
        SdesCryptoAttribute parsed = Parse(SdesCrypto.Format(attribute));
        Assert.Equal(suite, parsed.Suite);
        Assert.Equal(first.Key.ToArray(), parsed.Keys[0].Key.ToArray());
        Assert.Equal(first.Salt.ToArray(), parsed.Keys[0].Salt.ToArray());
        Assert.True(SdesCrypto.IsUsable(parsed, SdesCryptoSuites.All));
    }

    [Fact]
    public void Format_RejectsLinesThatCannotBeWritten()
    {
        SdesKeyParameter key = SdesCrypto.Generate(SdesCryptoSuite.AesCm128HmacSha1_80);
        Assert.Throws<ArgumentException>(() => SdesCrypto.Format(new SdesCryptoAttribute(0, "AES_CM_128_HMAC_SHA1_80", SdesCryptoSuite.AesCm128HmacSha1_80, [key], [])));
        Assert.Throws<ArgumentException>(() => SdesCrypto.Format(new SdesCryptoAttribute(1, "AES CM", null, [key], [])));
        Assert.Throws<ArgumentException>(() => SdesCrypto.Format(new SdesCryptoAttribute(1, "AES_CM_128_HMAC_SHA1_80", SdesCryptoSuite.AesCm128HmacSha1_80, [], [])));
        Assert.Throws<ArgumentException>(() => SdesCrypto.Format(new SdesCryptoAttribute(1, "AES_256_CM_HMAC_SHA1_80", SdesCryptoSuite.Aes256CmHmacSha1_80, [key], [])));
        Assert.Throws<ArgumentException>(() => SdesCrypto.Format(new SdesCryptoAttribute(1, "AES_CM_128_HMAC_SHA1_80", SdesCryptoSuite.AesCm128HmacSha1_80, [key with { Lifetime = (1UL << 48) + 1 }], [])));
        Assert.Throws<ArgumentException>(() => SdesCrypto.Format(new SdesCryptoAttribute(1, "AES_CM_128_HMAC_SHA1_80", SdesCryptoSuite.AesCm128HmacSha1_80, [key with { Mki = new byte[129] }], [])));
        Assert.Throws<ArgumentException>(() => SdesCrypto.Format(new SdesCryptoAttribute(1, "AES_CM_128_HMAC_SHA1_80", SdesCryptoSuite.AesCm128HmacSha1_80, [key, key], [])));
        Assert.Throws<ArgumentException>(() => SdesCrypto.Format(new SdesCryptoAttribute(1, "AES_CM_128_HMAC_SHA1_80", SdesCryptoSuite.AesCm128HmacSha1_80, [key], ["WSH = 64"])));
    }

    [Theory]
    [MemberData(nameof(Suites))]
    public void CreateMaterial_KeysEachDirectionWithItsOwnKeyMkiAndLifetime(SdesCryptoSuite suite)
    {
        SdesCryptoAttribute alice = Line(suite, tag: 1, mki: [0x00, 0x00, 0x00, 0x01], lifetime: null);
        SdesCryptoAttribute bob = Line(suite, tag: 1, mki: [], lifetime: 1UL << 31);

        SrtpProtectionMaterial aliceMaterial = SdesCrypto.CreateMaterial(local: alice, remote: bob);
        SrtpProtectionMaterial bobMaterial = SdesCrypto.CreateMaterial(local: bob, remote: alice);

        Assert.Equal(SdesCryptoSuites.GetProfile(suite), aliceMaterial.Profile);
        Assert.Equal(alice.Keys[0].Key.ToArray(), aliceMaterial.OutboundMasterKey.ToArray());
        Assert.Equal(alice.Keys[0].Salt.ToArray(), aliceMaterial.OutboundMasterSalt.ToArray());
        Assert.Equal(bob.Keys[0].Key.ToArray(), aliceMaterial.InboundMasterKey.ToArray());
        Assert.Equal(bob.Keys[0].Salt.ToArray(), aliceMaterial.InboundMasterSalt.ToArray());
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, aliceMaterial.OutboundMki.ToArray());
        Assert.True(aliceMaterial.InboundMki.IsEmpty);
        Assert.Null(aliceMaterial.OutboundKeyLifetime);
        Assert.Equal(1UL << 31, aliceMaterial.InboundKeyLifetime);
        Assert.Equal(new byte[] { 0, 0, 0, 1 }, bobMaterial.InboundMki.ToArray());

        // The two materials key a working SRTP pair both ways.
        var options = new SrtpPacketProtectionOptions { AllowMki = true };
        Assert.True(SrtpPacketProtectorFactoryBuilder.IsSupported(aliceMaterial, options));
        IPacketProtectorFactory aliceFactory = new SrtpPacketProtectorFactoryBuilder().Create(aliceMaterial, options);
        IPacketProtectorFactory bobFactory = new SrtpPacketProtectorFactoryBuilder().Create(bobMaterial, options);
        AssertRoundTrip(aliceFactory, bobFactory);
        AssertRoundTrip(bobFactory, aliceFactory);
    }

    [Fact]
    public void CreateMaterial_RejectsMismatchedOrUnusableLines()
    {
        SdesCryptoAttribute aes128 = Line(SdesCryptoSuite.AesCm128HmacSha1_80, 1, [], null);
        SdesCryptoAttribute aes256 = Line(SdesCryptoSuite.Aes256CmHmacSha1_80, 1, [], null);
        SdesCryptoAttribute twoKeys = Parse(
            "1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|1:4;inline:WVNfX19zZW1jdGwgKCkgewkyMjA7fQp9CnVubGVz|2:4");

        Assert.Throws<ArgumentException>(() => SdesCrypto.CreateMaterial(aes128, aes256));
        Assert.Throws<ArgumentException>(() => SdesCrypto.CreateMaterial(twoKeys, aes128));
        Assert.Throws<ArgumentException>(() => SdesCrypto.CreateMaterial(aes128, twoKeys));
    }

    public static TheoryData<SdesCryptoSuite> Suites()
    {
        var data = new TheoryData<SdesCryptoSuite>();
        foreach (SdesCryptoSuite suite in SdesCryptoSuites.All)
        {
            data.Add(suite);
        }

        return data;
    }

    private static byte[] Concat(ReadOnlyMemory<byte> first, ReadOnlyMemory<byte> second)
    {
        byte[] result = new byte[first.Length + second.Length];
        first.Span.CopyTo(result);
        second.Span.CopyTo(result.AsSpan(first.Length));
        return result;
    }

    private static SdesCryptoAttribute Line(SdesCryptoSuite suite, int tag, byte[] mki, ulong? lifetime)
    {
        SdesKeyParameter key = SdesCrypto.Generate(suite) with { Mki = mki, Lifetime = lifetime };
        return Parse(SdesCrypto.Format(new SdesCryptoAttribute(tag, SdesCryptoSuites.GetName(suite), suite, [key], [])));
    }

    private static void AssertRoundTrip(IPacketProtectorFactory sender, IPacketProtectorFactory receiver)
    {
        const uint Ssrc = 0x5EC0DE01;
        byte[] packet = new byte[128];
        packet[0] = 0x80;
        packet[3] = 0x01;
        packet[8] = 0x5E;
        packet[9] = 0xC0;
        packet[10] = 0xDE;
        packet[11] = 0x01;
        for (int i = 12; i < 44; i++)
        {
            packet[i] = (byte)i;
        }

        byte[] plain = packet[..44];
        Assert.Equal(PacketProtectionStatus.Success, sender.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, Ssrc).Protect(packet, 44, out int length));
        Assert.Equal(PacketProtectionStatus.Success, receiver.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, Ssrc).Unprotect(packet, length, out int clear));
        Assert.Equal(plain, packet[..clear]);
    }

    private static SdesCryptoAttribute Parse(string value)
    {
        Assert.True(SdesCrypto.TryParse(value, out SdesCryptoAttribute? attribute, out SdesParseError error), $"{error}: {value}");
        Assert.Equal(SdesParseError.None, error);
        return attribute!;
    }

    private static void AssertError(string value, SdesParseError expected)
    {
        Assert.False(SdesCrypto.TryParse(value, out SdesCryptoAttribute? attribute, out SdesParseError error), value);
        Assert.Null(attribute);
        Assert.Equal(expected, error);
    }
}
