#nullable enable

using HPD.Audio.Codecs;
using HPD.Media.Rtp.Audio;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;

namespace HPD.Audio.Rtp;

/// <summary>
/// Classifies <see cref="RtpAudioMediaMap"/> creation results without relying on exception text.
/// </summary>
public enum RtpAudioMediaMapStatus
{
    /// <summary>The map was created.</summary>
    Success = 0,

    /// <summary>A media section is not audio.</summary>
    AudioMediaNotFound = 1,

    /// <summary>The sections share no audio codec, or a section could not produce an RTP audio payload map.</summary>
    InvalidRtpAudioFormatMap = 2
}

/// <summary>Which side of the offer/answer exchange the local peer took.</summary>
public enum RtpAudioNegotiationRole
{
    /// <summary>The local section is the offer and the remote section the answer.</summary>
    Offerer = 0,

    /// <summary>The local section is the answer to the remote section, the offer.</summary>
    Answerer = 1
}

/// <summary>What an inbound RTP payload type carries, as <see cref="RtpAudioMediaMap.Classify"/> reports it.</summary>
public enum RtpPayloadKind
{
    /// <summary>A payload type the map does not receive: RED, stray video, an unnegotiated event payload type.</summary>
    Unknown = 0,

    /// <summary>An audio codec of <see cref="RtpAudioMediaMap.ReceiveFormats"/>.</summary>
    Audio = 1,

    /// <summary>RFC 4733 telephone events of <see cref="RtpAudioMediaMap.ReceiveTelephoneEvents"/>.</summary>
    TelephoneEvent = 2,

    /// <summary>RFC 3389 comfort noise.</summary>
    ComfortNoise = 3
}

/// <summary>A negotiated RFC 4733 telephone-event payload type.</summary>
/// <param name="PayloadType">The RTP payload type.</param>
/// <param name="ClockRate">The RTP clock rate from its rtpmap, which event durations count in.</param>
/// <param name="Events">The events it carries (its fmtp; 0-15 when absent or malformed).</param>
public readonly record struct RtpTelephoneEventFormat(byte PayloadType, int ClockRate, RtpEventSet Events);

/// <summary>
/// Represents the negotiated audio media of one offer/answer exchange: which m-line carries
/// audio, the RTP payload maps to receive and send with, the auxiliary payload types (telephone
/// events and comfort noise), the local direction, and the RTP header extensions.
/// </summary>
/// <remarks>
/// <para>
/// Both sections take part (RFC 3264 section 6.1). The receive side uses the local section, where
/// the local peer declared what it receives, unioned with the remote section's payload type
/// numbers for the same codecs, so a peer that answers with other numbers than were offered still
/// decodes (offered and answered numbers are both accepted). When one number means different
/// codecs in the two sections, the local meaning wins for receiving. The send side uses the remote
/// section's numbers and parameters, restricted to codecs the local section also lists.
/// </para>
/// <para>
/// The primary codec is the first codec of the answer that both sections list: both peers send it
/// (RFC 3264 sections 6.1 and 7), so it sets the outbound encoder and the decoded inbound format.
/// </para>
/// <para>
/// <see cref="Version"/> changes only when the negotiated audio changes: payload types, codecs,
/// fmtp, packet time, header extensions, direction, or the m-line itself, in either section. A
/// renegotiation that keeps all of these, such as an ICE restart, reuses the previous
/// <see cref="ReceiveFormats"/> and <see cref="SendFormats"/> instances, so packetizers and
/// depacketizers need no map swap and drop no in-flight RTP.
/// </para>
/// <para>The map is immutable and safe to share between threads.</para>
/// </remarks>
public sealed partial class RtpAudioMediaMap
{
    private const int PayloadTypeCount = 128;

    private readonly RtpPayloadKind[] kinds;
    private readonly RtpTelephoneEventFormat[] receiveTelephoneEvents;
    private readonly int[] telephoneEventClockRates;
    private readonly RtpAudioFormatBinding[] receiveBindings;

