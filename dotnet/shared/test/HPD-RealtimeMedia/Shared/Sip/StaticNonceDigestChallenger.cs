#nullable enable

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace HPD.Media.Tests.Shared.Sip;

/// <summary>The oracle's verdict on one Authorization or Proxy-Authorization header.</summary>
/// <param name="Valid">Whether the credentials answer the challenge with the right password.</param>
/// <param name="Failure">Why not, or null when valid.</param>
/// <param name="Parameters">The header's parameters as received (unquoted), empty when there was no header.</param>
internal sealed record DigestCheck(bool Valid, string? Failure, IReadOnlyDictionary<string, string> Parameters)
{
    /// <summary>Gets a parameter, or null.</summary>
    public string? this[string name] => Parameters.TryGetValue(name, out string? value) ? value : null;
}

/// <summary>
/// A digest challenger with a fixed nonce, written from RFC 2617 and RFC 7616 alone: it issues 401 (WWW-Authenticate) or
/// 407 (Proxy-Authenticate) challenges and recomputes the expected response itself to check what a client sends. A static
/// nonce keeps the exchange deterministic and byte-comparable; it is a test peer, not a secure server.
/// </summary>
/// <param name="realm">The realm.</param>
/// <param name="nonce">The nonce every challenge carries.</param>
/// <param name="qop">The qop offered (<c>auth</c>), or null for the RFC 2069 form without qop.</param>
/// <param name="algorithm">The algorithm token (<c>MD5</c> or <c>SHA-256</c>), or null to leave the parameter out (meaning MD5).</param>
/// <param name="opaque">The opaque value to echo, or null.</param>
internal sealed class StaticNonceDigestChallenger(string realm, string nonce, string? qop = "auth", string? algorithm = "MD5", string? opaque = null)
{
    /// <summary>Gets the realm.</summary>
    public string Realm { get; } = realm;

    /// <summary>Gets the nonce.</summary>
    public string Nonce { get; } = nonce;

    /// <summary>Gets the challenge header value (<c>Digest realm="...", nonce="...", ...</c>).</summary>
    public string ChallengeValue
    {
        get
        {
            var builder = new StringBuilder();
            builder.Append("Digest realm=\"").Append(Realm).Append("\", nonce=\"").Append(Nonce).Append('"');
            if (algorithm is not null)
            {
                builder.Append(", algorithm=").Append(algorithm);
            }

            if (qop is not null)
            {
                builder.Append(", qop=\"").Append(qop).Append('"');
            }

            if (opaque is not null)
            {
                builder.Append(", opaque=\"").Append(opaque).Append('"');
            }

            return builder.ToString();
        }
    }

    /// <summary>Builds a 401 with WWW-Authenticate, or with <paramref name="proxy"/> a 407 with Proxy-Authenticate.</summary>
    public SipWireMessage Challenge(SipWireMessage request, IPEndPoint source, bool proxy, string toTag)
    {
        SipWireMessage response = ScriptedSipPeer.BuildResponse(request, source, proxy ? 407 : 401, proxy ? "Proxy Authentication Required" : "Unauthorized", toTag);
        response.Add(proxy ? "Proxy-Authenticate" : "WWW-Authenticate", ChallengeValue);
        return response;
    }

    /// <summary>
    /// Checks the Authorization (or with <paramref name="proxy"/> the Proxy-Authorization) header of
    /// <paramref name="request"/>: scheme, username, realm, nonce, uri equal to the Request-URI, algorithm and opaque
    /// echoed, qop/nc/cnonce present when qop was offered, and the response recomputed from the password.
    /// </summary>
    public DigestCheck Verify(SipWireMessage request, bool proxy, string userName, string password)
    {
        string headerName = proxy ? "Proxy-Authorization" : "Authorization";
        IReadOnlyList<string> headers = request.GetAll(headerName);
        if (headers.Count == 0)
        {
            return new DigestCheck(false, $"no {headerName}", new Dictionary<string, string>());
        }

        if (headers.Count > 1)
        {
            return new DigestCheck(false, $"{headers.Count} {headerName} headers for one realm", new Dictionary<string, string>());
        }

        string value = headers[0].Trim();
        if (!value.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase))
        {
            return new DigestCheck(false, "not the Digest scheme", new Dictionary<string, string>());
        }

