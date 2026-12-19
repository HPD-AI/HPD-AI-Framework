#nullable enable

using System.Globalization;
using HPD.Audio.Codecs;
using HPD.Media.Sdp;

namespace HPD.Audio.Rtp;

/// <summary>
/// Encoded audio format parameters parsed from fmtp text (the Opus parameters of RFC 7587 section 6.1) and the packet-time attributes.
/// </summary>
internal sealed class FmtpAudioFormatParameters : IEncodedAudioFormatParameters
{
    private readonly EncodedAudioFormatParameter[] parameters;

    private FmtpAudioFormatParameters(EncodedAudioFormatParameter[] parameters)
    {
        this.parameters = parameters;
    }

    /// <summary>Gets a value indicating whether this set has no parameters.</summary>
    public bool IsEmpty => parameters.Length == 0;

    /// <summary>Parses SDP fmtp parameter text into typed audio parameters.</summary>
    public static FmtpAudioFormatParameters Parse(string? fmtp)
    {
        return Parse(fmtp, ReadOnlySpan<SdpAttribute>.Empty);
    }

    /// <summary>Parses SDP fmtp parameter text and media-level timing attributes into typed audio parameters.</summary>
    public static FmtpAudioFormatParameters Parse(string? fmtp, ReadOnlySpan<SdpAttribute> attributes)
    {
        if (string.IsNullOrWhiteSpace(fmtp))
        {
            if (attributes.IsEmpty)
            {
                return new FmtpAudioFormatParameters([]);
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

        return new FmtpAudioFormatParameters(parsed.ToArray());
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
