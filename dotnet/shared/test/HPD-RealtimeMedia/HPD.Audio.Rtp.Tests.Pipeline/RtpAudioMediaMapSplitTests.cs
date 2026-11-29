#nullable enable

using HPD.Audio.Codecs;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// The media map built from both sections (design T-S5 2.1): receive with the local section plus the remote's
/// numbers, send with the remote's, auxiliary telephone-event and comfort-noise payload types, and the classify table.
/// </summary>
public sealed class RtpAudioMediaMapSplitTests
{
    [Fact]
    public void Offerer_WhoseAnswerRenumbersTheCodec_ReceivesBothNumbersAndSendsTheAnswers()
    {
        SdpMediaSection offer = Section(
            [96, 101],
            [Map(96, "L16", 16000), Map(101, "telephone-event", 16000)],
            [new SdpFmtp { PayloadType = 101, Parameters = "0-15" }]);
        SdpMediaSection answer = Section(
            [97, 100],
            [Map(97, "L16", 16000), Map(100, "telephone-event", 16000)],
            [new SdpFmtp { PayloadType = 100, Parameters = "0-15" }]);

        RtpAudioMediaMap map = Create(offer, answer, RtpAudioNegotiationRole.Offerer);

        Assert.True(map.ReceiveFormats.TryGetFormat(96, out RtpAudioFormatBinding offered));
        Assert.True(map.ReceiveFormats.TryGetFormat(97, out RtpAudioFormatBinding answered));
        Assert.Equal(AudioEncoding.L16, offered.EncodedFormat.Encoding);
        Assert.Equal(AudioEncoding.L16, answered.EncodedFormat.Encoding);
        Assert.False(map.SendFormats.TryGetFormat(96, out _));
        Assert.True(map.SendFormats.TryGetFormat(97, out _));
        Assert.Equal(97, map.PrimarySendPayloadType);
        Assert.Equal(96, map.PrimaryFormat.PayloadType);

        Assert.Equal(RtpPayloadKind.Audio, map.Classify(96));
        Assert.Equal(RtpPayloadKind.Audio, map.Classify(97));
        Assert.Equal(RtpPayloadKind.TelephoneEvent, map.Classify(101));
        Assert.Equal(RtpPayloadKind.TelephoneEvent, map.Classify(100));
        Assert.Equal(RtpPayloadKind.Unknown, map.Classify(0));
        Assert.Equal(RtpPayloadKind.Unknown, map.Classify(200));
        Assert.Equal(new RtpTelephoneEventFormat(100, 16000, RtpEventSet.Dtmf), map.SendTelephoneEvent);
        Assert.True(map.TryGetTelephoneEventClockRate(100, out int clock));
        Assert.Equal(16000, clock);
    }

    [Fact]
    public void SameNumberForDifferentCodecs_TheLocalMeaningWinsForReceiving()
    {
        SdpMediaSection local = Section([96, 0], [Map(96, "L16", 16000), Map(0, "PCMU", 8000)]);
        SdpMediaSection remote = Section([96, 0], [Map(96, "opus", 48000, 2), Map(0, "PCMU", 8000)]);

        RtpAudioMediaMap map = Create(local, remote, RtpAudioNegotiationRole.Answerer);

        Assert.True(map.ReceiveFormats.TryGetFormat(96, out RtpAudioFormatBinding binding));
        Assert.Equal(AudioEncoding.L16, binding.EncodedFormat.Encoding);

        // Opus is not a local codec, so it is never sent; the primary codec is the first both list.
        Assert.False(map.SendFormats.TryGetFormat(96, out _));
        Assert.Equal(0, map.PrimarySendPayloadType);
        Assert.Equal(AudioEncoding.Pcmu, map.PrimaryFormat.EncodedFormat.Encoding);
    }

    [Fact]
    public void PrimaryCodec_IsTheFirstCodecOfTheAnswer()
    {
        SdpMediaSection offer = Section([0, 8], [Map(0, "PCMU", 8000), Map(8, "PCMA", 8000)]);
        SdpMediaSection answer = Section([8, 0], [Map(8, "PCMA", 8000), Map(0, "PCMU", 8000)]);

        Assert.Equal(8, Create(offer, answer, RtpAudioNegotiationRole.Offerer).PrimarySendPayloadType);
        Assert.Equal(8, Create(answer, offer, RtpAudioNegotiationRole.Answerer).PrimarySendPayloadType);
    }

