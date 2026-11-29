#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// One History-Info entry (RFC 7044 section 5): a Request-URI the request was sent to on its way to us, with its position in
/// the retargeting tree, how it was reached, and the response that made the request move on.
/// </summary>
/// <param name="Address">The entry as received: the hi-targeted-to-uri (with any embedded Reason and Privacy headers) and its parameters.</param>
public sealed record SipHistoryInfoEntry(SipNameAddress Address)
{
    /// <summary>Gets the targeted Request-URI without the headers embedded in it.</summary>
    public SipUri Target => Address.Uri.Headers.Count == 0 || !Address.Uri.IsSip
        ? Address.Uri
        : Address.Uri.WithHeaders(SipParameters.Empty);

    /// <summary>
    /// Gets the <c>index</c> (dot-separated numbers, such as <c>1.1.2</c>, giving the entry's place in the tree of forwards and
    /// retargets), or null when the entry has none (entries written for RFC 4244 sometimes omit it).
    /// </summary>
    public string? Index => Address.Parameters["index"];

    /// <summary>Gets the <c>rc</c> parameter: the index of the entry this one retargeted from while the target user stayed the same, or null.</summary>
    public string? Rc => Address.Parameters["rc"];

    /// <summary>Gets the <c>mp</c> parameter: the index of the entry this one was mapped from when the request moved to another user, or null.</summary>
    public string? Mp => Address.Parameters["mp"];

    /// <summary>Gets the <c>np</c> parameter: the index of the entry whose Request-URI this one copied unchanged, or null.</summary>
    public string? Np => Address.Parameters["np"];

    /// <summary>Gets the Reason embedded in the URI (<c>?Reason=SIP%3Bcause%3D486</c>): why the request left this target; or null.</summary>
    public SipReason? Reason =>
        Address.Uri.Headers["Reason"] is { } text && SipReason.TryParse(text, out SipReason? reason) ? reason : null;

    /// <summary>Gets whether the entry asks for anonymization (<c>Privacy=history</c> embedded in the URI, RFC 7044 section 10.1).</summary>
    public bool IsPrivate =>
        Address.Uri.Headers["Privacy"] is { } text && SipPrivacy.TryParse(text, out SipPrivacy? privacy) && privacy.Has("history");

    /// <summary>
    /// Parses one hi-entry: <c>name-addr *(SEMI hi-param)</c>. The <c>index</c>, <c>rc</c>, <c>mp</c>, and <c>np</c>
    /// parameters, when present, must be index values (<c>number *("." number)</c>, numbers without leading zeros).
    /// </summary>
    /// <param name="text">One History-Info value (a header line holds several, separated by commas).</param>
    /// <param name="entry">The entry.</param>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipHistoryInfoEntry? entry)
    {
        entry = null;
        if (!SipNameAddress.TryParse(text.Trim(), out SipNameAddress? address))
        {
            return false;
        }

        foreach (string name in (ReadOnlySpan<string>)["index", "rc", "mp", "np"])
        {
            if (address.Parameters.TryGetValue(name, out string? value) && !IsIndexValue(value))
            {
                return false;
            }
        }

        entry = new SipHistoryInfoEntry(address);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Address.ToString();

    // index-val = number *("." number); number = [ %x31-39 *DIGIT ] DIGIT (RFC 7044 section 5)
    private static bool IsIndexValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (Range range in value.AsSpan().Split('.'))
        {
            ReadOnlySpan<char> number = value.AsSpan()[range];
            if (number.IsEmpty || (number.Length > 1 && number[0] == '0'))
            {
                return false;
            }

            foreach (char c in number)
            {
                if (c is < '0' or > '9')
                {
                    return false;
                }
            }
        }

        return true;
    }
}