    private RtpAudioMediaMap(
        string? mid,
        ulong version,
        ulong mediaGeneration,
        Formats formats,
        SdpMediaDirection localDirection,
        RtpAudioNegotiationRole role,
        SdpMediaSection localMedia,
        SdpMediaSection remoteMedia)
    {
        Mid = mid;
        Version = version;
        MediaGeneration = mediaGeneration;
        ReceiveFormats = formats.Receive;
        SendFormats = formats.Send;
        PrimaryFormat = formats.Primary;
        PrimarySendPayloadType = formats.PrimarySendPayloadType;
        receiveTelephoneEvents = formats.ReceiveTelephoneEvents;
        SendTelephoneEvent = formats.SendTelephoneEvent;
        ReceiveComfortNoisePayloadType = formats.ReceiveComfortNoise;
        SendComfortNoisePayloadType = formats.SendComfortNoise;
        RemotePacketTime = formats.RemotePacketTime;
        RemoteMaxPacketTime = formats.RemoteMaxPacketTime;
        kinds = formats.Kinds;
        telephoneEventClockRates = formats.TelephoneEventClockRates;
        receiveBindings = formats.ReceiveBindings;
        LocalDirection = localDirection;
        Role = role;
        LocalMedia = localMedia;
        RemoteMedia = remoteMedia;
        Signature = formats.Signature;
    }

    /// <summary>Gets the media identifier of the audio m-line.</summary>
    public string? Mid { get; }

    /// <summary>Gets the map version. It starts at 1 and increases only when the negotiated audio changes.</summary>
    public ulong Version { get; }

    /// <summary>Gets the media generation this map was created from.</summary>
    public ulong MediaGeneration { get; }

    /// <summary>
    /// Gets the payload map inbound audio is decoded with: the local section's codecs plus the remote
    /// section's numbers for the same codecs. Its version equals <see cref="Version"/>.
    /// </summary>
    public RtpAudioFormatMap ReceiveFormats { get; }

    /// <summary>
    /// Gets the payload map outbound audio is sent with: the remote section's numbers and parameters for
    /// the codecs both sections list. Its version equals <see cref="Version"/>.
    /// </summary>
    public RtpAudioFormatMap SendFormats { get; }

    /// <summary>
    /// Gets the primary codec, in <see cref="ReceiveFormats"/> numbering: the first codec of the answer that
    /// both sections list. Decoded inbound audio has its sample rate and channel count.
    /// </summary>
    public RtpAudioFormatBinding PrimaryFormat { get; }

    /// <summary>Gets the payload type, in <see cref="SendFormats"/> numbering, that carries the primary codec outbound.</summary>
    public byte PrimarySendPayloadType { get; }

    /// <summary>
    /// Gets the telephone-event payload types inbound events may use: the local section's, plus the remote
    /// section's numbers for the same clock rates.
    /// </summary>
    public ReadOnlyMemory<RtpTelephoneEventFormat> ReceiveTelephoneEvents => receiveTelephoneEvents;

    /// <summary>
    /// Gets the telephone-event payload type to send events with, in the remote section's numbering and with the
    /// events both sections list: the one whose clock rate equals the primary codec's, else the first; null when
    /// the sections do not both list telephone-event.
    /// </summary>
    public RtpTelephoneEventFormat? SendTelephoneEvent { get; }

    /// <summary>Gets the local section's comfort-noise payload type, or null when it lists none.</summary>
    public byte? ReceiveComfortNoisePayloadType { get; }

    /// <summary>
    /// Gets the comfort-noise payload type to send with, in the remote section's numbering: one whose clock rate
    /// equals the primary codec's, when both sections list comfort noise; else null.
    /// </summary>
    public byte? SendComfortNoisePayloadType { get; }

    /// <summary>Gets the remote section's <c>a=ptime</c> (with session-level fallback), or null when it states none.</summary>
    public TimeSpan? RemotePacketTime { get; }

    /// <summary>Gets the remote section's <c>a=maxptime</c> (with session-level fallback), or null when it states none.</summary>
    public TimeSpan? RemoteMaxPacketTime { get; }

    /// <summary>Gets the direction from the local peer's point of view.</summary>
    public SdpMediaDirection LocalDirection { get; }

    /// <summary>Gets which side of the exchange the local peer took.</summary>
    public RtpAudioNegotiationRole Role { get; }

    /// <summary>Gets a value indicating whether the local peer may send audio.</summary>
    public bool CanSend => LocalDirection is SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly;

    /// <summary>Gets a value indicating whether the local peer may receive audio.</summary>
    public bool CanReceive => LocalDirection is SdpMediaDirection.SendRecv or SdpMediaDirection.RecvOnly;

