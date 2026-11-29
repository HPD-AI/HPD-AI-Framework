#nullable enable

using System.Globalization;

namespace HPD.Media.Sdp;

/// <summary>
/// An <c>a=rtcp</c> attribute (RFC 3605): the RTCP port of a media section and, optionally, its address.
/// </summary>
public readonly struct SdpRtcpAttribute
{
    /// <summary>Gets the RTCP port.</summary>
    public required int Port { get; init; }

    /// <summary>Gets the RTCP connection address, or null when the attribute names only a port (RTCP then uses the media's address).</summary>
    public SdpConnectionData? Connection { get; init; }
}

/// <summary>
/// Typed access to media attributes the parser keeps untyped: <c>a=ptime</c> and <c>a=maxptime</c>
/// (RFC 8866 section 6.4 and 6.5) and <c>a=rtcp</c> (RFC 3605). The <c>Create</c> methods build the
/// attributes for <see cref="SdpMediaSection.Attributes"/>, which <see cref="SdpWriter"/> writes in order.
/// </summary>
public static class SdpMediaAttributes
{
    private const int MaxUdpPort = 65535;

    /// <summary>
    /// Reads the packet time a media section asks to receive: its own <c>a=ptime</c>, else a
    /// session-level <c>a=ptime</c>, which some SIP equipment writes there.
    /// </summary>
    /// <param name="media">The media section.</param>
    /// <param name="sessionAttributes">The session-level attributes (<see cref="SdpSessionDescription.Attributes"/>), or empty.</param>
    /// <param name="packetTime">The packet time when present and valid.</param>
    /// <returns>False when neither level has a valid positive value.</returns>
    public static bool TryGetPacketTime(in SdpMediaSection media, ReadOnlySpan<SdpAttribute> sessionAttributes, out TimeSpan packetTime)
    {
        return TryGetTime(media.Attributes.Span, sessionAttributes, "ptime", out packetTime);
    }

    /// <summary>
    /// Reads the longest packet time a media section accepts: its own <c>a=maxptime</c>, else a
    /// session-level <c>a=maxptime</c>.
    /// </summary>
    /// <param name="media">The media section.</param>
    /// <param name="sessionAttributes">The session-level attributes, or empty.</param>
    /// <param name="maxPacketTime">The maximum packet time when present and valid.</param>
    /// <returns>False when neither level has a valid positive value.</returns>
    public static bool TryGetMaxPacketTime(in SdpMediaSection media, ReadOnlySpan<SdpAttribute> sessionAttributes, out TimeSpan maxPacketTime)
    {
        return TryGetTime(media.Attributes.Span, sessionAttributes, "maxptime", out maxPacketTime);
    }

    /// <summary>Creates an <c>a=ptime</c> attribute: the packet time this side asks to receive, in whole milliseconds.</summary>
    /// <param name="packetTime">The packet time, a positive whole number of milliseconds.</param>
    /// <exception cref="ArgumentOutOfRangeException">The packet time is not a positive whole number of milliseconds.</exception>
    public static SdpAttribute CreatePacketTime(TimeSpan packetTime) => CreateTime("ptime", packetTime, nameof(packetTime));

    /// <summary>Creates an <c>a=maxptime</c> attribute: the longest packet time this side accepts, in whole milliseconds.</summary>
    /// <param name="maxPacketTime">The maximum packet time, a positive whole number of milliseconds.</param>
    /// <exception cref="ArgumentOutOfRangeException">The packet time is not a positive whole number of milliseconds.</exception>
    public static SdpAttribute CreateMaxPacketTime(TimeSpan maxPacketTime) => CreateTime("maxptime", maxPacketTime, nameof(maxPacketTime));

    /// <summary>
    /// Creates an <c>a=rtcp</c> attribute (RFC 3605 section 2.1): <c>a=rtcp:port</c>, or
    /// <c>a=rtcp:port IN IP4|IP6 address</c> when <see cref="SdpRtcpAttribute.Connection"/> is set.
    /// <see cref="TryParseRtcp"/> reads it back.
    /// </summary>
    /// <param name="rtcp">The RTCP port and optional unicast address.</param>
    /// <exception cref="ArgumentOutOfRangeException">The port is outside 0-65535.</exception>
    /// <exception cref="ArgumentException">The address is empty, multicast-shaped (<c>/</c>), or contains whitespace.</exception>
    public static SdpAttribute CreateRtcp(in SdpRtcpAttribute rtcp)
    {
        if (rtcp.Port is < 0 or > MaxUdpPort)
        {
            throw new ArgumentOutOfRangeException(nameof(rtcp), rtcp.Port, "The RTCP port must be 0-65535.");
        }

        string port = rtcp.Port.ToString(CultureInfo.InvariantCulture);
        if (rtcp.Connection is not { } connection)
        {
            return new SdpAttribute { Name = "rtcp", Value = port };
        }

        if (string.IsNullOrEmpty(connection.Address) ||
            connection.Address.AsSpan().ContainsAny(" \t\r\n/") ||
            connection.Ttl is not null ||
            connection.AddressCount is not null ||
            connection.AddressType is not (SdpAddressType.IP4 or SdpAddressType.IP6))
        {
            throw new ArgumentException("The RTCP address must be one unicast address or host name of type IP4 or IP6.", nameof(rtcp));
        }

        string type = connection.AddressType == SdpAddressType.IP6 ? "IP6" : "IP4";
        return new SdpAttribute { Name = "rtcp", Value = string.Concat(port, " IN ", type, " ", connection.Address) };
    }

