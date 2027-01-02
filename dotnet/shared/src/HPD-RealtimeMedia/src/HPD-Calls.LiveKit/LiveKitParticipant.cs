using HPD.Video.Pipeline;
using HPD.Video.Codecs;
using HPD.Media.Rtp.Video.Sdp;
using HPD.Media.Rtp.Audio;
using System.Security.Cryptography;
using System.Text;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.LiveKit;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Calls.LiveKit;

/// <summary>
/// A participant of a LiveKit room as the application sees it: identity, name, kind, attributes and metadata. The identity
/// is stable across the participant's reconnects; <see cref="Sid"/> changes when the participant rejoins.
/// </summary>
/// <param name="Identity">The participant's identity.</param>
/// <param name="Sid">The participant's server id for its current membership (<c>PA_…</c>).</param>
/// <param name="Name">The display name, or null when the participant has none.</param>
/// <param name="Kind">What kind of client it is.</param>
/// <param name="Attributes">The participant attributes (for SIP participants, <see cref="LiveKitSipAttributes"/>).</param>
/// <param name="Metadata">The participant metadata, or null when it has none.</param>
public sealed record LiveKitParticipant(
    string Identity,
    string Sid,
    string? Name,
    LiveKitParticipantKind Kind,
    IReadOnlyDictionary<string, string> Attributes,
    string? Metadata)
{
    /// <summary>Creates the application's view of a participant the room client reports.</summary>
    /// <param name="info">The participant as the server described it.</param>
    /// <returns>The participant.</returns>
    public static LiveKitParticipant From(LiveKitParticipantInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return new LiveKitParticipant(
            info.Identity,
            info.Sid,
            string.IsNullOrEmpty(info.Name) ? null : info.Name,
            info.Kind,
            info.Attributes,
            string.IsNullOrEmpty(info.Metadata) ? null : info.Metadata);
    }

    /// <summary>Gets an attribute, or null when the participant does not have it.</summary>
    /// <param name="name">The attribute name.</param>
    /// <returns>The value, or null.</returns>
    public string? Attribute(string name) => Attributes.TryGetValue(name, out string? value) ? value : null;

    /// <summary>Gets whether the identity, name, kind, attributes and metadata of the two are the same.</summary>
    internal bool SameAs(LiveKitParticipant other) =>
        string.Equals(Sid, other.Sid, StringComparison.Ordinal) &&
        string.Equals(Name, other.Name, StringComparison.Ordinal) &&
        string.Equals(Metadata, other.Metadata, StringComparison.Ordinal) &&
        Kind == other.Kind &&
        Attributes.Count == other.Attributes.Count &&
        Attributes.All(entry => other.Attributes.TryGetValue(entry.Key, out string? value) && string.Equals(value, entry.Value, StringComparison.Ordinal));
}

/// <summary>The participant attributes LiveKit SIP sets on a phone participant (livekit/protocol <c>attrs.go</c>).</summary>
public static class LiveKitSipAttributes
{
    /// <summary>The number outside LiveKit: the caller of an inbound call, the called number of an outbound one.</summary>
    public const string PhoneNumber = "sip.phoneNumber";

    /// <summary>The number of the LiveKit SIP trunk the call used.</summary>
    public const string TrunkPhoneNumber = "sip.trunkPhoneNumber";

    /// <summary>The call's status: <c>dialing</c>, <c>ringing</c>, <c>active</c>, <c>hangup</c> or <c>automation</c>.</summary>
    public const string CallStatus = "sip.callStatus";

    /// <summary>The LiveKit SIP call id.</summary>
    public const string CallId = "sip.callID";

    /// <summary>The LiveKit SIP trunk id.</summary>
    public const string TrunkId = "sip.trunkID";

    /// <summary>The host name outside LiveKit SIP.</summary>
    public const string HostName = "sip.hostname";
}

/// <summary>The values of a SIP participant's <c>sip.callStatus</c> attribute (LiveKit SIP <c>pkg/sip/participant.go</c>).</summary>
public static class LiveKitSipCallStatus
{
    /// <summary>An outbound call is being placed.</summary>
    public const string Dialing = "dialing";

    /// <summary>The called phone rings.</summary>
    public const string Ringing = "ringing";

    /// <summary>The call was answered and LiveKit SIP is sending its DTMF digits; it becomes <see cref="Active"/> after them.</summary>
    public const string Automation = "automation";