    /// <summary>Gets the negotiated RTP header extensions: the answer's.</summary>
    public ReadOnlyMemory<SdpExtMap> ExtMaps => Role == RtpAudioNegotiationRole.Answerer ? LocalMedia.ExtMaps : RemoteMedia.ExtMaps;

    /// <summary>Gets the local audio media section the map was built from.</summary>
    public SdpMediaSection LocalMedia { get; }

    /// <summary>Gets the remote audio media section the map was built from.</summary>
    public SdpMediaSection RemoteMedia { get; }

    private string Signature { get; }

    /// <summary>
    /// Classifies an inbound payload type: audio, telephone event, comfort noise, or unknown. A table lookup that
    /// does not allocate.
    /// </summary>
    public RtpPayloadKind Classify(byte payloadType) =>
        payloadType < PayloadTypeCount ? kinds[payloadType] : RtpPayloadKind.Unknown;

    /// <summary>Gets the RTP clock rate of a receive telephone-event payload type.</summary>
    /// <returns>False when <paramref name="payloadType"/> is not one of <see cref="ReceiveTelephoneEvents"/>.</returns>
    public bool TryGetTelephoneEventClockRate(byte payloadType, out int clockRate)
    {
        clockRate = payloadType < PayloadTypeCount ? telephoneEventClockRates[payloadType] : 0;
        return clockRate > 0;
    }

    /// <summary>
    /// Attempts to create the audio media map for one negotiated audio m-line, without session-level attributes.
    /// </summary>
    /// <param name="local">The local audio media section: the offer when <paramref name="localRole"/> is the offerer, else the answer.</param>
    /// <param name="remote">The remote audio media section.</param>
    /// <param name="localRole">Which side of the exchange the local peer took.</param>
    /// <param name="localDirection">The direction from the local peer's point of view: the answer's direction for the answerer, reversed for the offerer.</param>
    /// <param name="mid">The media identifier of the m-line, or null.</param>
    /// <param name="mediaGeneration">The offer/answer exchange the sections come from; it increases with each exchange.</param>
    /// <param name="previous">The map of the previous exchange, or null for the first one.</param>
    /// <param name="map">The created map on success.</param>
    public static RtpAudioMediaMapStatus TryCreate(
        in SdpMediaSection local,
        in SdpMediaSection remote,
        RtpAudioNegotiationRole localRole,
        SdpMediaDirection localDirection,
        string? mid,
        ulong mediaGeneration,
        RtpAudioMediaMap? previous,
        out RtpAudioMediaMap? map) =>
        TryCreate(local, ReadOnlySpan<SdpAttribute>.Empty, remote, ReadOnlySpan<SdpAttribute>.Empty, localRole, localDirection, mid, mediaGeneration, previous, out map);

    /// <summary>
    /// Attempts to create the audio media map for one negotiated audio m-line of two descriptions whose
    /// session-level <c>a=ptime</c> and <c>a=maxptime</c> apply to sections that state none.
    /// </summary>
    /// <param name="local">The local audio media section: the offer when <paramref name="localRole"/> is the offerer, else the answer.</param>
    /// <param name="localSessionAttributes">The local description's session-level attributes.</param>
    /// <param name="remote">The remote audio media section.</param>
    /// <param name="remoteSessionAttributes">The remote description's session-level attributes.</param>
    /// <param name="localRole">Which side of the exchange the local peer took.</param>
    /// <param name="localDirection">The direction from the local peer's point of view: the answer's direction for the answerer, reversed for the offerer.</param>
    /// <param name="mid">The media identifier of the m-line, or null.</param>
    /// <param name="mediaGeneration">The offer/answer exchange the sections come from; it increases with each exchange.</param>
    /// <param name="previous">The map of the previous exchange, or null for the first one.</param>
    /// <param name="map">The created map on success.</param>
    public static RtpAudioMediaMapStatus TryCreate(
        in SdpMediaSection local,
        ReadOnlySpan<SdpAttribute> localSessionAttributes,
        in SdpMediaSection remote,
        ReadOnlySpan<SdpAttribute> remoteSessionAttributes,
        RtpAudioNegotiationRole localRole,
        SdpMediaDirection localDirection,
        string? mid,
        ulong mediaGeneration,
        RtpAudioMediaMap? previous,
        out RtpAudioMediaMap? map)
    {
        map = null;
        if (local.Kind != SdpMediaKind.Audio || remote.Kind != SdpMediaKind.Audio)
        {
            return RtpAudioMediaMapStatus.AudioMediaNotFound;
        }

        ulong version = previous is null ? 1 : previous.Version + 1;
        if (!TryBuildFormats(local, localSessionAttributes, remote, remoteSessionAttributes, localRole, version, out Formats? formats))
        {
            return RtpAudioMediaMapStatus.InvalidRtpAudioFormatMap;
        }

        if (previous is not null &&
            string.Equals(previous.Mid, mid, StringComparison.Ordinal) &&
            previous.LocalDirection == localDirection &&
            previous.Role == localRole &&
            string.Equals(previous.Signature, formats.Signature, StringComparison.Ordinal))
        {
            // Nothing negotiated changed: keep the version and the format map instances.
            formats = formats with { Receive = previous.ReceiveFormats, Send = previous.SendFormats };
            map = new RtpAudioMediaMap(mid, previous.Version, mediaGeneration, formats, localDirection, localRole, local, remote);
            return RtpAudioMediaMapStatus.Success;
        }

        map = new RtpAudioMediaMap(mid, version, mediaGeneration, formats, localDirection, localRole, local, remote);
        return RtpAudioMediaMapStatus.Success;
    }

