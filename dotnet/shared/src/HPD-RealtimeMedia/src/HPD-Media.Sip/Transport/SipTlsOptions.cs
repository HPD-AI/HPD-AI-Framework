#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HPD.Media.Sip;

/// <summary>
/// TLS server settings of a SIP TLS listener (RFC 3261 section 26.2).
/// </summary>
public sealed record SipTlsServerOptions
{
    /// <summary>
    /// Gets the server certificate, with its private key. Either this or <see cref="CertificateSelection"/> is required.
    /// </summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>Gets a callback that picks the certificate from the client's SNI host name, or null to use <see cref="Certificate"/>.</summary>
    public ServerCertificateSelectionCallback? CertificateSelection { get; init; }

    /// <summary>Gets a value indicating whether clients must present a certificate (mutual TLS trunks).</summary>
    public bool RequireClientCertificate { get; init; }

    /// <summary>
    /// Gets the validation of client certificates, or null for the default: with <see cref="RequireClientCertificate"/>, the
    /// client certificate must chain to a trusted root (or to <see cref="ChainPolicy"/>'s trust store); without it, a
    /// client certificate is not requested.
    /// </summary>
    public RemoteCertificateValidationCallback? ClientCertificateValidation { get; init; }

    /// <summary>Gets the chain policy for client certificates (custom trust store for a private CA), or null for the system policy.</summary>
    public X509ChainPolicy? ChainPolicy { get; init; }

    /// <summary>Gets the TLS versions to allow; <see cref="SslProtocols.None"/> leaves the choice to the operating system (TLS 1.2 and 1.3).</summary>
    public SslProtocols Protocols { get; init; } = SslProtocols.None;

    /// <summary>Gets how long the TLS handshake of an accepted connection may take.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal void Validate(string parameterName)
    {
        if (Certificate is null && CertificateSelection is null)
        {
            throw new ArgumentException("A TLS listener needs a certificate or a certificate selection callback.", parameterName);
        }

        if (Certificate is not null && !Certificate.HasPrivateKey)
        {
            throw new ArgumentException("The TLS server certificate must have its private key.", parameterName);
        }

        if (HandshakeTimeout <= TimeSpan.Zero || HandshakeTimeout == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(parameterName, HandshakeTimeout, "The TLS handshake timeout must be a positive, finite duration.");
        }
    }
}

/// <summary>
/// TLS client settings for SIP connections the stack opens.
/// </summary>
/// <remarks>
/// The SNI host name is the SIP domain of the target URI, not the resolved address (RFC 5922 section 4). By default the
/// server certificate must chain to a trusted root and match that domain: SubjectAltName URI entries of the <c>sip</c> or
/// <c>sips</c> scheme and DNS entries, the subject common name only when the certificate has no such SubjectAltName
/// (RFC 5922 section 7.1). Wildcard DNS entries are accepted because carrier certificates use them; RFC 5922 section
/// 7.2 forbids them, which <see cref="RequireRfc5922Identity"/> enforces.
/// </remarks>
public sealed record SipTlsClientOptions
{
    /// <summary>Gets the client certificates offered to servers that request one (mutual TLS trunks), or null.</summary>
    public X509CertificateCollection? ClientCertificates { get; init; }

    /// <summary>Gets a validation callback that replaces the default chain and host name validation, or null for the default.</summary>
    public RemoteCertificateValidationCallback? ServerCertificateValidation { get; init; }

    /// <summary>Gets a value indicating whether host name matching is strict per RFC 5922 section 7.2 (no wildcards).</summary>
    public bool RequireRfc5922Identity { get; init; }

    /// <summary>Gets the certificate revocation check; <see cref="X509RevocationMode.NoCheck"/> by default, since online checks stall calls.</summary>
    public X509RevocationMode Revocation { get; init; } = X509RevocationMode.NoCheck;

    /// <summary>Gets the chain policy for server certificates (custom trust store for a private CA), or null for the system policy.</summary>
    public X509ChainPolicy? ChainPolicy { get; init; }

