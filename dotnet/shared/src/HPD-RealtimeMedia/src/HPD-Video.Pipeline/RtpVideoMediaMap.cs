#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Media.Rtp.Video.Sdp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Video.Codecs;

namespace HPD.Video.Pipeline;

/// <summary>Classifies <see cref="RtpVideoMediaMap"/> creation results without relying on exception text.</summary>
public enum RtpVideoMediaMapStatus
{
    /// <summary>The map was created.</summary>
    Success = 0,

    /// <summary>A media section is not video.</summary>
    VideoMediaNotFound = 1,

    /// <summary>The two sides share no video format, or one side's payload types are ambiguous.</summary>
    InvalidRtpVideoFormatMap = 2,

    /// <summary>The fmtp of a format cannot be read.</summary>
    InvalidFormatParameters = 3
}

/// <summary>Which side of the offer this side was (RFC 3264).</summary>
public enum RtpVideoNegotiationRole
{
    /// <summary>This side made the offer.</summary>
    Offerer = 0,

    /// <summary>This side answered.</summary>
    Answerer = 1
}

/// <summary>What one side of a video section lists.</summary>
public sealed partial record RtpVideoMediaMapSide
{
    /// <summary>Gets the codecs in the side's order, with their fmtp lines and feedback, RTX formats included.</summary>
    public required IReadOnlyList<RtpCodecParameters> Codecs { get; init; }
}

/// <summary>A payload type this side receives, and what the pipeline needs to read it.</summary>
public sealed record RtpVideoReceiveFormat
{
    /// <summary>Gets the payload type.</summary>
    public required byte PayloadType { get; init; }

    /// <summary>Gets the encoded format.</summary>
    public required EncodedVideoFormat Format { get; init; }

    /// <summary>
    /// Gets a value indicating whether a keyframe must hold its SPS, PPS and IDR (<c>sps-pps-idr-in-keyframe</c> of the
    /// local fmtp). Stored sets are then never added to a frame.
    /// </summary>
    public bool RequiresSpsPpsIdrInKeyFrame { get; init; }

    /// <summary>Gets the peer's <c>sprop-parameter-sets</c> that may be used (RFC 6184 section 8.2.2), header byte first.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> ParameterSets { get; init; } = [];
}

/// <summary>
/// The negotiated codecs of a video section as the pipeline needs them: the formats to receive, the format to send, the
/// limits of the peer and the H.264 parameter sets. It is built from the codecs of both sides, so that SDP, LiveKit and a
/// test can each make one.
/// </summary>
public sealed partial class RtpVideoMediaMap
{
    private const int ClockRate = 90000;

    private readonly Entry[] local;
    private readonly Entry[] remote;
    private readonly RtpCodecParameters[] localRtx;
    private readonly RtpCodecParameters[] remoteRtx;
    private readonly RtpVideoReceiveFormat?[] receive = new RtpVideoReceiveFormat?[128];
    private readonly Entry send;
    private readonly string signature;

    private RtpVideoMediaMap(
        string? mid,
        ulong version,
        ulong mediaGeneration,
        SdpMediaDirection localDirection,
        RtpVideoNegotiationRole role,
        Entry[] local,
        Entry[] remote,
        RtpCodecParameters[] localRtx,
        RtpCodecParameters[] remoteRtx,
        RtpVideoReceiveFormat[] receiveFormats,
        Entry send,
        VideoEncoderLimits peerLimits,
        string signature)
    {
        Mid = mid;
        Version = version;
        MediaGeneration = mediaGeneration;
        LocalDirection = localDirection;
        Role = role;
        this.local = local;
        this.remote = remote;
        this.localRtx = localRtx;
        this.remoteRtx = remoteRtx;
        ReceiveFormats = receiveFormats;
        foreach (RtpVideoReceiveFormat format in receiveFormats)
        {
            receive[format.PayloadType] = format;
        }

        this.send = send;
        PeerLimits = peerLimits;
        this.signature = signature;
    }

    /// <summary>Gets the media identifier of the section, or null.</summary>
    public string? Mid { get; }

    /// <summary>Gets a number that grows when a renegotiation changes the map.</summary>
    public ulong Version { get; }

    /// <summary>Gets the caller's generation of the media.</summary>
    public ulong MediaGeneration { get; }

    /// <summary>Gets the negotiated direction, from this side's point of view.</summary>
    public SdpMediaDirection LocalDirection { get; }

    /// <summary>Gets which side of the offer this side was.</summary>
    public RtpVideoNegotiationRole Role { get; }

    /// <summary>Gets a value indicating whether the direction sends.</summary>
    public bool CanSend => LocalDirection is SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly;

    /// <summary>Gets a value indicating whether the direction receives.</summary>
    public bool CanReceive => LocalDirection is SdpMediaDirection.SendRecv or SdpMediaDirection.RecvOnly;

