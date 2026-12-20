#nullable enable

using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Net;
using HPD.Audio.Rtp;
using HPD.Calls.Sip;
using HPD.Media.Sdes;
using HPD.Media.Sdp;

namespace HPD.Calls.Sip.Tests;

public sealed class SipMediaOptionsTests
{
    [Fact]
    public void Defaults_MatchTheSipProfile()
    {
        var options = new SipMediaOptions();

        Assert.Equal(["PCMU", "PCMA"], options.Codecs.Select(codec => codec.RtpMap.EncodingName));
        Assert.True(options.TelephoneEvents);
        Assert.Equal(101, options.TelephoneEventPayloadType);
        Assert.False(options.ComfortNoise);
        Assert.Equal(TimeSpan.FromMilliseconds(20), options.PacketTime);
        Assert.Null(options.MaxPacketTime);
        Assert.True(options.AnswerWithSingleCodec);
        Assert.False(options.PreferRemoteCodecOrder);
        Assert.False(options.OfferRtcpMux);
        Assert.True(options.AcceptRtcpMux);
        Assert.Equal(SdesMode.Off, options.Sdes);
        Assert.Equal(
            [SdesCryptoSuite.AesCm128HmacSha1_80, SdesCryptoSuite.Aes256CmHmacSha1_80, SdesCryptoSuite.AesCm128HmacSha1_32],
            options.CryptoSuites);
        Assert.Equal(SdesCryptoSuites.All.ToArray(), options.AcceptedCryptoSuites);
        Assert.Equal(SipHoldStyle.SendOnly, options.HoldStyle);
        Assert.Equal("-", options.OriginUserName);
        Assert.Equal("HPD", options.SessionName);
        Assert.Equal(RtpLatchingMode.Follow, options.Latching!.Mode);
        Assert.NotNull(options.Inactivity);
        Assert.Equal(RtpIdleFill.Silence, options.IdleFill);
        Assert.NotNull(options.Scheduling);
        Assert.Null(options.JitterBuffer);
        Assert.Null(options.ResolveHost);

        // The defaults validate.
        _ = SipTestKit.Negotiator(options);
    }

    public static TheoryData<string, SipMediaOptions> InvalidOptions => new()
    {
        { "options.Codecs", new SipMediaOptions { Codecs = [] } },
        { "options.Codecs", new SipMediaOptions { Codecs = [RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcmu()] } },
        { "options.Codecs", new SipMediaOptions { Codecs = [RtpAudioCodec.Pcmu(), null!] } },
        {
            "options.Codecs",
            new SipMediaOptions
            {
                Codecs = [RtpAudioCodec.Pcmu() with { RtpMap = new SdpRtpMap { PayloadType = 101, EncodingName = "telephone-event", ClockRate = 8000 } }]
            }
        },
        { "options.TelephoneEventPayloadType", new SipMediaOptions { TelephoneEventPayloadType = 13 } },
        { "options.TelephoneEventPayloadType", new SipMediaOptions { TelephoneEventPayloadType = 128 } },
        {
            "options.TelephoneEventPayloadType",
            new SipMediaOptions { Codecs = [RtpAudioCodec.L16(16000, payloadType: 101)] }
        },
        { "options.Codecs", new SipMediaOptions { ComfortNoise = true, Codecs = [RtpAudioCodec.Pcmu() with { RtpMap = new SdpRtpMap { PayloadType = 13, EncodingName = "PCMU", ClockRate = 8000 } }] } },
        { "options.PacketTime", new SipMediaOptions { PacketTime = TimeSpan.FromMilliseconds(25) } },
        { "options.PacketTime", new SipMediaOptions { PacketTime = TimeSpan.Zero } },
        { "options.PacketTime", new SipMediaOptions { PacketTime = TimeSpan.FromMilliseconds(210) } },
        { "options.MaxPacketTime", new SipMediaOptions { MaxPacketTime = TimeSpan.FromMilliseconds(10) } },
        { "options.MaxPacketTime", new SipMediaOptions { MaxPacketTime = TimeSpan.FromMilliseconds(250) } },
        { "options.Sdes", new SipMediaOptions { Sdes = (SdesMode)7 } },
        { "options.CryptoSuites", new SipMediaOptions { Sdes = SdesMode.BestEffort, CryptoSuites = [] } },
        { "options.CryptoSuites", new SipMediaOptions { CryptoSuites = [SdesCryptoSuite.AeadAes128Gcm, SdesCryptoSuite.AeadAes128Gcm] } },
        { "options.CryptoSuites", new SipMediaOptions { CryptoSuites = [(SdesCryptoSuite)42] } },
        { "options.AcceptedCryptoSuites", new SipMediaOptions { Sdes = SdesMode.BestEffort, AcceptedCryptoSuites = [] } },
        { "options.AcceptedCryptoSuites", new SipMediaOptions { AcceptedCryptoSuites = null! } },
        { "options.HoldStyle", new SipMediaOptions { HoldStyle = (SipHoldStyle)3 } },
        { "options.OriginUserName", new SipMediaOptions { OriginUserName = "a b" } },
        { "options.OriginUserName", new SipMediaOptions { OriginUserName = "" } },
        { "options.SessionName", new SipMediaOptions { SessionName = " " } },
        { "options.SessionName", new SipMediaOptions { SessionName = "a\r\nb" } },
        { "options.Latching.Mode", new SipMediaOptions { Latching = new RtpLatchingOptions { Mode = (RtpLatchingMode)9 } } },
        { "options.IdleFill", new SipMediaOptions { IdleFill = (RtpIdleFill)9 } },
        { "options.IdleFill", new SipMediaOptions { IdleFill = RtpIdleFill.ComfortNoise } },
        { "options.Dtmf", new SipMediaOptions { Dtmf = null! } },
        { "options.Dtmf.Mode", new SipMediaOptions { Dtmf = new RtpDtmfOptions { Mode = (RtpDtmfMode)9 } } },
        { "options.Scheduling.MaxQueuedDuration", new SipMediaOptions { Scheduling = new AudioSendScheduling { MaxQueuedDuration = TimeSpan.Zero } } },
        { "options.RtcpInterval", new SipMediaOptions { RtcpInterval = TimeSpan.Zero } },
        { "options.TimeProvider", new SipMediaOptions { TimeProvider = null! } }
    };

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void InvalidOptions_AreRejectedUpFrontNamingTheOption(string parameter, SipMediaOptions options)
    {
        ArgumentException negotiator = Assert.ThrowsAny<ArgumentException>(() => SipTestKit.Negotiator(options));
        Assert.Equal(parameter, negotiator.ParamName);

        ArgumentException bind = Assert.ThrowsAny<ArgumentException>(() => SipRtpMedia.Bind(options, IPAddress.Loopback, null, null));
        Assert.Equal(parameter, bind.ParamName);
    }

