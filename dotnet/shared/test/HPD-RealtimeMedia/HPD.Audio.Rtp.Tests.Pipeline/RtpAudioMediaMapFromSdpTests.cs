#nullable enable

using HPD.Audio.Codecs;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// The SDP-to-audio-format cases that <c>SdpRtpAudioFormatMapBuilder</c> used to carry (payload maps, fmtp parameters, packet
/// times, static payload types, telephone-event and comfort noise), now through <see cref="RtpAudioMediaMapSide.FromSdp"/> and
/// the map built from it. The map is built with the section on both sides, so its receive map is the section's formats.
/// </summary>
public sealed class RtpAudioMediaMapFromSdpTests
{
    private static readonly SdpParser Parser = new();
    private static readonly SdpParser Tolerant = new(new SdpParserOptions { Tolerant = true });

    // ---- ex SdpRtpAudioFormatMapBuilderTests ----

    [Fact] // TryBuild_CreatesVersionedAudioMapFromWebRtcAudioSdp (the version is the map's: 1 for a first exchange)
    public void CreatesTheAudioMapFromWebRtcAudioSdp()
    {
        RtpAudioMediaMap map = Create(Section("""
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 8
a=mid:0
a=sendrecv
a=rtpmap:111 opus/48000/2
a=fmtp:111 minptime=10;useinbandfec=1;usedtx=1;maxplaybackrate=16000;stereo=1
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
"""));

        Assert.Equal(1UL, map.Version);
        Assert.Equal(1UL, map.ReceiveFormats.Version);
        Assert.True(map.ReceiveFormats.TryGetFormat(111, out RtpAudioFormatBinding opus));
        Assert.Equal(AudioEncoding.Opus, opus.EncodedFormat.Encoding);
        Assert.Equal(48000, opus.EncodedFormat.SampleRate);
        Assert.Equal(2, opus.EncodedFormat.ChannelCount);
        Assert.Equal(48000, opus.EncodedFormat.RtpClockRate);
        Assert.Equal(TimeSpan.FromMilliseconds(10), opus.DefaultPacketTime);
        Assert.NotNull(opus.EncodedFormat.Parameters);
        Assert.True(opus.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.OpusUseInBandFec, out EncodedAudioFormatParameter fec) && fec.BooleanValue);
        Assert.True(opus.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.OpusDtx, out EncodedAudioFormatParameter dtx) && dtx.BooleanValue);
        Assert.True(opus.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.OpusMaxPlaybackRate, out EncodedAudioFormatParameter maxRate));
        Assert.Equal(16000, maxRate.Int32Value);
        Assert.True(opus.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.OpusStereo, out EncodedAudioFormatParameter stereo) && stereo.BooleanValue);

        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding pcmu));
        Assert.Equal(AudioEncoding.Pcmu, pcmu.EncodedFormat.Encoding);
        Assert.Equal(8000, pcmu.EncodedFormat.SampleRate);
        Assert.Equal(1, pcmu.EncodedFormat.ChannelCount);
    }

    [Fact] // TryBuild_UsesPtimeAttributeForDefaultPacketTime
    public void UsesPtimeAttributeForDefaultPacketTime()
    {
        RtpAudioMediaMap map = Create(Section("m=audio 9 RTP/AVP 0\r\na=rtpmap:0 PCMU/8000\r\na=ptime:20"));

        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding binding));
        Assert.Equal(TimeSpan.FromMilliseconds(20), binding.DefaultPacketTime);
        Assert.True(binding.EncodedFormat.Parameters!.TryGet(EncodedAudioParameter.PacketTimeMilliseconds, out EncodedAudioFormatParameter packetTime));
        Assert.Equal(20, packetTime.Int32Value);
    }

    [Fact] // TryBuild_ExposesMaxPtimeAttributeAsTypedParameter
    public void ExposesMaxPtimeAttributeAsTypedParameter()
    {
        RtpAudioMediaMap map = Create(Section("m=audio 9 RTP/AVP 0\r\na=rtpmap:0 PCMU/8000\r\na=maxptime:60"));

        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding binding));
        Assert.True(binding.EncodedFormat.Parameters!.TryGet(EncodedAudioParameter.MaxPacketTimeMilliseconds, out EncodedAudioFormatParameter maxPacketTime));
        Assert.Equal(60, maxPacketTime.Int32Value);
    }

    [Fact] // TryBuild_MediaLevelPtimeOverridesFmtpPacketTimeParameter
    public void MediaLevelPtimeOverridesFmtpPacketTimeParameter()
    {
        RtpAudioMediaMap map = Create(Section("m=audio 9 RTP/AVP 111\r\na=rtpmap:111 opus/48000/2\r\na=fmtp:111 minptime=10\r\na=ptime:20"));

        Assert.True(map.ReceiveFormats.TryGetFormat(111, out RtpAudioFormatBinding binding));
        Assert.Equal(TimeSpan.FromMilliseconds(20), binding.DefaultPacketTime);
        Assert.True(binding.EncodedFormat.Parameters!.TryGet(EncodedAudioParameter.PacketTimeMilliseconds, out EncodedAudioFormatParameter packetTime));
        Assert.Equal(20, packetTime.Int32Value);
    }

    [Fact] // TryBuild_IgnoresInvalidTypedFmtpParameters
    public void IgnoresInvalidTypedFmtpParameters()
    {
        RtpAudioMediaMap map = Create(Section(
            "m=audio 9 RTP/AVP 111\r\na=rtpmap:111 opus/48000/2\r\na=fmtp:111 useinbandfec=2;usedtx=-1;stereo=0;minptime=0;maxptime=-20;maxplaybackrate=0"));

        Assert.True(map.ReceiveFormats.TryGetFormat(111, out RtpAudioFormatBinding binding));
        Assert.NotNull(binding.EncodedFormat.Parameters);
        Assert.False(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.OpusUseInBandFec, out _));
        Assert.False(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.OpusDtx, out _));
        Assert.True(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.OpusStereo, out EncodedAudioFormatParameter stereo));
        Assert.False(stereo.BooleanValue);
        Assert.False(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.PacketTimeMilliseconds, out _));
        Assert.False(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.MaxPacketTimeMilliseconds, out _));
        Assert.False(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.OpusMaxPlaybackRate, out _));
        Assert.Null(binding.DefaultPacketTime);
    }

    [Fact] // TryBuild_IgnoresRtpMapPayloadTypesNotListedByMediaLine
    public void IgnoresRtpMapPayloadTypesNotListedByMediaLine()
    {
        var media = new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            PayloadTypes = new byte[] { 0 },
            RtpMaps = new SdpRtpMap[]
            {
                new() { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
                new() { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 }
            },
            Fmtps = new SdpFmtp[] { new() { PayloadType = 111, Parameters = "useinbandfec=1" } }
        };

        RtpAudioMediaMap map = Create(media);

        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding pcmu));
        Assert.Equal(AudioEncoding.Pcmu, pcmu.EncodedFormat.Encoding);
        Assert.False(map.ReceiveFormats.TryGetFormat(111, out _));
    }

    [Fact] // TryBuild_ReturnsFalseWhenNoListedPayloadTypeHasSupportedRtpMap
    public void NoListedPayloadTypeWithASupportedRtpMap_IsNoMap()
    {
        AssertNoMap(new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            PayloadTypes = new byte[] { 99 },
            RtpMaps = new SdpRtpMap[] { new() { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 } }
        });
    }

    [Fact] // TryBuild_SkipsUnusableRtpMapValues
    public void SkipsUnusableRtpMapValues()
    {
        RtpAudioMediaMap map = Create(new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            PayloadTypes = new byte[] { 0, 111, 200, 9 },
            RtpMaps = new SdpRtpMap[]
            {
                new() { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 },
                new() { PayloadType = 111, EncodingName = "opus", ClockRate = 0, ChannelCount = 2 },
                new() { PayloadType = 200, EncodingName = "PCMA", ClockRate = 8000 },
                new() { PayloadType = 9, EncodingName = "opus", ClockRate = 48000, ChannelCount = 0 }
            }
        });

        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding pcmu));
        Assert.Equal(AudioEncoding.Pcmu, pcmu.EncodedFormat.Encoding);
        Assert.False(map.ReceiveFormats.TryGetFormat(111, out _));
        Assert.False(map.ReceiveFormats.TryGetFormat(200, out _));
        Assert.False(map.ReceiveFormats.TryGetFormat(9, out _));
    }

    [Fact] // TryBuild_ReturnsFalseWhenOnlyRtpMapsAreUnusable
    public void OnlyUnusableRtpMaps_IsNoMap()
    {
        AssertNoMap(new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            PayloadTypes = new byte[] { 111 },
            RtpMaps = new SdpRtpMap[] { new() { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 0 } }
        });
    }

    [Fact] // TryBuild_ReturnsFalseForDuplicateUsablePayloadTypeBindings
    public void DuplicateUsablePayloadTypeBindings_AreNoMap()
    {
        AssertNoMap(new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            PayloadTypes = new byte[] { 111 },
            RtpMaps = new SdpRtpMap[]
            {
                new() { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
                new() { PayloadType = 111, EncodingName = "PCMU", ClockRate = 8000 }
            }
        });
    }

    [Fact] // TryBuild_IgnoresOversizedPtimeAttribute
    public void IgnoresOversizedPtimeAttribute()
    {
        RtpAudioMediaMap map = Create(new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            PayloadTypes = new byte[] { 0 },
            RtpMaps = new SdpRtpMap[] { new() { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 } },
            Attributes = new SdpAttribute[] { new() { Name = "ptime", Value = "999999999999999999999999999999999999999" } }
        });

        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding binding));
        Assert.Null(binding.DefaultPacketTime);
    }

    [Fact] // TryBuild_ReturnsFalseWhenMediaPayloadTypesAreEmpty
    public void EmptyPayloadTypes_AreNoMap()
    {
        AssertNoMap(new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            RtpMaps = new SdpRtpMap[] { new() { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 } }
        });
    }

    [Fact] // TryBuild_ReturnsFalseForNonAudioMedia
    public void NonAudioMedia_IsNoMap()
    {
        Assert.Empty(RtpAudioMediaMapSide.FromSdp(new SdpMediaSection { Kind = SdpMediaKind.Application }).Codecs);
        AssertNoMap(new SdpMediaSection { Kind = SdpMediaKind.Application });
    }

    [Fact] // TryBuild_ResolvesStaticL16PayloadTypesWithoutRtpMaps
    public void ResolvesStaticPayloadTypesWithoutRtpMaps()
    {
        RtpAudioMediaMap map = Create(Section("m=audio 9 RTP/AVP 11 10 0 13"));

        Assert.True(map.ReceiveFormats.TryGetFormat(11, out RtpAudioFormatBinding mono));
        Assert.Equal(AudioEncoding.L16, mono.EncodedFormat.Encoding);
        Assert.Equal(44100, mono.EncodedFormat.SampleRate);
        Assert.Equal(44100, mono.EncodedFormat.RtpClockRate);
        Assert.Equal(1, mono.EncodedFormat.ChannelCount);
        Assert.True(map.ReceiveFormats.TryGetFormat(10, out RtpAudioFormatBinding stereo));
        Assert.Equal(AudioEncoding.L16, stereo.EncodedFormat.Encoding);
        Assert.Equal(2, stereo.EncodedFormat.ChannelCount);
        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding pcmu));
        Assert.Equal(AudioEncoding.Pcmu, pcmu.EncodedFormat.Encoding);
        Assert.False(map.ReceiveFormats.TryGetFormat(13, out _));
        Assert.Equal(RtpPayloadKind.ComfortNoise, map.Classify(13));
    }

    [Fact] // TryBuild_MapsDynamicL16ToNetworkByteOrderL16
    public void MapsDynamicL16ToNetworkByteOrderL16()
    {
        RtpAudioMediaMap map = Create(Section("m=audio 9 RTP/AVP 96 97\r\na=rtpmap:96 L16/16000\r\na=rtpmap:97 L16/48000/2"));

        Assert.True(map.ReceiveFormats.TryGetFormat(96, out RtpAudioFormatBinding wideband));
        Assert.Equal(AudioEncoding.L16, wideband.EncodedFormat.Encoding);
        Assert.Equal(16000, wideband.EncodedFormat.SampleRate);
        Assert.Equal(1, wideband.EncodedFormat.ChannelCount);
        Assert.True(map.ReceiveFormats.TryGetFormat(97, out RtpAudioFormatBinding stereo));
        Assert.Equal(48000, stereo.EncodedFormat.SampleRate);
        Assert.Equal(2, stereo.EncodedFormat.ChannelCount);
    }

    [Fact] // TryBuild_AnExplicitRtpMapOverridesTheStaticAssignment
    public void AnExplicitRtpMapOverridesTheStaticAssignment()
    {
        RtpAudioMediaMap map = Create(new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            PayloadTypes = new byte[] { 11 },
            RtpMaps = new SdpRtpMap[] { new() { PayloadType = 11, EncodingName = "L16", ClockRate = 16000 } }
        });

        Assert.True(map.ReceiveFormats.TryGetFormat(11, out RtpAudioFormatBinding binding));
        Assert.Equal(16000, binding.EncodedFormat.SampleRate);
    }

    // ---- ex SdpRtpAudioFormatMapBuilderPacketTimeTests ----

    [Fact] // SessionLevelPtime_AppliesWhenTheSectionHasNone
    public void SessionLevelPtime_AppliesWhenTheSectionHasNone()
    {
        SdpSessionDescription description = ParseDescription("a=ptime:30\r\na=maxptime:60\r\n", "m=audio 4000 RTP/AVP 0 8 101\r\na=rtpmap:101 telephone-event/8000");

        RtpAudioMediaMap map = Create(RtpAudioMediaMapSide.FromSdp(description.MediaSections.Span[0], description.Attributes.Span));

        foreach (byte payloadType in new byte[] { 0, 8 })
        {
            Assert.True(map.ReceiveFormats.TryGetFormat(payloadType, out RtpAudioFormatBinding binding));
            Assert.Equal(TimeSpan.FromMilliseconds(30), binding.DefaultPacketTime);
            Assert.True(binding.EncodedFormat.Parameters!.TryGet(EncodedAudioParameter.PacketTimeMilliseconds, out EncodedAudioFormatParameter packetTime));
            Assert.Equal(30, packetTime.Int32Value);
            Assert.True(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.MaxPacketTimeMilliseconds, out EncodedAudioFormatParameter maxPacketTime));
            Assert.Equal(60, maxPacketTime.Int32Value);
        }

        Assert.Equal(TimeSpan.FromMilliseconds(30), map.RemotePacketTime);
        Assert.Equal(TimeSpan.FromMilliseconds(60), map.RemoteMaxPacketTime);
    }

    [Fact] // MediaLevelPtime_WinsOverTheSessionLevel
    public void MediaLevelPtime_WinsOverTheSessionLevel()
    {
        SdpSessionDescription description = ParseDescription("a=ptime:30\r\na=maxptime:60\r\n", "m=audio 4000 RTP/AVP 0\r\na=ptime:20");

        RtpAudioMediaMap map = Create(RtpAudioMediaMapSide.FromSdp(description.MediaSections.Span[0], description.Attributes.Span));

        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding binding));
        Assert.Equal(TimeSpan.FromMilliseconds(20), binding.DefaultPacketTime);
        Assert.True(binding.EncodedFormat.Parameters!.TryGet(EncodedAudioParameter.PacketTimeMilliseconds, out EncodedAudioFormatParameter packetTime));
        Assert.Equal(20, packetTime.Int32Value);
        // maxptime is not stated on the section, so the session's value still applies.
        Assert.True(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.MaxPacketTimeMilliseconds, out EncodedAudioFormatParameter maxPacketTime));
        Assert.Equal(60, maxPacketTime.Int32Value);
    }

    [Fact] // SessionLevelPtime_WinsOverAnOpusMinptimeFmtp
    public void SessionLevelPtime_WinsOverAnOpusMinptimeFmtp()
    {
        SdpSessionDescription description = ParseDescription("a=ptime:20\r\n", "m=audio 4000 RTP/AVP 107\r\na=rtpmap:107 opus/48000/2\r\na=fmtp:107 minptime=10;useinbandfec=1");

        RtpAudioMediaMap map = Create(RtpAudioMediaMapSide.FromSdp(description.MediaSections.Span[0], description.Attributes.Span));
        Assert.True(map.ReceiveFormats.TryGetFormat(107, out RtpAudioFormatBinding opus));
        Assert.Equal(TimeSpan.FromMilliseconds(20), opus.DefaultPacketTime);

        RtpAudioMediaMap withoutSession = Create(RtpAudioMediaMapSide.FromSdp(description.MediaSections.Span[0]));
        Assert.True(withoutSession.ReceiveFormats.TryGetFormat(107, out RtpAudioFormatBinding fmtpOnly));
        Assert.Equal(TimeSpan.FromMilliseconds(10), fmtpOnly.DefaultPacketTime);
    }

    [Fact] // MediaOnlyOverload_IgnoresSessionAttributes
    public void WithoutSessionAttributes_TheSessionLevelPtimeIsIgnored()
    {
        SdpSessionDescription description = ParseDescription("a=ptime:30\r\n", "m=audio 4000 RTP/AVP 0");

        RtpAudioMediaMap map = Create(RtpAudioMediaMapSide.FromSdp(description.MediaSections.Span[0]));

        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding binding));
        Assert.Null(binding.DefaultPacketTime);
        Assert.Null(binding.EncodedFormat.Parameters);
    }

    [Fact] // NoPtimeAnywhere_LeavesThePacketTimeUnset
    public void NoPtimeAnywhere_LeavesThePacketTimeUnset()
    {
        // SIPSorcery SDPUnitTests.cs:66 (Bria): static payload types without rtpmap or ptime.
        const string Bria = "v=0\r\no=- 5 2 IN IP4 10.1.1.2\r\ns=CounterPath Bria\r\nc=IN IP4 144.137.16.240\r\nt=0 0\r\nm=audio 34640 RTP/AVP 0 8 101\r\na=sendrecv\r\na=rtpmap:101 telephone-event/8000\r\na=fmtp:101 0-15\r\na=alt:1 1 : STu/ZtOu 7hiLQmUp 10.1.1.2 34640\r\n";
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Bria, out SdpSessionDescription description));

        RtpAudioMediaMap map = Create(RtpAudioMediaMapSide.FromSdp(description.MediaSections.Span[0], description.Attributes.Span));

        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding pcmu));
        Assert.Equal(AudioEncoding.Pcmu, pcmu.EncodedFormat.Encoding);
        Assert.Null(pcmu.DefaultPacketTime);
        Assert.True(map.ReceiveFormats.TryGetFormat(8, out RtpAudioFormatBinding pcma));
        Assert.Equal(AudioEncoding.Pcma, pcma.EncodedFormat.Encoding);
        Assert.False(map.ReceiveFormats.TryGetFormat(101, out _));
    }

    [Fact] // AsteriskOffer_UsesItsMediaLevelPtime
    public void AsteriskOffer_UsesItsMediaLevelPtime()
    {
        const string Asterisk =
            "v=0\r\no=root 3285 3285 IN IP4 10.0.0.4\r\ns=session\r\nc=IN IP4 10.0.0.4\r\nt=0 0\r\n" +
            "m=audio 12228 RTP/AVP 0 101\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\n" +
            "a=fmtp:101 0-16\r\na=silenceSupp:off - - - -\r\na=ptime:20\r\na=sendrecv";
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Asterisk, out SdpSessionDescription description));

        RtpAudioMediaMap map = Create(RtpAudioMediaMapSide.FromSdp(description.MediaSections.Span[0], description.Attributes.Span));

        Assert.True(map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding pcmu));
        Assert.Equal(TimeSpan.FromMilliseconds(20), pcmu.DefaultPacketTime);
    }

    // ---- ex SdpRtpAudioAuxiliaryFormatTests ----

    [Fact] // AsteriskStyleOffer_YieldsTelephoneEventAndStaticComfortNoise
    public void AsteriskStyleOffer_YieldsTelephoneEventAndStaticComfortNoise()
    {
        RtpAudioMediaMap map = Create(Section("""
m=audio 10000 RTP/AVP 0 8 101 13
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-16
"""));

        RtpTelephoneEventFormat events = Assert.Single(map.ReceiveTelephoneEvents.ToArray());
        Assert.Equal(new RtpTelephoneEventFormat(101, 8000, RtpEventSet.Range(0, 16)), events);
        Assert.Equal(RtpPayloadKind.ComfortNoise, map.Classify(13));
        Assert.Equal((byte)13, map.ReceiveComfortNoisePayloadType);

        // The codec map still holds codecs only.
        Assert.True(map.ReceiveFormats.TryGetFormat(0, out _));
        Assert.False(map.ReceiveFormats.TryGetFormat(101, out _));
        Assert.False(map.ReceiveFormats.TryGetFormat(13, out _));
    }

    [Fact] // ChromeOffer_YieldsEveryTelephoneEventClock
    public void ChromeOffer_YieldsEveryTelephoneEventClock()
    {
        RtpAudioMediaMap map = Create(Section("""
m=audio 9 RTP/AVP 111 63 9 0 8 13 110 126
a=rtpmap:111 opus/48000/2
a=rtpmap:63 red/48000/2
a=rtpmap:9 G722/8000
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:13 CN/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:126 telephone-event/8000
"""));

        RtpTelephoneEventFormat[] events = map.ReceiveTelephoneEvents.ToArray();
        Assert.Equal([(byte)110, (byte)126], events.Select(format => format.PayloadType));
        Assert.Equal(48000, events[0].ClockRate);
        Assert.Equal(RtpEventSet.Dtmf, events[0].Events);
        Assert.Equal(RtpEventSet.Dtmf, events[1].Events);
        Assert.Equal(RtpPayloadKind.ComfortNoise, map.Classify(13));
        Assert.Equal(RtpPayloadKind.Unknown, map.Classify(63));
    }

    [Fact] // MalformedEventList_FallsBackToDtmf
    public void MalformedEventList_FallsBackToDtmf()
    {
        RtpAudioMediaMap map = Create(Section("m=audio 10000 RTP/AVP 0 101\r\na=rtpmap:101 telephone-event/8000\r\na=fmtp:101 16-0"));

        Assert.Equal(RtpEventSet.Dtmf, Assert.Single(map.ReceiveTelephoneEvents.ToArray()).Events);
    }

    [Fact] // CodecsOnly_YieldsNothing
    public void CodecsOnly_YieldsNothing()
    {
        RtpAudioMediaMap map = Create(Section("m=audio 10000 RTP/AVP 0 8"));

        Assert.True(map.ReceiveTelephoneEvents.IsEmpty);
        Assert.Null(map.ReceiveComfortNoisePayloadType);
    }

    private static RtpAudioMediaMap Create(in SdpMediaSection media) => Create(RtpAudioMediaMapSide.FromSdp(media));

    private static RtpAudioMediaMap Create(RtpAudioMediaMapSide side)
    {
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(side, side, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, "0", 1, null, out RtpAudioMediaMap? map));
        return map!;
    }

    private static void AssertNoMap(in SdpMediaSection media)
    {
        RtpAudioMediaMapStatus status = RtpAudioMediaMap.TryCreate(
            RtpAudioMediaMapSide.FromSdp(media), RtpAudioMediaMapSide.FromSdp(media), RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, "0", 1, null, out RtpAudioMediaMap? map);
        Assert.NotEqual(RtpAudioMediaMapStatus.Success, status);
        Assert.Null(map);
    }

    private static SdpMediaSection Section(string media) => ParseDescription(string.Empty, media).MediaSections.Span[0];

    private static SdpSessionDescription ParseDescription(string sessionAttributes, string media)
    {
        string sdp = ("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n" + sessionAttributes + media.ReplaceLineEndings("\r\n") + "\r\n");
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(sdp, out SdpSessionDescription description));
        return description;
    }
}