    /// <summary>Gets the formats this side receives, in the local order.</summary>
    public IReadOnlyList<RtpVideoReceiveFormat> ReceiveFormats { get; }

    /// <summary>Gets the format this side sends.</summary>
    public EncodedVideoFormat SendFormat => send.Format;

    /// <summary>Gets the payload type of <see cref="SendFormat"/>: the peer's number.</summary>
    public byte SendPayloadType => send.Codec.PayloadType;

    /// <summary>Gets the limits the peer declared for what it is sent.</summary>
    public VideoEncoderLimits PeerLimits { get; }

    /// <summary>Looks up a received payload type.</summary>
    public bool TryGetReceiveFormat(byte payloadType, [NotNullWhen(true)] out RtpVideoReceiveFormat? format)
    {
        format = payloadType < receive.Length ? receive[payloadType] : null;
        return format is not null;
    }

    /// <summary>Builds the map from the codecs of both sides.</summary>
    /// <param name="local">This side's section.</param>
    /// <param name="remote">The peer's section.</param>
    /// <param name="localRole">Which side of the offer this side was.</param>
    /// <param name="localDirection">The negotiated direction.</param>
    /// <param name="mid">The media identifier, or null.</param>
    /// <param name="mediaGeneration">The caller's generation of the media.</param>
    /// <param name="previous">The map this one replaces, or null.</param>
    /// <param name="map">The map.</param>
    /// <param name="reason">Why there is none.</param>
    public static RtpVideoMediaMapStatus TryCreate(
        RtpVideoMediaMapSide local,
        RtpVideoMediaMapSide remote,
        RtpVideoNegotiationRole localRole,
        SdpMediaDirection localDirection,
        string? mid,
        ulong mediaGeneration,
        RtpVideoMediaMap? previous,
        out RtpVideoMediaMap? map,
        out string? reason)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        map = null;
        if (!HasVideo(local) || !HasVideo(remote))
        {
            reason = "A media section lists no video codec.";
            return RtpVideoMediaMapStatus.VideoMediaNotFound;
        }

        RtpVideoMediaMapStatus status = ReadSide(local, "local", out List<Entry> localEntries, out reason);
        if (status != RtpVideoMediaMapStatus.Success)
        {
            return status;
        }

        status = ReadSide(remote, "remote", out List<Entry> remoteEntries, out reason);
        if (status != RtpVideoMediaMapStatus.Success)
        {
            return status;
        }

        // The send format: the first of the answer that both sides list (RFC 3264 sections 6.1 and 7), with the peer's number.
        bool answerer = localRole == RtpVideoNegotiationRole.Answerer;
        List<Entry> answer = answerer ? localEntries : remoteEntries;
        List<Entry> offer = answerer ? remoteEntries : localEntries;
        Entry? send = null;
        foreach (Entry candidate in answer)
        {
            if (Find(offer, candidate) is { } other)
            {
                send = answerer ? other : candidate;
                break;
            }
        }

        if (send is null)
        {
            reason = "The two sides share no video format.";
            return RtpVideoMediaMapStatus.InvalidRtpVideoFormatMap;
        }

        var receiveFormats = new RtpVideoReceiveFormat[localEntries.Count];
        for (int i = 0; i < localEntries.Count; i++)
        {
            Entry entry = localEntries[i];
            IReadOnlyList<ReadOnlyMemory<byte>> sets = [];
            Entry? peer = Find(remoteEntries, entry);
            if (entry.Format.Encoding == VideoEncoding.H264 && peer is not null &&
                !VideoSdpParameters.TryReadParameterSets(peer.Codec.SdpFmtpLine, entry.Codec.SdpFmtpLine, out sets))
            {
                reason = $"The sprop-parameter-sets of the remote payload type {peer.Codec.PayloadType} cannot be read.";
                return RtpVideoMediaMapStatus.InvalidFormatParameters;
            }

            receiveFormats[i] = new RtpVideoReceiveFormat
            {
                PayloadType = entry.Codec.PayloadType,
                Format = entry.Format,
                RequiresSpsPpsIdrInKeyFrame = entry.Format.Encoding == VideoEncoding.H264 &&
                    VideoSdpParameters.RequiresSpsPpsIdrInKeyFrame(entry.Codec.SdpFmtpLine),
                ParameterSets = sets
            };
        }

        Entry ours = Find(localEntries, send)!;
        VideoEncoderLimits limits;
        if (send.Format.Encoding == VideoEncoding.Vp8)
        {
            limits = VideoSdpParameters.ReadVp8EncoderLimits(send.Codec.SdpFmtpLine);
        }
        else if (!VideoSdpParameters.TryReadH264EncoderLimits(send.Codec.SdpFmtpLine, ours.Codec.SdpFmtpLine, out limits))
        {
            reason = "The H.264 fmtp of the send format cannot be read.";
            return RtpVideoMediaMapStatus.InvalidFormatParameters;
        }