    /// <summary>The call is answered and its audio flows.</summary>
    public const string Active = "active";

    /// <summary>The call is ending; the participant leaves next.</summary>
    public const string HangUp = "hangup";
}

/// <summary>The media plumbing shared by rooms and calls: offered formats, the SRTP provider, ids and parties.</summary>
internal static class LiveKitMedia
{
    /// <summary>The packet time of published audio.</summary>
    public static readonly TimeSpan PacketTime = TimeSpan.FromMilliseconds(20);

    /// <summary>The PCM format of every LiveKit call's audio endpoints: 48 kHz mono, as the call's Opus track carries it.</summary>
    public static readonly HPD.Audio.Primitives.AudioFormat EndpointFormat = new()
    {
        SampleFormat = HPD.Audio.Primitives.AudioSampleFormat.Pcm16,
        SampleRate = 48000,
        ChannelCount = 1
    };

    /// <summary>The PCM format of the screen's sound: 48 kHz stereo.</summary>
    public static readonly HPD.Audio.Primitives.AudioFormat ScreenEndpointFormat = new()
    {
        SampleFormat = HPD.Audio.Primitives.AudioSampleFormat.Pcm16,
        SampleRate = 48000,
        ChannelCount = 2
    };

    public static bool IsOpus(RtpAudioCodec codec) =>
        codec is not null && codec.RtpMap.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase) && codec.RtpMap.ClockRate == 48000;

    /// <summary>The available Opus codecs of the options, in preference order.</summary>
    public static IReadOnlyList<RtpAudioCodec> AvailableOpus(LiveKitCallOptions options) =>
        [.. options.Codecs.Where(codec => IsOpus(codec) && codec.IsAvailable())];

    /// <summary>The codecs the room's peer connection offers and accepts: the available Opus codecs, with in-band FEC and generic NACK.</summary>
    public static RtpCodecCapability[] Capabilities(IReadOnlyList<RtpAudioCodec> opus)
    {
        var codecs = new RtpCodecCapability[opus.Count];
        for (int i = 0; i < opus.Count; i++)
        {
            RtpAudioCodec codec = opus[i];
            string parameters = codec.FmtpParameters ?? "minptime=10;useinbandfec=1";
            if (!parameters.Contains("useinbandfec", StringComparison.OrdinalIgnoreCase))
            {
                parameters += ";useinbandfec=1";
            }

            codecs[i] = new RtpCodecCapability
            {
                Kind = RtpMediaKind.Audio,
                MimeType = "audio/" + codec.RtpMap.EncodingName,
                ClockRate = codec.RtpMap.ClockRate,
                Channels = codec.RtpMap.ChannelCount ?? 0,
                SdpFmtpLine = parameters,
                RtcpFeedback = [RtpRtcpFeedback.Nack],
                PayloadType = codec.RtpMap.PayloadType
            };
        }

        return codecs;
    }

    /// <summary>Received pictures smaller than this in either direction are a server's blank frames, and dropped.</summary>
    public const int MinimumPictureSide = 16;

    /// <summary>The call's video options when they have a codec that runs here; null leaves the call without video.</summary>
    public static RtpVideoOptions? VideoOf(LiveKitCallOptions options) =>
        options.Video is { Codecs.Capabilities.Count: > 0 } video ? video : null;

    /// <summary>What calls with these options carry.</summary>
    public static CallMediaKinds KindsOf(LiveKitCallOptions options) =>
        VideoOf(options) is null ? CallMediaKinds.Audio : CallMediaKinds.Audio | CallMediaKinds.Video;

    /// <summary>The video codecs the room's peer connection offers and accepts, in the order that a camera or a screen tries them.</summary>
    public static List<RtpCodecCapability> VideoCapabilities(RtpVideoOptions video, bool screen)
    {
        var codecs = new List<RtpCodecCapability>();
        foreach (VideoCodecCapability capability in video.CapabilitiesInOrder(screen))
        {
            foreach (SdpMediaFormat format in VideoSdpCapabilities.CreateFormats([capability], 96))
            {
                codecs.Add(new RtpCodecCapability
                {
                    Kind = RtpMediaKind.Video,
                    MimeType = "video/" + format.RtpMap.EncodingName,
                    ClockRate = format.RtpMap.ClockRate,
                    SdpFmtpLine = format.Fmtp,
                    CanEncode = capability.CanEncode,
                    CanDecode = capability.CanDecode,
                    RtcpFeedback = [.. format.RtcpFeedback.ToArray().Select(item => new RtpRtcpFeedback(item.Type, string.IsNullOrEmpty(item.Parameters) ? null : item.Parameters))]
                });
            }
        }

        return codecs;
    }

    /// <summary>The media map of a transceiver's latest audio negotiation (RFC 3264 section 6.1: receive with the local section, send with the remote one).</summary>
    public static RtpAudioMediaMap CreateAudioMap(WebRtcTransceiver transceiver)
    {
        if (transceiver.Negotiation is not { } negotiated ||
            RtpAudioMediaMap.TryCreate(
                RtpAudioMediaMapSide.FromSdp(negotiated.LocalSection),
                RtpAudioMediaMapSide.FromSdp(negotiated.RemoteSection),
                negotiated.LocalRole == WebRtcNegotiationRole.Answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
                negotiated.Direction,
                transceiver.Mid,
                negotiated.Generation,
                null,
                out RtpAudioMediaMap? created) != RtpAudioMediaMapStatus.Success ||
            created is null)
        {
            throw new CallException(CallFailure.NoCommonCodec, $"The negotiated audio of m-line {transceiver.Mid} has no usable codec.");
        }

        return created;
    }

    /// <summary>The video map of a transceiver's latest negotiation, or null when it has none that can be used.</summary>
    public static RtpVideoMediaMap? CreateVideoMap(WebRtcTransceiver transceiver, RtpVideoMediaMap? previous) =>
        transceiver.Negotiation is not { } negotiated
            ? null
            : RtpVideoChannel.CreateMediaMap(
                negotiated.LocalSection,
                negotiated.RemoteSection,
                negotiated.LocalRole == WebRtcNegotiationRole.Answerer,
                negotiated.Direction,
                transceiver.Mid,
                negotiated.Generation,
                previous);

    /// <summary>The call id of a participant's call: <c>lk:{room}:{identity}</c>, stable across their rejoins and this side's.</summary>
    public static string CallId(string room, string identity) => "lk:" + room + ":" + identity;

    /// <summary>
    /// The client track id of a call's track: the call id when it is a valid <c>a=msid</c> token (1-256 visible ASCII
    /// characters), else <c>lk-</c> and 32 hex digits of its SHA-256, so it stays stable for the call.
    /// </summary>
    public static string TrackCid(string callId)
    {
        if (callId.Length is > 0 and <= 256 && callId.All(c => c > ' ' && c <= '~'))
        {
            return callId;
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(callId));
        return "lk-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>The track name of a call's track: <c>hpd:{identity}</c>.</summary>
    public static string TrackName(string identity) => "hpd:" + identity;

    /// <summary>The caller of a participant's call.</summary>
    public static CallParty From(LiveKitParticipant participant) => new()
    {
        UserId = participant.Identity,
        DisplayName = participant.Name,
        Number = participant.Kind == LiveKitParticipantKind.Sip ? E164(participant.Attribute(LiveKitSipAttributes.PhoneNumber)) : null
    };

    /// <summary>The called party of a participant's call: this side in the room, and the trunk's number for a SIP participant.</summary>
    public static CallParty To(LiveKitParticipant participant, string localIdentity, string room) => new()
    {
        UserId = localIdentity,
        Uri = "livekit:" + room,
        Number = participant.Kind == LiveKitParticipantKind.Sip ? E164(participant.Attribute(LiveKitSipAttributes.TrunkPhoneNumber)) : null
    };

    /// <summary>A telephone number in E.164 with a plus, or null when the text is not one.</summary>
    internal static string? E164(string? text) =>
        !string.IsNullOrWhiteSpace(text) && PhoneNumber.TryParse(text, out PhoneNumber? number) &&
        number.TryFormat(PhoneNumberFormat.E164WithPlus, null, out string? e164)
            ? e164
            : null;

    /// <summary>SRTP from this library's implementation (RFC 3711, RFC 7714) for the room's peer connection.</summary>
    public sealed class SrtpProtectors : IWebRtcPacketProtectorFactoryProvider
    {
        public static readonly SrtpProtectors Instance = new();

        public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize) =>
            new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions { ReplayWindowSize = replayWindowSize });
    }
}
