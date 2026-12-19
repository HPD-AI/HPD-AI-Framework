#nullable enable

using System.Globalization;
using HPD.Audio.Codecs;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;

namespace HPD.Media.Rtp.Audio.Sdp;

/// <summary>A kind of auxiliary (non-codec) payload format in an SDP audio media section.</summary>
public enum SdpRtpAudioAuxiliaryKind
{
    /// <summary>RFC 4733 <c>telephone-event</c>: DTMF and other named events.</summary>
    TelephoneEvent = 0,

    /// <summary>RFC 3389 <c>CN</c>: comfort noise.</summary>
    ComfortNoise = 1
}

/// <summary>An auxiliary payload format of an SDP audio media section, read by <see cref="SdpRtpAudioFormatMapBuilder.ReadAuxiliaryFormats"/>.</summary>
/// <param name="Kind">The kind of format.</param>
/// <param name="PayloadType">The RTP payload type.</param>
/// <param name="ClockRate">The RTP clock rate from the rtpmap (8000 for the static CN payload type 13).</param>
/// <param name="Events">For a telephone-event, the events its fmtp lists (0-15 when it has none); empty for comfort noise.</param>
/// <param name="MalformedEvents">True when the telephone-event fmtp did not parse and <paramref name="Events"/> fell back to 0-15.</param>
public readonly record struct SdpRtpAudioAuxiliaryFormat(
    SdpRtpAudioAuxiliaryKind Kind,
    byte PayloadType,
    int ClockRate,
    RtpEventSet Events,
    bool MalformedEvents);

/// <summary>
/// Builds versioned RTP audio payload maps from parsed SDP media sections: the codec map with
/// <see cref="TryBuild(in SdpMediaSection, ulong, out RtpAudioFormatMap)"/>, and the telephone-event and
/// comfort-noise payload types with <see cref="ReadAuxiliaryFormats"/>.
/// </summary>
public static class SdpRtpAudioFormatMapBuilder
{
    /// <summary>
    /// Attempts to build an RTP audio format map from one parsed SDP audio media section. Each payload
    /// type the media line lists resolves through its rtpmap, or through its RFC 3551 static
    /// assignment when it has none; payload types without a supported encoding are left out, as are
    /// telephone-event and comfort noise, which <see cref="ReadAuxiliaryFormats"/> reads.
    /// </summary>
    /// <returns>False when no listed payload type resolves, or when one has two usable rtpmaps.</returns>
    /// <remarks>
    /// Packet times come from the section's <c>a=ptime</c> and <c>a=maxptime</c>; to fall back to
    /// session-level attributes, use the overload that takes them.
    /// </remarks>
    public static bool TryBuild(
        in SdpMediaSection media,
        ulong version,
        out RtpAudioFormatMap formatMap)
    {
        return TryBuild(media, ReadOnlySpan<SdpAttribute>.Empty, version, out formatMap);
    }