    [Fact]
    public void TelephoneEvent_IsSentOnTheClockOfThePrimaryCodec()
    {
        SdpMediaSection local = Section(
            [111, 0, 110, 126],
            [Map(111, "opus", 48000, 2), Map(0, "PCMU", 8000), Map(110, "telephone-event", 48000), Map(126, "telephone-event", 8000)],
            [new SdpFmtp { PayloadType = 110, Parameters = "0-15" }, new SdpFmtp { PayloadType = 126, Parameters = "0-15" }]);

        RtpAudioMediaMap opus = Create(local, local, RtpAudioNegotiationRole.Answerer);
        Assert.Equal(110, opus.SendTelephoneEvent!.Value.PayloadType);
        Assert.Equal(48000, opus.SendTelephoneEvent.Value.ClockRate);
        Assert.Equal(2, opus.ReceiveTelephoneEvents.Length);

        SdpMediaSection pcmuFirst = local with { PayloadTypes = new byte[] { 0, 111, 110, 126 } };
        RtpAudioMediaMap pcmu = Create(pcmuFirst, pcmuFirst, RtpAudioNegotiationRole.Answerer);
        Assert.Equal(126, pcmu.SendTelephoneEvent!.Value.PayloadType);
    }

    [Fact]
    public void TelephoneEvent_WithAMismatchedClockOnly_IsStillSent()
    {
        // Older Asterisk: Opus with telephone-event/8000 only (livekit/sip media_pipeline.go:300-310).
        SdpMediaSection section = Section(
            [111, 101],
            [Map(111, "opus", 48000, 2), Map(101, "telephone-event", 8000)],
            [new SdpFmtp { PayloadType = 101, Parameters = "0-16" }]);

        RtpAudioMediaMap map = Create(section, section, RtpAudioNegotiationRole.Answerer);

        Assert.Equal(new RtpTelephoneEventFormat(101, 8000, RtpEventSet.Range(0, 16)), map.SendTelephoneEvent);
    }

    [Fact]
    public void TelephoneEvent_SendsTheEventsBothSidesList_AndFallsBackTo0To15OnAMalformedFmtp()
    {
        SdpMediaSection local = Section(
            [0, 101],
            [Map(0, "PCMU", 8000), Map(101, "telephone-event", 8000)],
            [new SdpFmtp { PayloadType = 101, Parameters = "0-15" }]);
        SdpMediaSection narrow = local with { Fmtps = new[] { new SdpFmtp { PayloadType = 101, Parameters = "0-11" } } };
        SdpMediaSection malformed = local with { Fmtps = new[] { new SdpFmtp { PayloadType = 101, Parameters = "15-0,x" } } };

        Assert.Equal(RtpEventSet.Range(0, 11), Create(local, narrow, RtpAudioNegotiationRole.Offerer).SendTelephoneEvent!.Value.Events);
        Assert.Equal(RtpEventSet.Dtmf, Create(local, malformed, RtpAudioNegotiationRole.Offerer).SendTelephoneEvent!.Value.Events);
    }

    [Fact]
    public void TelephoneEvent_TheLocalSectionDoesNotList_IsNotNegotiated()
    {
        SdpMediaSection local = Section([0], [Map(0, "PCMU", 8000)]);
        SdpMediaSection remote = Section([0, 101], [Map(0, "PCMU", 8000), Map(101, "telephone-event", 8000)]);

        RtpAudioMediaMap map = Create(local, remote, RtpAudioNegotiationRole.Answerer);

        Assert.Null(map.SendTelephoneEvent);
        Assert.True(map.ReceiveTelephoneEvents.IsEmpty);
        Assert.Equal(RtpPayloadKind.Unknown, map.Classify(101));
    }

    [Fact]
    public void ComfortNoise_IsReceivedWhenTheLocalSectionListsIt()
    {
        SdpMediaSection both = Section([0, 13], [Map(0, "PCMU", 8000)]);
        SdpMediaSection remoteOnly = Section([0], [Map(0, "PCMU", 8000)]);

        RtpAudioMediaMap map = Create(both, both, RtpAudioNegotiationRole.Answerer);
        Assert.Equal((byte)13, map.ReceiveComfortNoisePayloadType);
        Assert.Equal((byte)13, map.SendComfortNoisePayloadType);
        Assert.Equal(RtpPayloadKind.ComfortNoise, map.Classify(13));

        RtpAudioMediaMap notLocal = Create(remoteOnly, both, RtpAudioNegotiationRole.Answerer);
        Assert.Null(notLocal.ReceiveComfortNoisePayloadType);
        Assert.Null(notLocal.SendComfortNoisePayloadType);
        Assert.Equal(RtpPayloadKind.Unknown, notLocal.Classify(13));
    }