        string signature = Signature(local, remote);
        ulong version = previous is null ? 1 : previous.Version + 1;
        if (previous is not null && string.Equals(previous.Mid, mid, StringComparison.Ordinal) &&
            previous.LocalDirection == localDirection && previous.Role == localRole &&
            string.Equals(previous.signature, signature, StringComparison.Ordinal))
        {
            version = previous.Version;
        }

        map = new RtpVideoMediaMap(mid, version, mediaGeneration, localDirection, localRole,
            [.. localEntries], [.. remoteEntries], Repairs(local), Repairs(remote), receiveFormats, send, limits, signature);
        reason = null;
        return RtpVideoMediaMapStatus.Success;
    }

    private static bool HasVideo(RtpVideoMediaMapSide side) =>
        side.Codecs.Any(static codec => codec.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase));

    private static RtpCodecParameters[] Repairs(RtpVideoMediaMapSide side) =>
        [.. side.Codecs.Where(static codec => codec.IsRtx && codec.PayloadType <= 127 && codec.ClockRate == ClockRate)];

    // Reads one side: its VP8 and H.264 codecs. Other codecs are left out, and RTX is kept apart.
    private static RtpVideoMediaMapStatus ReadSide(
        RtpVideoMediaMapSide side,
        string name,
        out List<Entry> entries,
        out string? reason)
    {
        entries = [];
        reason = null;
        foreach (RtpCodecParameters codec in side.Codecs)
        {
            VideoEncoding encoding;
            if (codec.MimeType.Equals("video/VP8", StringComparison.OrdinalIgnoreCase))
            {
                encoding = VideoEncoding.Vp8;
            }
            else if (codec.MimeType.Equals("video/H264", StringComparison.OrdinalIgnoreCase))
            {
                encoding = VideoEncoding.H264;
            }
            else
            {
                continue;
            }

            if (codec.PayloadType > 127 || codec.ClockRate != ClockRate ||
                entries.Any(entry => entry.Codec.PayloadType == codec.PayloadType))
            {
                reason = $"The {name} payload type {codec.PayloadType} is listed twice, is out of range or has another clock rate.";
                return RtpVideoMediaMapStatus.InvalidRtpVideoFormatMap;
            }

            H264Parameters? h264 = null;
            if (encoding == VideoEncoding.H264)
            {
                if (!VideoSdpParameters.TryReadH264Parameters(codec.SdpFmtpLine, out H264Parameters parameters))
                {
                    reason = $"The fmtp of the {name} payload type {codec.PayloadType} cannot be read.";
                    return RtpVideoMediaMapStatus.InvalidFormatParameters;
                }

                h264 = parameters;
            }

            entries.Add(new Entry(codec, new EncodedVideoFormat { Encoding = encoding, H264 = h264 }));
        }

        if (entries.Count == 0)
        {
            reason = $"The {name} section lists neither VP8 nor H.264.";
            return RtpVideoMediaMapStatus.InvalidRtpVideoFormatMap;
        }

        return RtpVideoMediaMapStatus.Success;
    }

    // The same format on the other side: the encoding, and for H.264 the profile and the packetization mode (RFC 6184
    // section 8.2.2), preferring the same number.
    private static Entry? Find(List<Entry> entries, Entry wanted)
    {
        Entry? first = null;
        foreach (Entry entry in entries)
        {
            if (entry.Format.Encoding != wanted.Format.Encoding ||
                entry.Format.H264?.Profile != wanted.Format.H264?.Profile ||
                entry.Format.H264?.Mode != wanted.Format.H264?.Mode)
            {
                continue;
            }

            if (entry.Codec.PayloadType == wanted.Codec.PayloadType)
            {
                return entry;
            }

            first ??= entry;
        }

        return first;
    }

    private static string Signature(RtpVideoMediaMapSide local, RtpVideoMediaMapSide remote)
    {
        var text = new System.Text.StringBuilder(256);
        foreach (RtpVideoMediaMapSide side in (ReadOnlySpan<RtpVideoMediaMapSide>)[local, remote])
        {
            foreach (RtpCodecParameters codec in side.Codecs)
            {
                text.Append(System.Globalization.CultureInfo.InvariantCulture, $"{codec.PayloadType} {codec.MimeType} {codec.SdpFmtpLine}");
                foreach (RtpRtcpFeedback feedback in codec.RtcpFeedback)
                {
                    text.Append(' ').Append(feedback.Type).Append('/').Append(feedback.Parameter);
                }

                text.Append('\u001F');
            }

            text.Append('|');
        }

        return text.ToString();
    }

    private sealed record Entry(RtpCodecParameters Codec, EncodedVideoFormat Format);
}