    /// <summary>
    /// Attempts to build an RTP audio format map from one parsed SDP audio media section of a
    /// description. Each payload type the media line lists resolves through its rtpmap, or through
    /// its RFC 3551 static assignment when it has none; payload types without a supported encoding
    /// are left out.
    /// </summary>
    /// <param name="media">The audio media section.</param>
    /// <param name="sessionAttributes">
    /// The description's session-level attributes (<see cref="SdpSessionDescription.Attributes"/>). An
    /// <c>a=ptime</c> or <c>a=maxptime</c> there applies to the section when the section has none of
    /// its own, as SIP equipment that writes them at the session level intends.
    /// </param>
    /// <param name="version">The map version.</param>
    /// <param name="formatMap">The map on success.</param>
    /// <returns>False when no listed payload type resolves, or when one has two usable rtpmaps.</returns>
    public static bool TryBuild(
        in SdpMediaSection media,
        ReadOnlySpan<SdpAttribute> sessionAttributes,
        ulong version,
        out RtpAudioFormatMap formatMap)
    {
        formatMap = null!;
        if (media.Kind != SdpMediaKind.Audio)
        {
            return false;
        }

        ReadOnlySpan<SdpAttribute> timingAttributes = GetTimingAttributes(media, sessionAttributes);
        var bindings = new List<RtpAudioFormatBinding>(media.PayloadTypes.Length);
        foreach (byte payloadType in media.PayloadTypes.Span)
        {
            if (payloadType > 127 || ContainsPayloadType(bindings, payloadType))
            {
                continue;
            }

            RtpMapResolution resolution = ResolveRtpMap(media.RtpMaps.Span, payloadType, out SdpRtpMap rtpMap);
            if (resolution == RtpMapResolution.Conflict)
            {
                formatMap = null!;
                return false;
            }

            if (resolution == RtpMapResolution.None ||
                !TryMapEncoding(rtpMap.EncodingName, out AudioEncoding encoding))
            {
                continue;
            }

            SdpFmtp? fmtp = FindFmtp(media.Fmtps.Span, rtpMap.PayloadType);
            var parameters = SdpEncodedAudioFormatParameters.Parse(fmtp?.Parameters, timingAttributes);
            int channelCount = rtpMap.ChannelCount ?? GetDefaultChannelCount(encoding);
            int sampleRate = GetSampleRate(encoding, rtpMap.ClockRate);
            TimeSpan? packetTime = TryGetPacketTime(media, sessionAttributes, parameters, out TimeSpan parsedPacketTime)
                ? parsedPacketTime
                : null;

            bindings.Add(new RtpAudioFormatBinding
            {
                PayloadType = rtpMap.PayloadType,
                EncodedFormat = new EncodedAudioFormat
                {
                    Encoding = encoding,
                    SampleRate = sampleRate,
                    ChannelCount = channelCount,
                    RtpClockRate = rtpMap.ClockRate,
                    Parameters = parameters.IsEmpty ? null : parameters
                },
                DefaultPacketTime = packetTime
            });
        }

        if (bindings.Count == 0)
        {
            return false;
        }

        formatMap = new RtpAudioFormatMap(version, CollectionsMarshalAsSpan(bindings));
        return true;
    }

    /// <summary>
    /// Reads the auxiliary payload formats of an audio media section that <see cref="TryBuild(in SdpMediaSection, ulong, out RtpAudioFormatMap)"/>
    /// leaves out because they are not codecs: RFC 4733 <c>telephone-event</c> and RFC 3389 <c>CN</c>, in
    /// the order the media line lists them.
    /// </summary>
    /// <param name="media">The audio media section.</param>
    /// <returns>
    /// The auxiliary formats. A payload type is resolved through its rtpmap, or through its RFC 3551
    /// static assignment (13 is <c>CN/8000</c>) when it has none; payload types above 127, duplicates,
    /// and payload types with two usable rtpmaps are skipped.
    /// </returns>
    /// <remarks>
    /// A telephone-event without an fmtp carries the DTMF events 0-15 (RFC 4733 section 2.4.1). One
    /// whose fmtp does not parse also gets 0-15, with <see cref="SdpRtpAudioAuxiliaryFormat.MalformedEvents"/>
    /// set: peers that write a broken event list still send and expect DTMF, so keeping DTMF working
    /// is safer than dropping the payload type.
    /// </remarks>
    public static IReadOnlyList<SdpRtpAudioAuxiliaryFormat> ReadAuxiliaryFormats(in SdpMediaSection media)
    {
        if (media.Kind != SdpMediaKind.Audio)
        {
            return [];
        }

        List<SdpRtpAudioAuxiliaryFormat>? formats = null;
        foreach (byte payloadType in media.PayloadTypes.Span)
        {
            if (payloadType > 127 || ContainsAuxiliary(formats, payloadType) ||
                !TryResolveAuxiliaryRtpMap(media.RtpMaps.Span, payloadType, out SdpRtpMap rtpMap, out SdpRtpAudioAuxiliaryKind kind))
            {
                continue;
            }

            RtpEventSet events = default;
            bool malformed = false;
            if (kind == SdpRtpAudioAuxiliaryKind.TelephoneEvent)
            {
                SdpFmtp? fmtp = FindFmtp(media.Fmtps.Span, payloadType);
                if (!RtpEventSet.TryParse((fmtp?.Parameters ?? string.Empty).AsSpan(), out events))
                {
                    events = RtpEventSet.Dtmf;
                    malformed = true;
                }
            }

            formats ??= new List<SdpRtpAudioAuxiliaryFormat>(2);
            formats.Add(new SdpRtpAudioAuxiliaryFormat(kind, payloadType, rtpMap.ClockRate, events, malformed));
        }

        return formats is null ? [] : formats.ToArray();
    }

