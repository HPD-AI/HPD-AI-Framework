#nullable enable

using System.Net;
using System.Net.Sockets;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// <see cref="SipEndpointOptions.PublicAddress"/>: its validation, how it fills listeners and call options, and the address
/// classes the startup checks use (private, carrier-grade NAT, link-local, loopback).
/// </summary>
internal static class SipPublicAddress
{
    /// <summary>Gets whether <paramref name="text"/> is an IP address that may be advertised, or a host name.</summary>
    public static bool IsValid(string text)
    {
        if (TryParseAddress(text, out IPAddress? address))
        {
            return !SipCallMediaBinding.IsWildcard(address) && !IsMulticastOrBroadcast(address);
        }

        return SipTrunkValidation.IsHost(text, allowPort: false, out SipUri? uri) && uri.HostKind == SipHostKind.Domain;
    }

    /// <summary>Parses an IP address, with or without the brackets of an IPv6 reference.</summary>
    public static bool TryParseAddress(string? text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPAddress? address)
    {
        address = null;
        return text is { Length: > 0 } && IPAddress.TryParse(text.AsSpan().Trim().Trim("[]"), out address);
    }

    /// <summary>
    /// Applies <see cref="SipEndpointOptions.PublicAddress"/> to the listeners and the endpoint's call options: unset values
    /// are filled, contradicting values throw.
    /// </summary>
    /// <exception cref="ArgumentException">A listener's public host or the advertised address contradicts the public address, or a host name cannot serve media.</exception>
    public static SipEndpointOptions Apply(SipEndpointOptions options)
    {
        if (options.PublicAddress is not { } publicAddress)
        {
            return options;
        }

        var listeners = new SipListenerOptions[options.Listeners.Count];
        for (int i = 0; i < listeners.Length; i++)
        {
            SipListenerOptions listener = options.Listeners[i];
            if (listener.PublicHost is null)
            {
                listeners[i] = listener with { PublicHost = publicAddress };
            }
            else if (SameHost(listener.PublicHost, publicAddress))
            {
                listeners[i] = listener;
            }
            else
            {
                throw new ArgumentException(
                    $"Listener {i} ({listener.Protocol} {listener.EndPoint}) has PublicHost '{listener.PublicHost}', which contradicts PublicAddress '{publicAddress}'; set one of them.",
                    "options.PublicAddress");
            }
        }

        return options with { Listeners = listeners, Calls = ApplyToCalls(options.Calls, publicAddress, "Calls") };
    }

    /// <summary>Fills or checks the advertised address of one set of call options (the endpoint's or a trunk's).</summary>
    /// <exception cref="ArgumentException">The advertised address contradicts the public address, or a host name cannot serve media.</exception>
    public static SipAudioCallOptions ApplyToCalls(SipAudioCallOptions calls, string publicAddress, string owner)
    {
        if (TryParseAddress(publicAddress, out IPAddress? address))
        {
            if (calls.AdvertisedAddress is null)
            {
                return calls with { AdvertisedAddress = address };
            }

            if (!Normalize(calls.AdvertisedAddress).Equals(Normalize(address)))
            {
                throw new ArgumentException(
                    $"{owner}.AdvertisedAddress {calls.AdvertisedAddress} contradicts PublicAddress {publicAddress}; set one of them.",
                    "options.PublicAddress");
            }

            return calls;
        }

        if (calls.AdvertisedAddress is null && SipCallMediaBinding.IsWildcard(calls.BindAddress))
        {
            throw new ArgumentException(
                $"PublicAddress '{publicAddress}' is a host name, which signaling can advertise but media cannot: the SDP needs an IP address. " +
                $"Set {owner}.AdvertisedAddress to the public IP address, bind {owner}.BindAddress to a specific address, or make PublicAddress an IP address.",
                "options.PublicAddress");
        }

        return calls;
    }

    /// <summary>Gets whether two hosts name the same host: equal IP addresses, or host names equal without regard to case or a trailing dot.</summary>
    public static bool SameHost(string a, string b)
    {
        if (TryParseAddress(a, out IPAddress? first) && TryParseAddress(b, out IPAddress? second))
        {
            return Normalize(first).Equals(Normalize(second));
        }

        return string.Equals(a.Trim().TrimEnd('.'), b.Trim().TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets whether an address is reachable only inside a site: RFC 1918 and RFC 6598 (carrier-grade NAT) IPv4, link-local,
    /// loopback, and IPv6 unique-local addresses.
    /// </summary>
    public static bool IsNonPublic(IPAddress address)
    {
        IPAddress normalized = Normalize(address);
        if (IPAddress.IsLoopback(normalized))
        {
            return true;
        }

        if (normalized.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            normalized.TryWriteBytes(b, out _);
            return b[0] == 10 ||
                   (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 100 && b[1] is >= 64 and <= 127) ||   // RFC 6598 shared address space (CGNAT)
                   (b[0] == 169 && b[1] == 254);                  // RFC 3927 link-local
        }

        return normalized.IsIPv6LinkLocal || normalized.IsIPv6SiteLocal || normalized.IsIPv6UniqueLocal;
    }

    /// <summary>Gets whether an address is public: not a wildcard, not multicast or broadcast, and not <see cref="IsNonPublic"/>.</summary>
    public static bool IsPublic(IPAddress address) =>
        !SipCallMediaBinding.IsWildcard(address) && !IsMulticastOrBroadcast(address) && !IsNonPublic(address);

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsMulticastOrBroadcast(IPAddress address)
    {
        IPAddress normalized = Normalize(address);
        if (normalized.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return normalized.IsIPv6Multicast;
        }

        Span<byte> b = stackalloc byte[4];
        normalized.TryWriteBytes(b, out _);
        return b[0] is >= 224 and <= 239 || normalized.Equals(IPAddress.Broadcast);
    }
}