    [Fact]
    public void SdesOff_NeedsNoSuites()
    {
        _ = SipTestKit.Negotiator(new SipMediaOptions { Sdes = SdesMode.Off, CryptoSuites = [], AcceptedCryptoSuites = [] });
    }

    [Fact]
    public void ComfortNoiseIdleFill_IsValidWithComfortNoise()
    {
        _ = SipTestKit.Negotiator(new SipMediaOptions { ComfortNoise = true, IdleFill = RtpIdleFill.ComfortNoise });
    }

    [Fact]
    public void MaxPacketTime_MayEqualThePacketTime()
    {
        _ = SipTestKit.Negotiator(new SipMediaOptions { PacketTime = TimeSpan.FromMilliseconds(30), MaxPacketTime = TimeSpan.FromMilliseconds(30) });
    }

    [Fact]
    public void Addresses_RejectWildcardMulticastAndEqualPorts()
    {
        Assert.Throws<ArgumentException>(() => new SipMediaAddresses(IPAddress.Any, 40000, 40001));
        Assert.Throws<ArgumentException>(() => new SipMediaAddresses(IPAddress.IPv6Any, 40000, 40001));
        Assert.Throws<ArgumentException>(() => new SipMediaAddresses(IPAddress.Parse("239.1.2.3"), 40000, 40001));
        Assert.Throws<ArgumentException>(() => new SipMediaAddresses(IPAddress.Parse("ff02::1"), 40000, 40001));
        Assert.Throws<ArgumentException>(() => new SipMediaAddresses(IPAddress.Loopback, 40000, 40000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipMediaAddresses(IPAddress.Loopback, 0, 40001));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipMediaAddresses(IPAddress.Loopback, 40000, 65536));

        var addresses = new SipMediaAddresses(IPAddress.Parse("2001:db8::10"), 40000, 40001);
        Assert.Equal(40001, addresses.RtcpPort);
    }

    [Fact]
    public void Bind_RejectsAnAdvertisedAddressOfAnotherFamily()
    {
        Assert.Throws<ArgumentException>(() => SipRtpMedia.Bind(new SipMediaOptions(), IPAddress.Loopback, IPAddress.IPv6Loopback, null));
    }

    [Fact]
    public void Constructor_RejectsNullArguments()
    {
        Assert.Throws<ArgumentNullException>(() => new SipSdpNegotiator(null!, new SipMediaAddresses(IPAddress.Loopback, 40000, 40001)));
        Assert.Throws<ArgumentNullException>(() => new SipSdpNegotiator(new SipMediaOptions(), null!));
    }
}