    private static bool ContainsAuxiliary(List<SdpRtpAudioAuxiliaryFormat>? formats, byte payloadType)
    {
        if (formats is null)
        {
            return false;
        }

        foreach (SdpRtpAudioAuxiliaryFormat format in formats)
        {
            if (format.PayloadType == payloadType)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveAuxiliaryRtpMap(
        ReadOnlySpan<SdpRtpMap> rtpMaps,
        byte payloadType,
        out SdpRtpMap resolved,
        out SdpRtpAudioAuxiliaryKind kind)
    {
        resolved = default;
        kind = default;
        bool declared = false;
        bool found = false;
        foreach (SdpRtpMap candidate in rtpMaps)
        {
            if (candidate.PayloadType != payloadType)
            {
                continue;
            }

            declared = true;
            if (!IsUsableRtpMap(candidate) || !TryMapAuxiliary(candidate.EncodingName, out SdpRtpAudioAuxiliaryKind candidateKind))
            {
                continue;
            }

            if (found)
            {
                return false;
            }

            resolved = candidate;
            kind = candidateKind;
            found = true;
        }

        if (found)
        {
            return true;
        }

        return !declared &&
            SdpMediaNegotiator.TryResolveRtpMap(ReadOnlySpan<SdpRtpMap>.Empty, payloadType, AudioSdpFormatRules.Default, out resolved) &&
            TryMapAuxiliary(resolved.EncodingName, out kind);
    }

    private static bool TryMapAuxiliary(string encodingName, out SdpRtpAudioAuxiliaryKind kind)
    {
        if (encodingName.Equals("telephone-event", StringComparison.OrdinalIgnoreCase))
        {
            kind = SdpRtpAudioAuxiliaryKind.TelephoneEvent;
            return true;
        }

        if (encodingName.Equals("CN", StringComparison.OrdinalIgnoreCase))
        {
            kind = SdpRtpAudioAuxiliaryKind.ComfortNoise;
            return true;
        }

        kind = default;
        return false;
    }

    private static bool TryMapEncoding(string encodingName, out AudioEncoding encoding)
    {
        encoding = encodingName.ToUpperInvariant() switch
        {
            "OPUS" => AudioEncoding.Opus,
            "PCMU" => AudioEncoding.Pcmu,
            "PCMA" => AudioEncoding.Pcma,
            "G722" => AudioEncoding.G722,
            "L16" => AudioEncoding.L16,
            _ => (AudioEncoding)(-1)
        };

        return encoding != (AudioEncoding)(-1);
    }

    /// <summary>
    /// Finds the one usable rtpmap for a listed payload type, or its RFC 3551 static assignment when
    /// the description has no rtpmap line for it.
    /// </summary>
    private static RtpMapResolution ResolveRtpMap(ReadOnlySpan<SdpRtpMap> rtpMaps, byte payloadType, out SdpRtpMap resolved)
    {
        resolved = default;
        bool declared = false;
        bool found = false;
        foreach (SdpRtpMap candidate in rtpMaps)
        {
            if (candidate.PayloadType != payloadType)
            {
                continue;
            }

            declared = true;
            if (!IsUsableRtpMap(candidate) || !TryMapEncoding(candidate.EncodingName, out _))
            {
                continue;
            }

            if (found)
            {
                return RtpMapResolution.Conflict;
            }

            resolved = candidate;
            found = true;
        }

        if (found)
        {
            return RtpMapResolution.Resolved;
        }

        if (!declared && SdpMediaNegotiator.TryResolveRtpMap(ReadOnlySpan<SdpRtpMap>.Empty, payloadType, AudioSdpFormatRules.Default, out resolved))
        {
            return RtpMapResolution.Resolved;
        }

        return RtpMapResolution.None;
    }

    private static bool IsUsableRtpMap(in SdpRtpMap rtpMap)
    {
        return rtpMap.PayloadType <= 127 &&
            rtpMap.ClockRate > 0 &&
            rtpMap.ChannelCount is null or > 0;
    }

    private static bool ContainsPayloadType(List<RtpAudioFormatBinding> bindings, byte payloadType)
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

    private static int GetDefaultChannelCount(AudioEncoding encoding)
    {
        return encoding == AudioEncoding.Opus ? 2 : 1;
    }

    private static int GetSampleRate(AudioEncoding encoding, int clockRate)
    {
        return encoding == AudioEncoding.G722 ? 16000 : clockRate;
    }

    private static SdpFmtp? FindFmtp(ReadOnlySpan<SdpFmtp> fmtps, byte payloadType)
    {
        foreach (SdpFmtp fmtp in fmtps)
        {
            if (fmtp.PayloadType == payloadType)
            {
                return fmtp;
            }
        }

        return null;
    }

    // The media attributes, plus the session-level a=ptime / a=maxptime the section does not state
    // itself; a media-level value always wins (RFC 8866 section 6.4 defines both as media-level).
    private static ReadOnlySpan<SdpAttribute> GetTimingAttributes(in SdpMediaSection media, ReadOnlySpan<SdpAttribute> sessionAttributes)
    {
        ReadOnlySpan<SdpAttribute> mediaAttributes = media.Attributes.Span;
        if (sessionAttributes.IsEmpty)
        {
            return mediaAttributes;
        }

        List<SdpAttribute>? combined = null;
        foreach (string name in TimingAttributeNames)
        {
            if (HasAttribute(mediaAttributes, name))
            {
                continue;
            }

            foreach (SdpAttribute attribute in sessionAttributes)
            {
                if (attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && attribute.Value is not null)
                {
                    combined ??= new List<SdpAttribute>(mediaAttributes.Length + 2);
                    combined.Add(attribute);
                    break;
                }
            }
        }

        if (combined is null)
        {
            return mediaAttributes;
        }

        combined.AddRange(mediaAttributes);
        return combined.ToArray();
    }

    private static readonly string[] TimingAttributeNames = ["ptime", "maxptime"];

    private static bool HasAttribute(ReadOnlySpan<SdpAttribute> attributes, string name)
    {
        foreach (SdpAttribute attribute in attributes)
        {
            if (attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && attribute.Value is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetPacketTime(
        in SdpMediaSection media,
        ReadOnlySpan<SdpAttribute> sessionAttributes,
        SdpEncodedAudioFormatParameters parameters,
        out TimeSpan packetTime)
    {
        if (SdpMediaAttributes.TryGetPacketTime(media, sessionAttributes, out packetTime))
        {
            return true;
        }

        if (parameters.TryGet(EncodedAudioParameter.PacketTimeMilliseconds, out EncodedAudioFormatParameter value) &&
            value.Int32Value > 0)
        {
            packetTime = TimeSpan.FromMilliseconds(value.Int32Value);
            return true;
        }

        packetTime = default;
        return false;
    }

    private enum RtpMapResolution
    {
        None,
        Resolved,
        Conflict
    }

    private static ReadOnlySpan<RtpAudioFormatBinding> CollectionsMarshalAsSpan(List<RtpAudioFormatBinding> bindings)
    {
        return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bindings);
    }
}

/// <summary>
/// Encoded audio format parameters parsed from SDP fmtp text.
/// </summary>
public sealed class SdpEncodedAudioFormatParameters : IEncodedAudioFormatParameters
{
    private readonly EncodedAudioFormatParameter[] parameters;

    private SdpEncodedAudioFormatParameters(EncodedAudioFormatParameter[] parameters)
    {
        this.parameters = parameters;
    }

    /// <summary>Gets a value indicating whether this set has no parameters.</summary>
    public bool IsEmpty => parameters.Length == 0;

    /// <summary>Parses SDP fmtp parameter text into typed audio parameters.</summary>
    public static SdpEncodedAudioFormatParameters Parse(string? fmtp)
    {
        return Parse(fmtp, ReadOnlySpan<SdpAttribute>.Empty);
    }

    /// <summary>Parses SDP fmtp parameter text and media-level timing attributes into typed audio parameters.</summary>
    public static SdpEncodedAudioFormatParameters Parse(string? fmtp, ReadOnlySpan<SdpAttribute> attributes)
    {
        if (string.IsNullOrWhiteSpace(fmtp))
        {
            if (attributes.IsEmpty)
            {
                return new SdpEncodedAudioFormatParameters([]);
            }
        }

        var parsed = new List<EncodedAudioFormatParameter>();
        if (!string.IsNullOrWhiteSpace(fmtp))
        {
            foreach (string segment in fmtp.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int separator = segment.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                string name = segment[..separator].Trim();
                string value = segment[(separator + 1)..].Trim();
                if (TryParseParameter(name, value, out EncodedAudioFormatParameter parameter))
                {
                    Upsert(parsed, parameter);
                }
            }
        }

        foreach (SdpAttribute attribute in attributes)
        {
            if (attribute.Value is null)
            {
                continue;
            }

            if (attribute.Name.Equals("ptime", StringComparison.OrdinalIgnoreCase) &&
                TryParseInt32(EncodedAudioParameter.PacketTimeMilliseconds, attribute.Value, out EncodedAudioFormatParameter packetTime))
            {
                Upsert(parsed, packetTime);
            }
            else if (attribute.Name.Equals("maxptime", StringComparison.OrdinalIgnoreCase) &&
                TryParseInt32(EncodedAudioParameter.MaxPacketTimeMilliseconds, attribute.Value, out EncodedAudioFormatParameter maxPacketTime))
            {
                Upsert(parsed, maxPacketTime);
            }
        }

        return new SdpEncodedAudioFormatParameters(parsed.ToArray());
    }

    /// <inheritdoc />
    public bool TryGet(EncodedAudioParameter parameter, out EncodedAudioFormatParameter value)
    {
        foreach (EncodedAudioFormatParameter candidate in parameters)
        {
            if (candidate.Parameter == parameter)
            {
                value = candidate;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryParseParameter(
        string name,
        string value,
        out EncodedAudioFormatParameter parameter)
    {
        parameter = default;
        return name.ToLowerInvariant() switch
        {
            "useinbandfec" => TryParseBoolean(
                EncodedAudioParameter.OpusUseInBandFec,
                value,
                out parameter),
            "usedtx" => TryParseBoolean(
                EncodedAudioParameter.OpusDtx,
                value,
                out parameter),
            "maxplaybackrate" => TryParsePositiveInt32(
                EncodedAudioParameter.OpusMaxPlaybackRate,
                value,
                out parameter),
            "stereo" => TryParseBoolean(
                EncodedAudioParameter.OpusStereo,
                value,
                out parameter),
            "minptime" or "ptime" => TryParsePositiveInt32(
                EncodedAudioParameter.PacketTimeMilliseconds,
                value,
                out parameter),
            "maxptime" => TryParsePositiveInt32(
                EncodedAudioParameter.MaxPacketTimeMilliseconds,
                value,
                out parameter),
            _ => false
        };
    }

    private static void Upsert(List<EncodedAudioFormatParameter> parameters, EncodedAudioFormatParameter parameter)
    {
        for (int i = 0; i < parameters.Count; i++)
        {
            if (parameters[i].Parameter == parameter.Parameter)
            {
                parameters[i] = parameter;
                return;
            }
        }

        parameters.Add(parameter);
    }

    private static bool TryParseBoolean(
        EncodedAudioParameter parameterKind,
        string value,
        out EncodedAudioFormatParameter parameter)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int intValue))
        {
            parameter = default;
            return false;
        }

        if (intValue is not 0 and not 1)
        {
            parameter = default;
            return false;
        }

        parameter = new EncodedAudioFormatParameter
        {
            Parameter = parameterKind,
            Int32Value = intValue,
            BooleanValue = intValue != 0
        };
        return true;
    }

    private static bool TryParseInt32(
        EncodedAudioParameter parameterKind,
        string value,
        out EncodedAudioFormatParameter parameter)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int intValue))
        {
            parameter = default;
            return false;
        }

        parameter = new EncodedAudioFormatParameter
        {
            Parameter = parameterKind,
            Int32Value = intValue,
            BooleanValue = intValue != 0
        };
        return true;
    }

    private static bool TryParsePositiveInt32(
        EncodedAudioParameter parameterKind,
        string value,
        out EncodedAudioFormatParameter parameter)
    {
        if (!TryParseInt32(parameterKind, value, out parameter) || parameter.Int32Value <= 0)
        {
            parameter = default;
            return false;
        }

        return true;
    }
}