    /// <summary>Gets whether <see cref="ReceiveFormats"/> carries a codec under any payload type.</summary>
    internal bool ReceivesCodec(in EncodedAudioFormat codec) => TryFindReceiveCodec(codec, out _);

    /// <summary>Finds the first <see cref="ReceiveFormats"/> binding of a codec.</summary>
    internal bool TryFindReceiveCodec(in EncodedAudioFormat codec, out RtpAudioFormatBinding binding)
    {
        foreach (RtpAudioFormatBinding candidate in receiveBindings)
        {
            if (SameCodec(candidate.EncodedFormat, codec))
            {
                binding = candidate;
                return true;
            }
        }

        binding = default;
        return false;
    }

    /// <summary>Gets whether two encoded formats are the same codec: encoding, sample rate, channels, and RTP clock rate.</summary>
    internal static bool SameCodec(in EncodedAudioFormat left, in EncodedAudioFormat right) =>
        left.Encoding == right.Encoding &&
        left.SampleRate == right.SampleRate &&
        left.ChannelCount == right.ChannelCount &&
        (left.RtpClockRate ?? left.SampleRate) == (right.RtpClockRate ?? right.SampleRate);

    private static bool TryBuildFormats(
        in SdpMediaSection local,
        ReadOnlySpan<SdpAttribute> localSessionAttributes,
        in SdpMediaSection remote,
        ReadOnlySpan<SdpAttribute> remoteSessionAttributes,
        RtpAudioNegotiationRole role,
        ulong version,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Formats? formats)
    {
        formats = null;
        if (!SdpRtpAudioFormatMapBuilder.TryBuild(local, localSessionAttributes, version, out RtpAudioFormatMap localCodecs) ||
            !SdpRtpAudioFormatMapBuilder.TryBuild(remote, remoteSessionAttributes, version, out RtpAudioFormatMap remoteCodecs))
        {
            return false;
        }

        List<RtpAudioFormatBinding> localBindings = Bindings(local, localCodecs);
        List<RtpAudioFormatBinding> remoteBindings = Bindings(remote, remoteCodecs);
        IReadOnlyList<SdpRtpAudioAuxiliaryFormat> localAux = SdpRtpAudioFormatMapBuilder.ReadAuxiliaryFormats(local);
        IReadOnlyList<SdpRtpAudioAuxiliaryFormat> remoteAux = SdpRtpAudioFormatMapBuilder.ReadAuxiliaryFormats(remote);

        // Receive: the local section, where the local meaning of a number always wins.
        var kinds = new RtpPayloadKind[PayloadTypeCount];
        var clockRates = new int[PayloadTypeCount];
        var receive = new List<RtpAudioFormatBinding>(localBindings.Count + remoteBindings.Count);
        foreach (RtpAudioFormatBinding binding in localBindings)
        {
            receive.Add(binding);
            kinds[binding.PayloadType] = RtpPayloadKind.Audio;
        }

        var receiveEvents = new List<RtpTelephoneEventFormat>();
        byte? receiveComfortNoise = null;
        foreach (SdpRtpAudioAuxiliaryFormat aux in localAux)
        {
            if (kinds[aux.PayloadType] != RtpPayloadKind.Unknown)
            {
                continue;
            }

            if (aux.Kind == SdpRtpAudioAuxiliaryKind.TelephoneEvent)
            {
                receiveEvents.Add(new RtpTelephoneEventFormat(aux.PayloadType, aux.ClockRate, aux.Events));
                kinds[aux.PayloadType] = RtpPayloadKind.TelephoneEvent;
                clockRates[aux.PayloadType] = aux.ClockRate;
            }
            else
            {
                receiveComfortNoise ??= aux.PayloadType;
                kinds[aux.PayloadType] = RtpPayloadKind.ComfortNoise;
            }
        }

        // ... plus the remote section's numbers for the same codecs and clock rates, where they are free.
        foreach (RtpAudioFormatBinding remoteBinding in remoteBindings)
        {
            if (kinds[remoteBinding.PayloadType] != RtpPayloadKind.Unknown ||
                !TryFindCodec(localBindings, remoteBinding.EncodedFormat, out RtpAudioFormatBinding localBinding))
            {
                continue;
            }

            receive.Add(localBinding with { PayloadType = remoteBinding.PayloadType });
            kinds[remoteBinding.PayloadType] = RtpPayloadKind.Audio;
        }

        foreach (SdpRtpAudioAuxiliaryFormat aux in remoteAux)
        {
            if (kinds[aux.PayloadType] != RtpPayloadKind.Unknown)
            {
                continue;
            }

            if (aux.Kind == SdpRtpAudioAuxiliaryKind.TelephoneEvent &&
                TryFindTelephoneEvent(localAux, aux.ClockRate, out SdpRtpAudioAuxiliaryFormat localEvent))
            {
                receiveEvents.Add(new RtpTelephoneEventFormat(aux.PayloadType, aux.ClockRate, localEvent.Events));
                kinds[aux.PayloadType] = RtpPayloadKind.TelephoneEvent;
                clockRates[aux.PayloadType] = aux.ClockRate;
            }
            else if (aux.Kind == SdpRtpAudioAuxiliaryKind.ComfortNoise && receiveComfortNoise is not null)
            {
                kinds[aux.PayloadType] = RtpPayloadKind.ComfortNoise;
            }
        }

        // Send: the remote section's numbers and parameters for codecs the local section lists too.
        var send = new List<RtpAudioFormatBinding>(remoteBindings.Count);
        foreach (RtpAudioFormatBinding remoteBinding in remoteBindings)
        {
            if (TryFindCodec(localBindings, remoteBinding.EncodedFormat, out _))
            {
                send.Add(remoteBinding);
            }
        }

        if (send.Count == 0)
        {
            return false;
        }

        // The primary codec: the first of the answer both sections list (RFC 3264 sections 6.1 and 7).
        List<RtpAudioFormatBinding> answer = role == RtpAudioNegotiationRole.Answerer ? localBindings : remoteBindings;
        List<RtpAudioFormatBinding> other = role == RtpAudioNegotiationRole.Answerer ? remoteBindings : localBindings;
        RtpAudioFormatBinding? primaryCodec = null;
        foreach (RtpAudioFormatBinding candidate in answer)
        {
            if (TryFindCodec(other, candidate.EncodedFormat, out _))
            {
                primaryCodec = candidate;
                break;
            }
        }

        if (primaryCodec is not { } chosen ||
            !TryFindCodec(localBindings, chosen.EncodedFormat, out RtpAudioFormatBinding primary) ||
            !TryFindSendPayloadType(send, chosen, out byte primarySendPayloadType))
        {
            return false;
        }

        int primaryClock = primary.EncodedFormat.RtpClockRate ?? primary.EncodedFormat.SampleRate;
        RtpTelephoneEventFormat? sendEvent = SelectSendTelephoneEvent(localAux, remoteAux, primaryClock);
        byte? sendComfortNoise = null;
        if (receiveComfortNoise is not null)
        {
            foreach (SdpRtpAudioAuxiliaryFormat aux in remoteAux)
            {
                if (aux.Kind == SdpRtpAudioAuxiliaryKind.ComfortNoise && aux.ClockRate == primaryClock)
                {
                    sendComfortNoise = aux.PayloadType;
                    break;
                }
            }
        }

        TimeSpan? remotePacketTime = SdpMediaAttributes.TryGetPacketTime(remote, remoteSessionAttributes, out TimeSpan ptime) ? ptime : null;
        TimeSpan? remoteMaxPacketTime = SdpMediaAttributes.TryGetMaxPacketTime(remote, remoteSessionAttributes, out TimeSpan maxptime) ? maxptime : null;
        TimeSpan? localPacketTime = SdpMediaAttributes.TryGetPacketTime(local, localSessionAttributes, out TimeSpan localPtime) ? localPtime : null;
        TimeSpan? localMaxPacketTime = SdpMediaAttributes.TryGetMaxPacketTime(local, localSessionAttributes, out TimeSpan localMaxptime) ? localMaxptime : null;

        formats = new Formats
        {
            Receive = new RtpAudioFormatMap(version, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(receive)),
            ReceiveBindings = receive.ToArray(),
            Send = new RtpAudioFormatMap(version, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(send)),
            Primary = primary,
            PrimarySendPayloadType = primarySendPayloadType,
            ReceiveTelephoneEvents = receiveEvents.ToArray(),
            SendTelephoneEvent = sendEvent,
            ReceiveComfortNoise = receiveComfortNoise,
            SendComfortNoise = sendComfortNoise,
            RemotePacketTime = remotePacketTime,
            RemoteMaxPacketTime = remoteMaxPacketTime,
            Kinds = kinds,
            TelephoneEventClockRates = clockRates,
            Signature = CreateSignature(local, remote, localPacketTime, localMaxPacketTime, remotePacketTime, remoteMaxPacketTime)
        };
        return true;
    }

