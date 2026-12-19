#nullable enable

using HPD.Audio.Codecs;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// The media map built from <see cref="RtpCodecParameters"/> (V-S1 design section 6): the codecs both sides list, with the packet
/// times they state, and no SDP. SDP sections reach the map through <see cref="RtpAudioMediaMapSide.FromSdp"/>.
/// </summary>
public sealed class RtpAudioMediaMapSideTests
{
    [Fact]
    public void CodecsWithoutSdp_BuildTheMapTheSdpSectionsBuild()
    {
        RtpAudioMediaMapSide local = Side(Codec(0, "PCMU", 8000), Codec(8, "PCMA", 8000), Codec(101, "telephone-event", 8000, fmtp: "0-16"), Codec(13, "CN", 8000));
        RtpAudioMediaMapSide remote = Side(Codec(8, "PCMA", 8000), Codec(0, "PCMU", 8000), Codec(96, "telephone-event", 8000, fmtp: "0-15"), Codec(13, "CN", 8000));

        RtpAudioMediaMap map = Create(local, remote, RtpAudioNegotiationRole.Answerer);

        // The answerer's first codec both sides list is primary: PCMU, under the number the remote lists it with.
        Assert.Equal(AudioEncoding.Pcmu, map.PrimaryFormat.EncodedFormat.Encoding);
        Assert.Equal(0, map.PrimarySendPayloadType);
        Assert.Equal(RtpPayloadKind.Audio, map.Classify(0));
        Assert.Equal(RtpPayloadKind.Audio, map.Classify(8));
        Assert.Equal(RtpPayloadKind.TelephoneEvent, map.Classify(101));
        Assert.Equal(RtpPayloadKind.TelephoneEvent, map.Classify(96));
        Assert.Equal(RtpPayloadKind.ComfortNoise, map.Classify(13));
        Assert.Equal((byte)96, map.SendTelephoneEvent!.Value.PayloadType);
        Assert.Equal((byte)13, map.SendComfortNoisePayloadType);
    }

    [Fact]
    public void FromSdp_ReadsRtpMapsFmtpStaticFormatsAndPacketTimes()
    {
        var section = new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            Protocol = "RTP/AVP",
            Port = 4000,
            PayloadTypes = new byte[] { 0, 111, 101, 128 },
            RtpMaps = new[]
            {
                new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
                new SdpRtpMap { PayloadType = 101, EncodingName = "telephone-event", ClockRate = 8000 }
            },
            Fmtps = new[] { new SdpFmtp { PayloadType = 111, Parameters = "useinbandfec=1;usedtx=1" } },
            Attributes = new[] { new SdpAttribute { Name = "ptime", Value = "30" } }
        };
        SdpAttribute[] session = [new SdpAttribute { Name = "maxptime", Value = "60" }];

        RtpAudioMediaMapSide side = RtpAudioMediaMapSide.FromSdp(section, session);

