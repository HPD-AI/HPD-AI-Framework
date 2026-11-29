#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace HPD.Audio.Sip;

/// <summary>
/// An IPv4 or IPv6 address range: a single address (<c>203.0.113.7</c>, <c>2001:db8::7</c>) or a CIDR block
/// (<c>54.172.60.0/30</c>, <c>2001:db8::/32</c>). <see cref="SipInboundTrunk.AllowedSources"/> lists the ranges a provider
/// sends from.
/// </summary>
/// <remarks>
/// <para>
/// IPv4-mapped IPv6 addresses (<c>::ffff:192.0.2.1</c>, RFC 4291 section 2.5.5.2) are the IPv4 address they carry: a mapped
/// range parses as the IPv4 range it maps (<c>::ffff:192.0.2.0/120</c> is <c>192.0.2.0/24</c>), and a mapped address, as a
/// dual-stack socket reports an IPv4 peer, is tested against the IPv4 ranges. Bits after the prefix are cleared
/// (<c>192.0.2.77/24</c> is <c>192.0.2.0/24</c>), and IPv6 scope identifiers are ignored.
/// </para>
/// <para>Ranges are immutable; equality compares the address family, the network, and the prefix length.</para>
/// </remarks>
public sealed class SipAddressRange : IEquatable<SipAddressRange>
{
    private readonly byte[] network;

    private SipAddressRange(byte[] network, int prefixLength)
    {
        this.network = network;
        PrefixLength = prefixLength;
    }

    /// <summary>Gets the address family: <see cref="AddressFamily.InterNetwork"/> or <see cref="AddressFamily.InterNetworkV6"/>.</summary>
    public AddressFamily AddressFamily => network.Length == 4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;

    /// <summary>Gets the first address of the range (the network address).</summary>
    public IPAddress Network => new(network);

    /// <summary>Gets the prefix length: 0 to 32 for IPv4, 0 to 128 for IPv6.</summary>
    public int PrefixLength { get; }

    /// <summary>Gets whether the range is a single address (/32 for IPv4, /128 for IPv6).</summary>
    public bool IsSingleAddress => PrefixLength == network.Length * 8;