    /// <summary>Gets the TLS versions to allow; <see cref="SslProtocols.None"/> leaves the choice to the operating system (TLS 1.2 and 1.3).</summary>
    public SslProtocols Protocols { get; init; } = SslProtocols.None;

    /// <summary>Gets how long the TLS handshake of a connection we open may take.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal void Validate(string parameterName)
    {
        if (!Enum.IsDefined(Revocation))
        {
            throw new ArgumentException($"Unknown revocation mode {Revocation}.", parameterName);
        }

        if (HandshakeTimeout <= TimeSpan.Zero || HandshakeTimeout == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(parameterName, HandshakeTimeout, "The TLS handshake timeout must be a positive, finite duration.");
        }
    }
}

/// <summary>
/// Certificate identity checks for SIP over TLS: RFC 5922 section 7.1 identity sets, with wildcard DNS names accepted
/// unless strict matching is requested. Used for server validation and for RFC 5923 aliases.
/// </summary>
internal static class SipTlsIdentity
{
    private const string SubjectAltNameOid = "2.5.29.17";

    /// <summary>
    /// Returns true when <paramref name="certificate"/> identifies <paramref name="host"/>: a domain against
    /// SubjectAltName URI (<c>sip:</c>/<c>sips:</c> domain) and DNS entries, an IP address against SubjectAltName IP
    /// entries; the subject common name only when the certificate has no SubjectAltName of those kinds.
    /// </summary>
    /// <param name="certificate">The peer certificate.</param>
    /// <param name="host">The SIP domain or IP address the peer must prove (no brackets, no port).</param>
    /// <param name="strict">True to refuse wildcard DNS names (RFC 5922 section 7.2).</param>
    public static bool Matches(X509Certificate2 certificate, string host, bool strict)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentException.ThrowIfNullOrEmpty(host);
        string expected = NormalizeHost(host);
        bool expectedIsAddress = IPAddress.TryParse(expected, out IPAddress? expectedAddress);
        bool hasNameEntries = false;
        bool hasAddressEntries = false;
        foreach (X509Extension extension in certificate.Extensions)
        {
            if (extension.Oid?.Value != SubjectAltNameOid)
            {
                continue;
            }

            if (!TryReadSubjectAltNames(extension.RawData, expected, expectedAddress, strict, out bool matched, out bool names, out bool addresses))
            {
                return false;
            }

            if (matched)
            {
                return true;
            }

            hasNameEntries |= names;
            hasAddressEntries |= addresses;
        }

        if (hasNameEntries || hasAddressEntries)
        {
            return false;
        }

        // RFC 5922 section 7.1: the common name only when no SubjectAltName identity is present.
        string commonName = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        if (string.IsNullOrEmpty(commonName))
        {
            return false;
        }