    private static List<RtpAudioFormatBinding> Bindings(in SdpMediaSection media, RtpAudioFormatMap map)
    {
        var bindings = new List<RtpAudioFormatBinding>(media.PayloadTypes.Length);
        foreach (byte payloadType in media.PayloadTypes.Span)
        {
            if (map.TryGetFormat(payloadType, out RtpAudioFormatBinding binding) && !Contains(bindings, payloadType))
            {
                bindings.Add(binding);
            }
        }

        return bindings;
    }

    private static bool Contains(List<RtpAudioFormatBinding> bindings, byte payloadType)
    {
        foreach (RtpAudioFormatBinding binding in bindings)
        {
            if (binding.PayloadType == payloadType)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryFindCodec(List<RtpAudioFormatBinding> bindings, in EncodedAudioFormat format, out RtpAudioFormatBinding match)
    {
        foreach (RtpAudioFormatBinding candidate in bindings)
        {
            if (SameCodec(candidate.EncodedFormat, format))
            {
                match = candidate;
                return true;
            }
        }

        match = default;
        return false;
    }

    // The send number for a codec: the chosen number itself when the remote uses it for that codec,
    // else the remote's first number for the codec.
    private static bool TryFindSendPayloadType(List<RtpAudioFormatBinding> send, in RtpAudioFormatBinding codec, out byte payloadType)
    {
        foreach (RtpAudioFormatBinding candidate in send)
        {
            if (candidate.PayloadType == codec.PayloadType && SameCodec(candidate.EncodedFormat, codec.EncodedFormat))
            {
                payloadType = candidate.PayloadType;
                return true;
            }
        }

        if (TryFindCodec(send, codec.EncodedFormat, out RtpAudioFormatBinding match))
        {
            payloadType = match.PayloadType;
            return true;
        }

        payloadType = 0;
        return false;
    }

    private static bool TryFindTelephoneEvent(IReadOnlyList<SdpRtpAudioAuxiliaryFormat> formats, int clockRate, out SdpRtpAudioAuxiliaryFormat match)
    {
        foreach (SdpRtpAudioAuxiliaryFormat candidate in formats)
        {
            if (candidate.Kind == SdpRtpAudioAuxiliaryKind.TelephoneEvent && candidate.ClockRate == clockRate)
            {
                match = candidate;
                return true;
            }
        }

        match = default;
        return false;
    }

    // RFC 4733 events go out on a remote telephone-event payload type whose clock the local section also
    // lists, preferring the primary codec's clock (pjmedia sdp_neg.c:1715-1780 keeps clock matches).
    private static RtpTelephoneEventFormat? SelectSendTelephoneEvent(
        IReadOnlyList<SdpRtpAudioAuxiliaryFormat> localAux,
        IReadOnlyList<SdpRtpAudioAuxiliaryFormat> remoteAux,
        int primaryClock)
    {
        RtpTelephoneEventFormat? first = null;
        foreach (SdpRtpAudioAuxiliaryFormat remote in remoteAux)
        {
            if (remote.Kind != SdpRtpAudioAuxiliaryKind.TelephoneEvent ||
                !TryFindTelephoneEvent(localAux, remote.ClockRate, out SdpRtpAudioAuxiliaryFormat local))
            {
                continue;
            }

            RtpEventSet events = remote.Events.Intersect(local.Events);
            if (events.IsEmpty)
            {
                continue;
            }

            var format = new RtpTelephoneEventFormat(remote.PayloadType, remote.ClockRate, events);
            if (remote.ClockRate == primaryClock)
            {
                return format;
            }

            first ??= format;
        }

        return first;
    }

    // Everything negotiated that the map depends on, in a canonical text form, so two exchanges can
    // be compared without keeping their parameter objects.
    private static string CreateSignature(
        in SdpMediaSection local,
        in SdpMediaSection remote,
        TimeSpan? localPacketTime,
        TimeSpan? localMaxPacketTime,
        TimeSpan? remotePacketTime,
        TimeSpan? remoteMaxPacketTime)
    {
        var text = new System.Text.StringBuilder(256);
        AppendSection(text, local, localPacketTime, localMaxPacketTime);
        text.Append('|');
        AppendSection(text, remote, remotePacketTime, remoteMaxPacketTime);
        return text.ToString();
    }

    private static void AppendSection(System.Text.StringBuilder text, in SdpMediaSection media, TimeSpan? packetTime, TimeSpan? maxPacketTime)
    {
        System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;
        foreach (byte payloadType in media.PayloadTypes.Span)
        {
            text.Append(payloadType.ToString(invariant)).Append(',');
        }

        text.Append(';');
        foreach (SdpRtpMap rtpMap in media.RtpMaps.Span)
        {
            text.Append(rtpMap.PayloadType.ToString(invariant)).Append(' ')
                .Append(rtpMap.EncodingName.ToUpperInvariant()).Append('/')
                .Append(rtpMap.ClockRate.ToString(invariant)).Append('/')
                .Append((rtpMap.ChannelCount ?? 0).ToString(invariant)).Append(',');
        }

        text.Append(';');
        foreach (SdpFmtp fmtp in media.Fmtps.Span)
        {
            text.Append(fmtp.PayloadType.ToString(invariant)).Append(' ').Append(fmtp.Parameters).Append('\u001F');
        }

        text.Append(';');
        foreach (SdpExtMap extMap in media.ExtMaps.Span)
        {
            text.Append(extMap.Id.ToString(invariant)).Append(' ').Append(extMap.Uri).Append(' ').Append(extMap.Direction).Append('\u001F');
        }

        text.Append(';')
            .Append((packetTime?.Ticks ?? 0).ToString(invariant)).Append(',')
            .Append((maxPacketTime?.Ticks ?? 0).ToString(invariant));
    }

    private sealed record Formats
    {
        public required RtpAudioFormatMap Receive { get; init; }

        public required RtpAudioFormatMap Send { get; init; }

        public required RtpAudioFormatBinding[] ReceiveBindings { get; init; }

        public required RtpAudioFormatBinding Primary { get; init; }

        public required byte PrimarySendPayloadType { get; init; }

        public required RtpTelephoneEventFormat[] ReceiveTelephoneEvents { get; init; }

        public required RtpTelephoneEventFormat? SendTelephoneEvent { get; init; }

        public required byte? ReceiveComfortNoise { get; init; }

        public required byte? SendComfortNoise { get; init; }

        public required TimeSpan? RemotePacketTime { get; init; }

        public required TimeSpan? RemoteMaxPacketTime { get; init; }

        public required RtpPayloadKind[] Kinds { get; init; }

        public required int[] TelephoneEventClockRates { get; init; }

        public required string Signature { get; init; }
    }
}