    /// <summary>Creates the range of one address.</summary>
    /// <param name="address">The address; an IPv4-mapped IPv6 address becomes its IPv4 address.</param>
    public static SipAddressRange FromAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        byte[] bytes = Normalize(address);
        return new SipAddressRange(bytes, bytes.Length * 8);
    }

    /// <summary>Creates a range from a network address and a prefix length.</summary>
    /// <param name="address">Any address in the range; bits after the prefix are cleared.</param>
    /// <param name="prefixLength">The prefix length, 0 to 32 (IPv4) or 0 to 128 (IPv6).</param>
    /// <exception cref="ArgumentOutOfRangeException">The prefix length does not fit the address family.</exception>
    public static SipAddressRange Create(IPAddress address, int prefixLength)
    {
        ArgumentNullException.ThrowIfNull(address);
        byte[] raw = address.GetAddressBytes();
        bool mapped = address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6;
        int bits = raw.Length * 8;
        if (prefixLength < 0 || prefixLength > bits)
        {
            throw new ArgumentOutOfRangeException(nameof(prefixLength), prefixLength, $"The prefix length must be 0 to {bits}.");
        }

        if (mapped && prefixLength >= 96)
        {
            // ::ffff:a.b.c.d/96+n is the IPv4 range a.b.c.d/n.
            return new SipAddressRange(Mask(address.MapToIPv4().GetAddressBytes(), prefixLength - 96), prefixLength - 96);
        }

        return new SipAddressRange(Mask(raw, prefixLength), prefixLength);
    }

    /// <summary>Parses an address or CIDR block, such as <c>192.0.2.10</c>, <c>192.0.2.0/24</c>, or <c>2001:db8::/32</c>.</summary>
    /// <param name="text">The range text. Surrounding whitespace is allowed; brackets around an IPv6 address are not.</param>
    /// <param name="range">The parsed range.</param>
    /// <returns>Whether <paramref name="text"/> is a valid address or CIDR block.</returns>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipAddressRange? range)
    {
        range = null;
        text = text.Trim();
        if (text.IsEmpty)
        {
            return false;
        }

        int slash = text.IndexOf('/');
        ReadOnlySpan<char> addressText = slash < 0 ? text : text[..slash];
        if (addressText.IsEmpty || addressText.Contains('[') || !IsAddressSyntax(addressText) ||
            !IPAddress.TryParse(addressText, out IPAddress? address))
        {
            return false;
        }

        int bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        int prefixLength = bits;
        if (slash >= 0)
        {
            ReadOnlySpan<char> prefixText = text[(slash + 1)..];
            if (prefixText.IsEmpty || prefixText.Length > 3 || !IsDecimal(prefixText) ||
                (prefixText.Length > 1 && prefixText[0] == '0') ||
                !int.TryParse(prefixText, NumberStyles.None, CultureInfo.InvariantCulture, out prefixLength) ||
                prefixLength > bits)
            {
                return false;
            }
        }

        range = Create(address, prefixLength);
        return true;
    }

    /// <summary>Parses an address or CIDR block, or throws <see cref="FormatException"/>.</summary>
    /// <param name="text">The range text.</param>
    public static SipAddressRange Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, out SipAddressRange? range)
            ? range
            : throw new FormatException($"'{text}' is not an IPv4 or IPv6 address or CIDR block.");
    }

    /// <summary>Gets whether <paramref name="address"/> is in the range. An IPv4-mapped IPv6 address is tested as IPv4.</summary>
    /// <param name="address">The address, such as the source of a request.</param>
    public bool Contains(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        byte[] bytes = Normalize(address);
        return bytes.Length == network.Length && PrefixEquals(bytes, network, PrefixLength);
    }

    /// <summary>Gets whether the two ranges share at least one address.</summary>
    /// <param name="other">The other range.</param>
    public bool Overlaps(SipAddressRange other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.network.Length == network.Length &&
               PrefixEquals(network, other.network, Math.Min(PrefixLength, other.PrefixLength));
    }

    /// <summary>Gets whether every address of <paramref name="other"/> is in this range.</summary>
    /// <param name="other">The other range.</param>
    public bool Contains(SipAddressRange other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.network.Length == network.Length && other.PrefixLength >= PrefixLength &&
               PrefixEquals(network, other.network, PrefixLength);
    }

    /// <inheritdoc />
    public bool Equals([NotNullWhen(true)] SipAddressRange? other) =>
        other is not null && other.PrefixLength == PrefixLength && other.network.AsSpan().SequenceEqual(network);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is SipAddressRange other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(network);
        hash.Add(PrefixLength);
        return hash.ToHashCode();
    }

    /// <summary>Returns the range in CIDR form (<c>192.0.2.0/24</c>), or the address alone for a single address.</summary>
    public override string ToString()
    {
        string address = Network.ToString();
        return IsSingleAddress ? address : address + "/" + PrefixLength.ToString(CultureInfo.InvariantCulture);
    }

    private static byte[] Normalize(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6
            ? address.MapToIPv4().GetAddressBytes()
            : address.GetAddressBytes();

    private static byte[] Mask(byte[] bytes, int prefixLength)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            int remaining = prefixLength - (i * 8);
            if (remaining >= 8)
            {
                continue;
            }

            bytes[i] = remaining <= 0 ? (byte)0 : (byte)(bytes[i] & (0xFF << (8 - remaining)));
        }

        return bytes;
    }

    private static bool PrefixEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, int prefixLength)
    {
        int whole = prefixLength / 8;
        if (!a[..whole].SequenceEqual(b[..whole]))
        {
            return false;
        }

        int rest = prefixLength % 8;
        if (rest == 0)
        {
            return true;
        }

        int mask = 0xFF << (8 - rest) & 0xFF;
        return (a[whole] & mask) == (b[whole] & mask);
    }

    private static bool IsDecimal(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    // IPAddress.TryParse accepts forms no configuration should contain ("1", "0x7f.1", "1.2.3"); require dotted-quad IPv4
    // without leading zeros (which some parsers read as octal), or an IPv6 text with a colon (an optional %scope is allowed and ignored).
    private static bool IsAddressSyntax(ReadOnlySpan<char> text)
    {
        if (text.Contains(':'))
        {
            return true;
        }

        int dots = 0;
        int digits = 0;
        bool leadingZero = false;
        foreach (char c in text)
        {
            if (c == '.')
            {
                if (digits == 0)
                {
                    return false;
                }

                dots++;
                digits = 0;
            }
            else if (c is >= '0' and <= '9' && digits < 3 && !(digits == 1 && leadingZero))
            {
                leadingZero = digits == 0 && c == '0';
                digits++;
            }
            else
            {
                return false;
            }
        }

        return dots == 3 && digits > 0;
    }
}