    /// <summary>Reads the media section's <c>a=rtcp</c> attribute (RFC 3605 is media-level only).</summary>
    /// <returns>False when the section has no valid <c>a=rtcp</c> attribute.</returns>
    public static bool TryGetRtcp(in SdpMediaSection media, out SdpRtcpAttribute rtcp)
    {
        foreach (SdpAttribute attribute in media.Attributes.Span)
        {
            if (attribute.Name.Equals("rtcp", StringComparison.OrdinalIgnoreCase) &&
                attribute.Value is not null &&
                TryParseRtcp(attribute.Value, out rtcp))
            {
                return true;
            }
        }

        rtcp = default;
        return false;
    }

    /// <summary>
    /// Parses an <c>a=rtcp</c> value: <c>port [IN IP4|IP6 address]</c> (RFC 3605 section 2.1).
    /// </summary>
    public static bool TryParseRtcp(ReadOnlySpan<char> value, out SdpRtcpAttribute rtcp)
    {
        rtcp = default;
        value = value.Trim();
        int space = value.IndexOfAny(' ', '\t');
        ReadOnlySpan<char> portText = space < 0 ? value : value[..space];
        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 0 or > MaxUdpPort)
        {
            return false;
        }

        if (space < 0)
        {
            rtcp = new SdpRtcpAttribute { Port = port };
            return true;
        }

        Span<Range> parts = stackalloc Range[4];
        ReadOnlySpan<char> address = value[(space + 1)..].Trim();
        int count = address.SplitAny(parts, " \t", StringSplitOptions.RemoveEmptyEntries);
        if (count != 3 || !address[parts[0]].SequenceEqual("IN"))
        {
            return false;
        }

        SdpAddressType addressType;
        ReadOnlySpan<char> type = address[parts[1]];
        if (type.SequenceEqual("IP4"))
        {
            addressType = SdpAddressType.IP4;
        }
        else if (type.SequenceEqual("IP6"))
        {
            addressType = SdpAddressType.IP6;
        }
        else
        {
            return false;
        }

        ReadOnlySpan<char> host = address[parts[2]];
        if (host.IsEmpty || host.Contains('/'))
        {
            return false;
        }

        rtcp = new SdpRtcpAttribute
        {
            Port = port,
            Connection = new SdpConnectionData { AddressType = addressType, Address = host.ToString() }
        };
        return true;
    }

    private static SdpAttribute CreateTime(string name, TimeSpan time, string parameterName)
    {
        if (time <= TimeSpan.Zero || time.Ticks % TimeSpan.TicksPerMillisecond != 0)
        {
            throw new ArgumentOutOfRangeException(parameterName, time, "The packet time must be a positive whole number of milliseconds.");
        }

        return new SdpAttribute { Name = name, Value = ((long)time.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) };
    }

    private static bool TryGetTime(
        ReadOnlySpan<SdpAttribute> mediaAttributes,
        ReadOnlySpan<SdpAttribute> sessionAttributes,
        string name,
        out TimeSpan time)
    {
        return TryFindTime(mediaAttributes, name, out time) || TryFindTime(sessionAttributes, name, out time);
    }

    private static bool TryFindTime(ReadOnlySpan<SdpAttribute> attributes, string name, out TimeSpan time)
    {
        foreach (SdpAttribute attribute in attributes)
        {
            if (attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                TryParseMilliseconds(attribute.Value, out time))
            {
                return true;
            }
        }

        time = default;
        return false;
    }

    // RFC 8866 writes integer milliseconds; some devices write a decimal (ptime:20.0), which is accepted.
    private static bool TryParseMilliseconds(string? value, out TimeSpan result)
    {
        result = default;
        if (value is null ||
            !double.TryParse(value.AsSpan().Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double milliseconds) ||
            !double.IsFinite(milliseconds) ||
            milliseconds <= 0 ||
            milliseconds > TimeSpan.MaxValue.TotalMilliseconds)
        {
            return false;
        }

        result = TimeSpan.FromMilliseconds(milliseconds);
        return true;
    }
}