        Assert.Equal([(byte)0, (byte)111, (byte)101], side.Codecs.Select(codec => codec.PayloadType).ToArray());
        Assert.Equal("audio/PCMU", side.Codecs[0].MimeType);
        Assert.Equal(8000, side.Codecs[0].ClockRate);
        Assert.Equal("audio/opus", side.Codecs[1].MimeType);
        Assert.Equal(2, side.Codecs[1].Channels);
        Assert.Equal("useinbandfec=1;usedtx=1", side.Codecs[1].SdpFmtpLine);
        Assert.Equal(TimeSpan.FromMilliseconds(30), side.PacketTime);
        Assert.Equal(TimeSpan.FromMilliseconds(60), side.MaxPacketTime);
    }

    [Fact]
    public void FromSdp_SkipsUnusableRtpMaps_AndReadsNoStaticFormatForADeclaredPayloadType()
    {
        var section = new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            Protocol = "RTP/AVP",
            Port = 4000,
            PayloadTypes = new byte[] { 0, 8 },
            RtpMaps = new[]
            {
                new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 0 },
                new SdpRtpMap { PayloadType = 8, EncodingName = "PCMA", ClockRate = 8000, ChannelCount = 0 }
            }
        };

        Assert.Empty(RtpAudioMediaMapSide.FromSdp(section).Codecs);
    }

    [Fact]
    public void OpusWithoutAChannelCount_IsStereoAndCarriesItsFmtp()
    {
        RtpAudioMediaMapSide side = Side(Codec(111, "opus", 48000, fmtp: "useinbandfec=1;usedtx=1;stereo=1"));

        RtpAudioMediaMap map = Create(side, side, RtpAudioNegotiationRole.Answerer);

        Assert.Equal(2, map.PrimaryFormat.EncodedFormat.ChannelCount);
        Assert.Equal(48000, map.PrimaryFormat.EncodedFormat.SampleRate);
        Assert.True(map.PrimaryFormat.EncodedFormat.Parameters!.TryGet(EncodedAudioParameter.OpusDtx, out EncodedAudioFormatParameter dtx) && dtx.BooleanValue);
        Assert.True(map.PrimaryFormat.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.OpusStereo, out EncodedAudioFormatParameter stereo) && stereo.BooleanValue);
    }

    [Fact]
    public void G722_CountsSamplesAt16kHz_WhileItsRtpClockStaysAt8kHz()
    {
        RtpAudioMediaMapSide side = Side(Codec(9, "G722", 8000));

        RtpAudioMediaMap map = Create(side, side, RtpAudioNegotiationRole.Answerer);

        Assert.Equal(16000, map.PrimaryFormat.EncodedFormat.SampleRate);
        Assert.Equal(8000, map.PrimaryFormat.EncodedFormat.RtpClockRate);
        Assert.Equal(1, map.PrimaryFormat.EncodedFormat.ChannelCount);
    }

    [Fact]
    public void PacketTimes_ComeFromTheSides_AndTheRemotesAreTheMapsSendLimits()
    {
        RtpAudioMediaMapSide local = Side(Codec(0, "PCMU", 8000)) with { PacketTime = TimeSpan.FromMilliseconds(20) };
        RtpAudioMediaMapSide remote = Side(Codec(0, "PCMU", 8000)) with
        {
            PacketTime = TimeSpan.FromMilliseconds(30),
            MaxPacketTime = TimeSpan.FromMilliseconds(40)
        };

        RtpAudioMediaMap map = Create(local, remote, RtpAudioNegotiationRole.Answerer);

        Assert.Equal(TimeSpan.FromMilliseconds(30), map.RemotePacketTime);
        Assert.Equal(TimeSpan.FromMilliseconds(40), map.RemoteMaxPacketTime);
        Assert.Equal(TimeSpan.FromMilliseconds(20), map.ReceiveFormats.TryGetFormat(0, out RtpAudioFormatBinding receive) ? receive.DefaultPacketTime : null);
        Assert.Equal(TimeSpan.FromMilliseconds(30), map.SendFormats.TryGetFormat(0, out RtpAudioFormatBinding send) ? send.DefaultPacketTime : null);
    }

    [Fact]
    public void AChangedPacketTime_MovesTheVersion_AndTheSameCodecsKeepIt()
    {
        RtpAudioMediaMapSide side = Side(Codec(0, "PCMU", 8000));
        RtpAudioMediaMap first = Create(side, side, RtpAudioNegotiationRole.Answerer);

        Assert.Equal(RtpAudioMediaMapStatus.Success, RtpAudioMediaMap.TryCreate(side, side, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, "0", 2, first, out RtpAudioMediaMap? same));
        Assert.Equal(1UL, same!.Version);
        Assert.Same(first.SendFormats, same.SendFormats);

        RtpAudioMediaMapSide slower = side with { PacketTime = TimeSpan.FromMilliseconds(40) };
        Assert.Equal(RtpAudioMediaMapStatus.Success, RtpAudioMediaMap.TryCreate(side, slower, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, "0", 3, same, out RtpAudioMediaMap? next));
        Assert.Equal(2UL, next!.Version);
    }

    [Fact]
    public void TwoAudioCodecsUnderOnePayloadType_AreInvalid()
    {
        RtpAudioMediaMapSide conflicting = Side(Codec(0, "PCMU", 8000), Codec(0, "PCMA", 8000));
        RtpAudioMediaMapSide plain = Side(Codec(0, "PCMU", 8000));

        Assert.Equal(
            RtpAudioMediaMapStatus.InvalidRtpAudioFormatMap,
            RtpAudioMediaMap.TryCreate(conflicting, plain, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, null, 1, null, out RtpAudioMediaMap? map));
        Assert.Null(map);
    }

    [Fact]
    public void AnAudioCodecAndAnUnsupportedFormatUnderOnePayloadType_KeepTheCodec()
    {
        RtpAudioMediaMapSide side = Side(Codec(0, "PCMU", 8000), Codec(0, "red", 8000));

        RtpAudioMediaMap map = Create(side, side, RtpAudioNegotiationRole.Answerer);

        Assert.Equal(RtpPayloadKind.Audio, map.Classify(0));
    }

    [Fact]
    public void TwoAuxiliaryFormatsUnderOnePayloadType_LeaveThatPayloadTypeOut()
    {
        RtpAudioMediaMapSide side = Side(Codec(0, "PCMU", 8000), Codec(101, "telephone-event", 8000), Codec(101, "telephone-event", 16000));

        RtpAudioMediaMap map = Create(side, side, RtpAudioNegotiationRole.Answerer);

        Assert.Equal(RtpPayloadKind.Unknown, map.Classify(101));
        Assert.Null(map.SendTelephoneEvent);
    }

    [Fact]
    public void ATelephoneEventWithAnUnreadableFmtp_ReceivesTheDtmfEvents()
    {
        RtpAudioMediaMapSide side = Side(Codec(0, "PCMU", 8000), Codec(101, "telephone-event", 8000, fmtp: "garbage"));

        RtpAudioMediaMap map = Create(side, side, RtpAudioNegotiationRole.Answerer);

        RtpTelephoneEventFormat format = map.ReceiveTelephoneEvents.Span[0];
        Assert.Equal(RtpEventSet.Dtmf, format.Events);
    }

    [Fact]
    public void ASideWithOnlyVideoCodecs_IsNotAudio_AndOneWithOnlyUnsupportedAudioIsInvalid()
    {
        RtpAudioMediaMapSide audio = Side(Codec(0, "PCMU", 8000));
        RtpAudioMediaMapSide video = new() { Codecs = [new RtpCodecParameters { PayloadType = 96, MimeType = "video/VP8", ClockRate = 90000 }] };
        RtpAudioMediaMapSide unsupported = Side(Codec(97, "red", 8000));
        RtpAudioMediaMapSide empty = new() { Codecs = [] };

        Assert.Equal(RtpAudioMediaMapStatus.AudioMediaNotFound, RtpAudioMediaMap.TryCreate(video, audio, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, null, 1, null, out _));
        Assert.Equal(RtpAudioMediaMapStatus.InvalidRtpAudioFormatMap, RtpAudioMediaMap.TryCreate(unsupported, audio, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, null, 1, null, out _));
        Assert.Equal(RtpAudioMediaMapStatus.InvalidRtpAudioFormatMap, RtpAudioMediaMap.TryCreate(empty, audio, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, null, 1, null, out _));
    }

    [Fact]
    public void TheTransportParameters_FollowTheCodecsTheMapWasBuiltFrom()
    {
        RtpAudioMediaMapSide local = Side(Codec(0, "PCMU", 8000), Codec(101, "telephone-event", 8000));
        RtpAudioMediaMapSide remote = Side(Codec(0, "PCMU", 8000), Codec(96, "telephone-event", 8000));
        RtpAudioMediaMap map = Create(local, remote, RtpAudioNegotiationRole.Offerer);

        RtpTransportParameters parameters = map.CreateTransportParameters(sender: null, receiver: null);

        Assert.Empty(parameters.Senders);
        Assert.Empty(parameters.Receivers);
        Assert.True(parameters.RtcpMux);
        Assert.Equal((byte)96, map.SendTelephoneEvent!.Value.PayloadType);
    }

    private static RtpAudioMediaMap Create(RtpAudioMediaMapSide local, RtpAudioMediaMapSide remote, RtpAudioNegotiationRole role)
    {
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(local, remote, role, SdpMediaDirection.SendRecv, "0", 1, null, out RtpAudioMediaMap? map));
        return map!;
    }

    private static RtpAudioMediaMapSide Side(params RtpCodecParameters[] codecs) => new() { Codecs = codecs };

    private static RtpCodecParameters Codec(byte payloadType, string name, int clockRate, int channels = 0, string? fmtp = null) =>
        new() { PayloadType = payloadType, MimeType = "audio/" + name, ClockRate = clockRate, Channels = channels, SdpFmtpLine = fmtp };
}