    [Fact]
    public void RemotePacketTime_FallsBackToSessionLevelAttributes()
    {
        SdpMediaSection local = Section([0], [Map(0, "PCMU", 8000)]);
        SdpMediaSection remote = Section([0], [Map(0, "PCMU", 8000)]);
        SdpAttribute[] session = [new SdpAttribute { Name = "ptime", Value = "30" }, new SdpAttribute { Name = "maxptime", Value = "60" }];

        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(local, [], remote, session, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, null, 1, null, out RtpAudioMediaMap? map));
        Assert.Equal(TimeSpan.FromMilliseconds(30), map!.RemotePacketTime);
        Assert.Equal(TimeSpan.FromMilliseconds(60), map.RemoteMaxPacketTime);

        SdpMediaSection mediaLevel = remote with { Attributes = new[] { new SdpAttribute { Name = "ptime", Value = "20" } } };
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(local, [], mediaLevel, session, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, null, 1, null, out map));
        Assert.Equal(TimeSpan.FromMilliseconds(20), map!.RemotePacketTime);

        Assert.Null(Create(local, remote, RtpAudioNegotiationRole.Answerer).RemotePacketTime);
    }

    [Fact]
    public void Version_StaysForTheSameSections_AndMovesWhenAnAuxiliaryFormatChanges()
    {
        SdpMediaSection local = Section(
            [0, 101],
            [Map(0, "PCMU", 8000), Map(101, "telephone-event", 8000)],
            [new SdpFmtp { PayloadType = 101, Parameters = "0-15" }]);
        RtpAudioMediaMap first = Create(local, local, RtpAudioNegotiationRole.Answerer);

        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(local, local, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, "0", 2, first, out RtpAudioMediaMap? same));
        Assert.Equal(1UL, same!.Version);
        Assert.Same(first.ReceiveFormats, same.ReceiveFormats);
        Assert.Same(first.SendFormats, same.SendFormats);

        SdpMediaSection changed = local with { Fmtps = new[] { new SdpFmtp { PayloadType = 101, Parameters = "0-11" } } };
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(local, changed, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, "0", 3, same, out RtpAudioMediaMap? next));
        Assert.Equal(2UL, next!.Version);
        Assert.Equal(2UL, next.ReceiveFormats.Version);
        Assert.Equal(2UL, next.SendFormats.Version);
    }

    [Fact]
    public void NoCommonCodec_IsNotAMap()
    {
        SdpMediaSection local = Section([0], [Map(0, "PCMU", 8000)]);
        SdpMediaSection remote = Section([8], [Map(8, "PCMA", 8000)]);

        Assert.Equal(
            RtpAudioMediaMapStatus.InvalidRtpAudioFormatMap,
            RtpAudioMediaMap.TryCreate(local, remote, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, null, 1, null, out RtpAudioMediaMap? map));
        Assert.Null(map);
    }

    [Fact]
    public void ExtMaps_AreTheAnswers()
    {
        SdpMediaSection offer = Section([0], [Map(0, "PCMU", 8000)]) with
        {
            ExtMaps = new[] { new SdpExtMap { Id = 1, Uri = "urn:ietf:params:rtp-hdrext:ssrc-audio-level" } }
        };
        SdpMediaSection answer = offer with
        {
            ExtMaps = new[] { new SdpExtMap { Id = 4, Uri = "urn:ietf:params:rtp-hdrext:ssrc-audio-level" } }
        };

        Assert.Equal(4, Assert.Single(Create(offer, answer, RtpAudioNegotiationRole.Offerer).ExtMaps.ToArray()).Id);
        Assert.Equal(4, Assert.Single(Create(answer, offer, RtpAudioNegotiationRole.Answerer).ExtMaps.ToArray()).Id);
    }

    private static RtpAudioMediaMap Create(in SdpMediaSection local, in SdpMediaSection remote, RtpAudioNegotiationRole role)
    {
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(local, remote, role, SdpMediaDirection.SendRecv, "0", 1, null, out RtpAudioMediaMap? map));
        return map!;
    }

    private static SdpMediaSection Section(byte[] payloadTypes, SdpRtpMap[] rtpMaps, SdpFmtp[]? fmtps = null) => new()
    {
        Kind = SdpMediaKind.Audio,
        Protocol = "RTP/AVP",
        Port = 4000,
        Direction = SdpMediaDirection.SendRecv,
        PayloadTypes = payloadTypes,
        RtpMaps = rtpMaps,
        Fmtps = fmtps ?? []
    };

    private static SdpRtpMap Map(byte payloadType, string name, int clockRate, int? channels = null) =>
        new() { PayloadType = payloadType, EncodingName = name, ClockRate = clockRate, ChannelCount = channels };
}