        return expectedIsAddress
            ? IPAddress.TryParse(commonName, out IPAddress? cnAddress) && cnAddress.Equals(expectedAddress)
            : MatchesDnsName(commonName, expected, strict);
    }

    /// <summary>
    /// The default validation of a server certificate: no chain errors (trusted root, validity, revocation as configured)
    /// and an identity match for <paramref name="host"/>. The platform's own name check is replaced by
    /// <see cref="Matches"/>, which knows SIP URI entries.
    /// </summary>
    public static bool ValidateServer(X509Certificate? certificate, SslPolicyErrors errors, string host, bool strict)
    {
        if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateChainErrors)) != 0)
        {
            return false;
        }

        return Matches(AsCertificate2(certificate), host, strict);
    }

    /// <summary>Returns <paramref name="certificate"/> as an <see cref="X509Certificate2"/>.</summary>
    public static X509Certificate2 AsCertificate2(X509Certificate certificate) =>
        certificate as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());

    internal static bool MatchesDnsName(string pattern, string expected, bool strict)
    {
        string name = NormalizeHost(pattern);
        if (name.Length == 0)
        {
            return false;
        }

        if (string.Equals(name, expected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // RFC 6125 section 6.4.3: "*" is the whole left-most label and matches exactly one label; never a bare "*" or
        // "*.tld", never inside an IP literal.
        if (strict || !name.StartsWith("*.", StringComparison.Ordinal) || name.AsSpan(2).IndexOf('*') >= 0)
        {
            return false;
        }

        ReadOnlySpan<char> suffix = name.AsSpan(1);  // ".example.com"
        if (suffix.Count('.') < 2 || IPAddress.TryParse(expected, out _))
        {
            return false;
        }

        int firstDot = expected.IndexOf('.');
        return firstDot > 0 && expected.AsSpan(firstDot).Equals(suffix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadSubjectAltNames(
        byte[] rawData,
        string expected,
        IPAddress? expectedAddress,
        bool strict,
        out bool matched,
        out bool hasNameEntries,
        out bool hasAddressEntries)
    {
        matched = false;
        hasNameEntries = false;
        hasAddressEntries = false;
        try
        {
            var reader = new AsnReader(rawData, AsnEncodingRules.DER);
            AsnReader names = reader.ReadSequence();
            reader.ThrowIfNotEmpty();
            while (names.HasData)
            {
                Asn1Tag tag = names.PeekTag();
                if (tag.TagClass != TagClass.ContextSpecific)
                {
                    names.ReadEncodedValue();
                    continue;
                }

                switch (tag.TagValue)
                {
                    case 2: // dNSName
                    {
                        string dns = names.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 2));
                        hasNameEntries = true;
                        matched |= expectedAddress is null && MatchesDnsName(dns, expected, strict);
                        break;
                    }
                    case 6: // uniformResourceIdentifier
                    {
                        string uri = names.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 6));
                        if (TryGetSipUriDomain(uri, out string? domain))
                        {
                            hasNameEntries = true;
                            matched |= expectedAddress is null && string.Equals(NormalizeHost(domain), expected, StringComparison.OrdinalIgnoreCase);
                        }

                        break;
                    }
                    case 7: // iPAddress
                    {
                        byte[] address = names.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 7));
                        hasAddressEntries = true;
                        if (expectedAddress is not null && (address.Length == 4 || address.Length == 16))
                        {
                            matched |= new IPAddress(address).Equals(expectedAddress);
                        }

                        break;
                    }
                    default:
                        names.ReadEncodedValue();
                        break;
                }
            }

            return true;
        }
        catch (AsnContentException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    // RFC 5922 section 7.1: "sip:example.com" (no user part); parameters ignored.
    private static bool TryGetSipUriDomain(string uri, [NotNullWhen(true)] out string? domain)
    {
        domain = null;
        ReadOnlySpan<char> text = uri.AsSpan().Trim();
        int colon = text.IndexOf(':');
        if (colon <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> scheme = text[..colon];
        if (!scheme.Equals("sip", StringComparison.OrdinalIgnoreCase) && !scheme.Equals("sips", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> rest = text[(colon + 1)..];
        if (rest.IndexOf('@') >= 0)
        {
            return false;
        }

        int end = rest.IndexOfAny(";?");
        if (end >= 0)
        {
            rest = rest[..end];
        }

        if (rest.Length > 0 && rest[0] == '[')
        {
            return false;
        }

        int portColon = rest.IndexOf(':');
        if (portColon >= 0)
        {
            rest = rest[..portColon];
        }

        if (rest.IsEmpty)
        {
            return false;
        }

        domain = rest.ToString();
        return true;
    }

    private static string NormalizeHost(string host)
    {
        ReadOnlySpan<char> span = host.AsSpan().Trim();
        if (span.Length >= 2 && span[0] == '[' && span[^1] == ']')
        {
            span = span[1..^1];
        }

        if (span.Length > 0 && span[^1] == '.')
        {
            span = span[..^1];
        }

        return span.Length == host.Length ? host : span.ToString();
    }
}