        Dictionary<string, string> parameters = ParseParameters(value["Digest ".Length..]);
        DigestCheck Fail(string why) => new(false, why, parameters);
        string? Get(string name) => parameters.TryGetValue(name, out string? found) ? found : null;

        if (Get("username") != userName)
        {
            return Fail("username");
        }

        if (Get("realm") != Realm)
        {
            return Fail("realm");
        }

        if (Get("nonce") != Nonce)
        {
            return Fail("nonce");
        }

        if (Get("uri") != request.RequestUri)
        {
            return Fail($"uri {Get("uri")} is not the Request-URI {request.RequestUri}");
        }

        if (algorithm is null ? Get("algorithm") is { } sent && !sent.Equals("MD5", StringComparison.OrdinalIgnoreCase) : !string.Equals(Get("algorithm"), algorithm, StringComparison.OrdinalIgnoreCase))
        {
            return Fail("algorithm not echoed");
        }

        if (opaque is not null && Get("opaque") != opaque)
        {
            return Fail("opaque not echoed");
        }

        Func<string, string> hash = (algorithm ?? "MD5").ToUpperInvariant() switch
        {
            "MD5" => static text => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text))),
            "SHA-256" => static text => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))),
            _ => throw new NotSupportedException("The challenger computes MD5 and SHA-256 only.")
        };

        // RFC 2617 section 3.2.2.2 / RFC 7616 section 3.4: A1 = user:realm:password, A2 = method:uri (qop auth).
        string ha1 = hash($"{userName}:{Realm}:{password}");
        string ha2 = hash($"{request.Method}:{Get("uri")}");
        string expected;
        if (qop is null)
        {
            // RFC 2069 compatibility: response = H(HA1:nonce:HA2).
            if (Get("qop") is not null)
            {
                return Fail("qop sent though none was offered");
            }

            expected = hash($"{ha1}:{Nonce}:{ha2}");
        }
        else
        {
            string? sentQop = Get("qop");
            string? nc = Get("nc");
            string? cnonce = Get("cnonce");
            if (sentQop != qop || nc is null || cnonce is null)
            {
                return Fail("qop, nc, or cnonce missing");
            }

            if (nc.Length != 8 || !uint.TryParse(nc, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _))
            {
                return Fail("nc is not 8 hex digits");
            }

            expected = hash($"{ha1}:{Nonce}:{nc}:{cnonce}:{sentQop}:{ha2}");
        }

        return string.Equals(Get("response"), expected, StringComparison.Ordinal)
            ? new DigestCheck(true, null, parameters)
            : Fail("response does not match the password");
    }

    /// <summary>Parses <c>name=value, name="quoted value"</c> parameters (RFC 2617 section 1.2, auth-param), unquoting values.</summary>
    public static Dictionary<string, string> ParseParameters(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && (text[i] is ',' || char.IsWhiteSpace(text[i])))
            {
                i++;
            }

            int nameStart = i;
            while (i < text.Length && text[i] is not ('=' or ','))
            {
                i++;
            }

            string name = text[nameStart..i].Trim();
            if (i >= text.Length || text[i] != '=')
            {
                if (name.Length > 0)
                {
                    result[name] = string.Empty;
                }

                continue;
            }

            i++;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            var value = new StringBuilder();
            if (i < text.Length && text[i] == '"')
            {
                i++;
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < text.Length)
                    {
                        i++;
                    }

                    value.Append(text[i]);
                    i++;
                }

                i++;
            }
            else
            {
                while (i < text.Length && text[i] != ',')
                {
                    value.Append(text[i]);
                    i++;
                }
            }

            if (name.Length > 0)
            {
                result[name] = value.ToString().Trim();
            }
        }

        return result;
    }
}
