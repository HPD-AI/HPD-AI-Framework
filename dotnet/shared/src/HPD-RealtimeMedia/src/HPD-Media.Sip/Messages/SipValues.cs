#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>A CSeq value (RFC 3261 section 20.16): a 32-bit sequence number and the request method.</summary>
/// <param name="Number">The sequence number.</param>
/// <param name="Method">The method.</param>
public readonly record struct SipCSeq(uint Number, SipMethod Method)
{
    /// <summary>Parses <c>1*DIGIT LWS Method</c>. Numbers above 2^32-1 fail (RFC 4475 section 3.1.2.4).</summary>
    public static bool TryParse(ReadOnlySpan<char> text, out SipCSeq value)
    {
        value = default;
        if (!SipCSeqSyntax.TryScan(text, out SipTextRange number, out SipTextRange method) ||
            !SipTextScanner.TryParseUInt32(number.Slice(text), out uint sequence) ||
            !SipMethod.TryParse(method.Slice(text), out SipMethod parsed))
        {
            return false;
        }

        value = new SipCSeq(sequence, parsed);
        return true;
    }

    /// <summary>Returns <c>Number Method</c>.</summary>
    public override string ToString() => Number.ToString(CultureInfo.InvariantCulture) + " " + Method.Name;
}

/// <summary>Scans a CSeq value without allocating.</summary>
internal static class SipCSeqSyntax
{
    /// <summary>Finds the number and method of a CSeq value; whitespace between them is required.</summary>
    public static bool TryScan(ReadOnlySpan<char> text, out SipTextRange number, out SipTextRange method)
    {
        var scanner = new SipTextScanner(text);
        method = default;
        scanner.SkipLws();
        int start = scanner.Position;
        while (!scanner.AtEnd && SipTextScanner.IsDigit(scanner.Current))
        {
            scanner.Position++;
        }

        number = new SipTextRange(start, scanner.Position - start);
        if (number.Length == 0 || !scanner.SkipLws() || !scanner.TryReadToken(out method))
        {
            return false;
        }

        scanner.SkipLws();
        return scanner.AtEnd;
    }
}

/// <summary>A media type with parameters (RFC 3261 section 20.15): the value of Content-Type and of each Accept entry.</summary>
public sealed class SipMediaType
{
    /// <summary>Creates a media type.</summary>
    /// <exception cref="ArgumentException">The type or subtype is not a token.</exception>
    public SipMediaType(string type, string subtype, SipParameters? parameters = null)
    {
        if (!SipTextScanner.IsToken(type) || !SipTextScanner.IsToken(subtype))
        {
            throw new ArgumentException("The type and subtype must be tokens.");
        }

        Type = type;
        Subtype = subtype;
        Parameters = parameters ?? SipParameters.Empty;
    }

    /// <summary>Gets <c>application/sdp</c>.</summary>
    public static SipMediaType ApplicationSdp { get; } = new("application", "sdp");

    /// <summary>Gets the type, such as <c>application</c>.</summary>
    public string Type { get; }

    /// <summary>Gets the subtype, such as <c>sdp</c>.</summary>
    public string Subtype { get; }

    /// <summary>Gets the parameters, values as written.</summary>
    public SipParameters Parameters { get; }

    /// <summary>Gets <c>type/subtype</c> without parameters.</summary>
    public string MediaType => Type + "/" + Subtype;

    /// <summary>Gets whether the type and subtype equal <paramref name="type"/> and <paramref name="subtype"/> (ASCII case-insensitive).</summary>
    public bool Is(string type, string subtype) =>
        Type.Equals(type, StringComparison.OrdinalIgnoreCase) && Subtype.Equals(subtype, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets whether this range (an Accept entry, possibly with <c>*</c> wildcards) accepts <paramref name="mediaType"/>.</summary>
    public bool Accepts(SipMediaType mediaType)
    {
        ArgumentNullException.ThrowIfNull(mediaType);
        if (Type == "*")
        {
            return true;
        }

        return Type.Equals(mediaType.Type, StringComparison.OrdinalIgnoreCase) &&
               (Subtype == "*" || Subtype.Equals(mediaType.Subtype, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Parses <c>type "/" subtype *( SEMI m-parameter )</c>.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipMediaType? value) =>
        TryParse(text, strict: false, out value);

    /// <summary>Returns <c>type/subtype;params</c>.</summary>
    public override string ToString()
    {
        var builder = new StringBuilder(MediaType);
        Parameters.AppendHeaderForm(builder);
        return builder.ToString();
    }

    internal static bool TryParse(ReadOnlySpan<char> text, bool strict, [NotNullWhen(true)] out SipMediaType? value)
    {
        value = null;
        var parameters = new List<SipParameter>();
        if (!SipMediaTypeSyntax.TryScan(text, strict, parameters, out SipTextRange type, out SipTextRange subtype))
        {
            return false;
        }

        value = new SipMediaType(type.Slice(text).ToString(), subtype.Slice(text).ToString(), SipParameters.FromList(parameters));
        return true;
    }
}

/// <summary>Scans a media type without allocating.</summary>
internal static class SipMediaTypeSyntax
{
    /// <summary>Scans <c>type / subtype *( ; param )</c>; type and subtype may be <c>*</c> (Accept ranges are tokens too).</summary>
    public static bool TryScan(ReadOnlySpan<char> text, bool strict, List<SipParameter>? parameters, out SipTextRange type, out SipTextRange subtype)
    {
        var scanner = new SipTextScanner(text);
        subtype = default;
        scanner.SkipLws();
        if (!scanner.TryReadToken(out type) || !scanner.TryConsumeSeparator('/') || !scanner.TryReadToken(out subtype))
        {
            return false;
        }

        return SipParameterSyntax.TryScan(ref scanner, strict, SipParameterSyntax.DefaultMaxParameters, parameters, out _, out _);
    }
}

/// <summary>A Reason value (RFC 3326): why a request was sent, as a Q.850 or SIP cause.</summary>
/// <param name="Protocol">The protocol token: <c>Q.850</c>, <c>SIP</c>, or another.</param>
/// <param name="Cause">The cause code.</param>
/// <param name="Text">The human-readable text, or null.</param>
public sealed record SipReason(string Protocol, int Cause, string? Text)
{
    /// <summary>Parses <c>protocol ;cause=n [;text="..."]</c>.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipReason? value)
    {
        value = null;
        if (!SipTokenWithParameters.TryParse(text, out string? protocol, out SipParameters? parameters) ||
            parameters["cause"] is not { } causeText ||
            !int.TryParse(causeText, NumberStyles.None, CultureInfo.InvariantCulture, out int cause))
        {
            return false;
        }

        value = new SipReason(protocol, cause, parameters.GetUnquoted("text"));
        return true;
    }

    /// <summary>Returns <c>Protocol;cause=n;text="..."</c>.</summary>
    public override string ToString()
    {
        string result = Protocol + ";cause=" + Cause.ToString(CultureInfo.InvariantCulture);
        return Text is null ? result : result + ";text=" + SipTextScanner.Quote(Text);
    }
}

/// <summary>A Warning value (RFC 3261 section 20.43): a three-digit code, the agent, and a quoted text.</summary>
/// <param name="Code">The warn-code, 100-999.</param>
/// <param name="Agent">The warn-agent (host[:port] or pseudonym).</param>
/// <param name="Text">The warn-text, unquoted.</param>
public sealed record SipWarning(int Code, string Agent, string Text)
{
    /// <summary>Parses <c>3DIGIT SP agent SP quoted-string</c>; a code that is not exactly three digits fails (RFC 4475 section 3.1.2.5).</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipWarning? value)
    {
        value = null;
        var scanner = new SipTextScanner(text);
        scanner.SkipLws();
        int start = scanner.Position;
        while (!scanner.AtEnd && SipTextScanner.IsDigit(scanner.Current))
        {
            scanner.Position++;
        }

        if (scanner.Position - start != 3 || !scanner.SkipLws())
        {
            return false;
        }

        int code = int.Parse(text.Slice(start, 3), NumberStyles.None, CultureInfo.InvariantCulture);
        int agentStart = scanner.Position;
        while (!scanner.AtEnd && !SipTextScanner.IsLws(scanner.Current))
        {
            scanner.Position++;
        }

        ReadOnlySpan<char> agent = text[agentStart..scanner.Position];
        if (agent.IsEmpty || !scanner.SkipLws() || !scanner.TryReadQuotedString(out SipTextRange quoted))
        {
            return false;
        }

        scanner.SkipLws();
        if (!scanner.AtEnd)
        {
            return false;
        }

        value = new SipWarning(code, agent.ToString(), SipTextScanner.Unquote(quoted.Slice(text)));
        return true;
    }

    /// <summary>Returns <c>code agent "text"</c>.</summary>
    public override string ToString() => Code.ToString(CultureInfo.InvariantCulture) + " " + Agent + " " + SipTextScanner.Quote(Text);
}

/// <summary>A Retry-After value (RFC 3261 section 20.33).</summary>
/// <param name="Seconds">The delta-seconds.</param>
/// <param name="Comment">The comment text without parentheses, or null.</param>
/// <param name="Duration">The <c>duration</c> parameter, or null.</param>
public sealed record SipRetryAfter(uint Seconds, string? Comment = null, uint? Duration = null)
{
    /// <summary>Parses <c>delta-seconds [ comment ] *( SEMI retry-param )</c>; values above 2^32-1 fail (RFC 4475 section 3.1.2.5).</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipRetryAfter? value)
    {
        value = null;
        var scanner = new SipTextScanner(text);
        scanner.SkipLws();
        int start = scanner.Position;
        while (!scanner.AtEnd && SipTextScanner.IsDigit(scanner.Current))
        {
            scanner.Position++;
        }

        if (!SipTextScanner.TryParseUInt32(text[start..scanner.Position], out uint seconds))
        {
            return false;
        }

        scanner.SkipLws();
        string? comment = null;
        if (scanner.Current == '(')
        {
            int depth = 0;
            int commentStart = scanner.Position;
            while (!scanner.AtEnd)
            {
                char c = scanner.Current;
                scanner.Position++;
                if (c == '\\')
                {
                    scanner.Position++;
                }
                else if (c == '(')
                {
                    depth++;
                }
                else if (c == ')' && --depth == 0)
                {
                    break;
                }
            }

            if (depth != 0)
            {
                return false;
            }

            comment = text[(commentStart + 1)..(scanner.Position - 1)].ToString();
        }

        var parameters = new List<SipParameter>();
        if (!SipParameterSyntax.TryScan(ref scanner, false, SipParameterSyntax.DefaultMaxParameters, parameters, out _, out _))
        {
            return false;
        }

        uint? duration = null;
        foreach (SipParameter parameter in parameters)
        {
            if (parameter.Name.Equals("duration", StringComparison.OrdinalIgnoreCase))
            {
                if (parameter.Value is null || !SipTextScanner.TryParseUInt32(parameter.Value, out uint d))
                {
                    return false;
                }

                duration = d;
            }
        }

        value = new SipRetryAfter(seconds, comment, duration);
        return true;
    }

    /// <summary>Returns <c>seconds [(comment)] [;duration=n]</c>.</summary>
    public override string ToString()
    {
        var builder = new StringBuilder(Seconds.ToString(CultureInfo.InvariantCulture));
        if (Comment is not null)
        {
            builder.Append(" (").Append(Comment).Append(')');
        }

        if (Duration is uint duration)
        {
            builder.Append(";duration=").Append(duration.ToString(CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }
}

/// <summary>Which side refreshes a session (RFC 4028 section 4).</summary>
public enum SipSessionRefresher
{
    /// <summary>The UAC of the refreshing transaction.</summary>
    Uac = 0,

    /// <summary>The UAS of the refreshing transaction.</summary>
    Uas = 1
}

/// <summary>A Session-Expires value (RFC 4028 section 4).</summary>
/// <param name="DeltaSeconds">The session interval in seconds.</param>
/// <param name="Refresher">The <c>refresher</c> parameter, or null when absent.</param>
public sealed record SipSessionExpires(uint DeltaSeconds, SipSessionRefresher? Refresher = null)
{
    /// <summary>Parses <c>delta-seconds *( SEMI se-params )</c>; an unknown refresher value fails.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipSessionExpires? value)
    {
        value = null;
        if (!SipNumberWithParameters.TryParse(text, out uint seconds, out SipParameters? parameters))
        {
            return false;
        }

        SipSessionRefresher? refresher = null;
        if (parameters.TryGetValue("refresher", out string? who))
        {
            if (string.Equals(who, "uac", StringComparison.OrdinalIgnoreCase))
            {
                refresher = SipSessionRefresher.Uac;
            }
            else if (string.Equals(who, "uas", StringComparison.OrdinalIgnoreCase))
            {
                refresher = SipSessionRefresher.Uas;
            }
            else
            {
                return false;
            }
        }

        value = new SipSessionExpires(seconds, refresher);
        return true;
    }

    /// <summary>Returns <c>seconds[;refresher=uac|uas]</c>.</summary>
    public override string ToString()
    {
        string result = DeltaSeconds.ToString(CultureInfo.InvariantCulture);
        return Refresher switch
        {
            SipSessionRefresher.Uac => result + ";refresher=uac",
            SipSessionRefresher.Uas => result + ";refresher=uas",
            _ => result
        };
    }
}

/// <summary>A Min-SE value (RFC 4028 section 5).</summary>
/// <param name="Seconds">The minimum session interval in seconds.</param>
public sealed record SipMinSE(uint Seconds)
{
    /// <summary>Parses <c>delta-seconds *( SEMI generic-param )</c>.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipMinSE? value)
    {
        value = SipNumberWithParameters.TryParse(text, out uint seconds, out _) ? new SipMinSE(seconds) : null;
        return value is not null;
    }

    /// <inheritdoc />
    public override string ToString() => Seconds.ToString(CultureInfo.InvariantCulture);
}

/// <summary>An RSeq value (RFC 3262 section 7.1).</summary>
/// <param name="Value">The response sequence number.</param>
public readonly record struct SipRSeq(uint Value)
{
    /// <summary>Parses <c>1*DIGIT</c> (1 to 2^32-1).</summary>
    public static bool TryParse(ReadOnlySpan<char> text, out SipRSeq value)
    {
        bool ok = SipTextScanner.TryParseUInt32(SipTextScanner.TrimLws(text), out uint number) && number != 0;
        value = new SipRSeq(number);
        return ok;
    }

    /// <inheritdoc />
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A RAck value (RFC 3262 section 7.2): the acknowledged RSeq and the CSeq of the INVITE.</summary>
/// <param name="RSeq">The response sequence number acknowledged.</param>
/// <param name="CSeqNumber">The CSeq number of the request the response belongs to.</param>
/// <param name="Method">The method of that request.</param>
public readonly record struct SipRAck(uint RSeq, uint CSeqNumber, SipMethod Method)
{
    /// <summary>Parses <c>response-num LWS CSeq-num LWS Method</c>.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, out SipRAck value)
    {
        value = default;
        ReadOnlySpan<char> trimmed = SipTextScanner.TrimLws(text);
        int space = trimmed.IndexOfAny(' ', '\t');
        if (space <= 0 ||
            !SipTextScanner.TryParseUInt32(trimmed[..space], out uint rseq) ||
            rseq == 0 ||
            !SipCSeq.TryParse(trimmed[space..], out SipCSeq cseq))
        {
            return false;
        }

        value = new SipRAck(rseq, cseq.Number, cseq.Method);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() =>
        RSeq.ToString(CultureInfo.InvariantCulture) + " " + CSeqNumber.ToString(CultureInfo.InvariantCulture) + " " + Method.Name;
}

/// <summary>An Event value (RFC 6665 section 8.2.1): the event package and its <c>id</c>.</summary>
/// <param name="Package">The event type, such as <c>refer</c>.</param>
/// <param name="Id">The <c>id</c> parameter, or null.</param>
/// <param name="Parameters">All parameters, values as written.</param>
public sealed record SipEvent(string Package, string? Id, SipParameters Parameters)
{
    /// <summary>Parses <c>event-type *( SEMI event-param )</c>.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipEvent? value)
    {
        value = SipTokenWithParameters.TryParse(text, out string? package, out SipParameters? parameters)
            ? new SipEvent(package, parameters["id"], parameters)
            : null;
        return value is not null;
    }

    /// <inheritdoc />
    public override string ToString() => Package + Parameters;
}

/// <summary>A Subscription-State value (RFC 6665 section 8.2.3).</summary>
/// <param name="State">The state: <c>active</c>, <c>pending</c>, <c>terminated</c>, or an extension.</param>
/// <param name="Reason">The <c>reason</c> parameter, or null.</param>
/// <param name="Expires">The <c>expires</c> parameter, or null.</param>
/// <param name="RetryAfter">The <c>retry-after</c> parameter, or null.</param>
/// <param name="Parameters">All parameters, values as written.</param>
public sealed record SipSubscriptionState(string State, string? Reason, uint? Expires, uint? RetryAfter, SipParameters Parameters)
{
    /// <summary>Gets whether the state is <c>terminated</c>.</summary>
    public bool IsTerminated => State.Equals("terminated", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses <c>substate-value *( SEMI subexp-params )</c>; malformed <c>expires</c> or <c>retry-after</c> fail.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipSubscriptionState? value)
    {
        value = null;
        if (!SipTokenWithParameters.TryParse(text, out string? state, out SipParameters? parameters))
        {
            return false;
        }

        uint? expires = null;
        uint? retryAfter = null;
        if (parameters.TryGetValue("expires", out string? expiresText))
        {
            if (expiresText is null || !SipTextScanner.TryParseUInt32(expiresText, out uint e))
            {
                return false;
            }

            expires = e;
        }

        if (parameters.TryGetValue("retry-after", out string? retryText))
        {
            if (retryText is null || !SipTextScanner.TryParseUInt32(retryText, out uint r))
            {
                return false;
            }

            retryAfter = r;
        }

        value = new SipSubscriptionState(state, parameters["reason"], expires, retryAfter, parameters);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => State + Parameters;
}

/// <summary>A Replaces value (RFC 3891 section 6.1): the dialog to replace.</summary>
/// <param name="CallId">The Call-ID of the dialog.</param>
/// <param name="ToTag">The <c>to-tag</c>: the tag of the replaced dialog's remote party as the sender of Replaces sees it.</param>
/// <param name="FromTag">The <c>from-tag</c>.</param>
/// <param name="EarlyOnly">Whether <c>early-only</c> is present.</param>
public sealed record SipReplaces(string CallId, string ToTag, string FromTag, bool EarlyOnly = false)
{
    /// <summary>Parses <c>callid *( SEMI replaces-param )</c>; <c>to-tag</c> and <c>from-tag</c> are required.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipReplaces? value)
    {
        value = null;
        ReadOnlySpan<char> trimmed = SipTextScanner.TrimLws(text);
        int semicolon = trimmed.IndexOf(';');
        ReadOnlySpan<char> callId = SipTextScanner.TrimLws(semicolon < 0 ? trimmed : trimmed[..semicolon]);
        if (!SipCallIdSyntax.IsValid(callId) || semicolon < 0)
        {
            return false;
        }

        var parameters = new List<SipParameter>();
        var scanner = new SipTextScanner(trimmed) { Position = semicolon };
        if (!SipParameterSyntax.TryScan(ref scanner, false, SipParameterSyntax.DefaultMaxParameters, parameters, out _, out _))
        {
            return false;
        }

        SipParameters list = SipParameters.FromList(parameters);
        if (list["to-tag"] is not { } toTag || list["from-tag"] is not { } fromTag)
        {
            return false;
        }

        value = new SipReplaces(callId.ToString(), toTag, fromTag, list.Contains("early-only"));
        return true;
    }

    /// <summary>Returns <c>callid;to-tag=...;from-tag=...[;early-only]</c>.</summary>
    public override string ToString() =>
        CallId + ";to-tag=" + ToTag + ";from-tag=" + FromTag + (EarlyOnly ? ";early-only" : string.Empty);
}

/// <summary>A Refer-To value (RFC 3515 section 2.1), with the Replaces header embedded in its URI (RFC 3891 section 6.2) when present.</summary>
/// <param name="Address">The refer target.</param>
public sealed record SipReferTo(SipNameAddress Address)
{
    /// <summary>Gets the Replaces carried as a URI header of the target, or null when absent or malformed.</summary>
    public SipReplaces? Replaces =>
        Address.Uri.Headers["Replaces"] is { } replaces && SipReplaces.TryParse(replaces, out SipReplaces? value) ? value : null;

    /// <summary>Parses a Refer-To value (name-addr or addr-spec with parameters).</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipReferTo? value)
    {
        value = SipNameAddress.TryParse(text, out SipNameAddress? address) ? new SipReferTo(address) : null;
        return value is not null;
    }

    /// <inheritdoc />
    public override string ToString() => Address.ToString();
}

/// <summary>A Privacy value (RFC 3323 section 4.2): privacy types separated by semicolons.</summary>
/// <param name="Values">The priv-values in order, as written.</param>
public sealed record SipPrivacy(IReadOnlyList<string> Values)
{
    /// <summary>Gets whether <c>id</c> is requested (RFC 3325 section 9.3).</summary>
    public bool Id => Has("id");

    /// <summary>Gets whether <c>header</c> is requested.</summary>
    public bool Header => Has("header");

    /// <summary>Gets whether <c>session</c> is requested.</summary>
    public bool Session => Has("session");

    /// <summary>Gets whether <c>user</c> is requested.</summary>
    public bool User => Has("user");

    /// <summary>Gets whether <c>critical</c> is requested.</summary>
    public bool Critical => Has("critical");

    /// <summary>Gets whether <c>none</c> is requested.</summary>
    public bool None => Has("none");

    /// <summary>Gets whether <paramref name="value"/> is present (ASCII case-insensitive).</summary>
    public bool Has(string value) => Values.Any(v => v.Equals(value, StringComparison.OrdinalIgnoreCase));

    /// <summary>Parses <c>priv-value *( ";" priv-value )</c>.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipPrivacy? value)
    {
        value = null;
        var values = new List<string>();
        foreach (Range range in SipTextScanner.TrimLws(text).Split(';'))
        {
            ReadOnlySpan<char> item = SipTextScanner.TrimLws(SipTextScanner.TrimLws(text)[range]);
            if (!SipTextScanner.IsToken(item))
            {
                return false;
            }

            values.Add(item.ToString());
        }

        value = new SipPrivacy(values);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => string.Join(';', Values);
}

/// <summary>A Remote-Party-ID value (draft-ietf-sip-privacy-04, still sent by Cisco equipment and some carriers).</summary>
/// <param name="Address">The identity.</param>
public sealed record SipRemotePartyId(SipNameAddress Address)
{
    /// <summary>Gets the <c>party</c> parameter (<c>calling</c> or <c>called</c>), or null.</summary>
    public string? Party => Address.Parameters["party"];

    /// <summary>Gets the <c>screen</c> parameter (<c>yes</c> or <c>no</c>), or null.</summary>
    public string? Screen => Address.Parameters["screen"];

    /// <summary>Gets the <c>privacy</c> parameter (<c>full</c>, <c>name</c>, <c>uri</c>, <c>off</c>), or null.</summary>
    public string? Privacy => Address.Parameters["privacy"];

    /// <summary>Gets the <c>id-type</c> parameter, or null.</summary>
    public string? IdType => Address.Parameters["id-type"];

    /// <summary>Parses a Remote-Party-ID value.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipRemotePartyId? value)
    {
        value = SipNameAddress.TryParse(text, out SipNameAddress? address) ? new SipRemotePartyId(address) : null;
        return value is not null;
    }

    /// <inheritdoc />
    public override string ToString() => Address.ToString();
}

/// <summary>A Diversion value (RFC 5806): an address the call was diverted from.</summary>
/// <param name="Address">The diverting address.</param>
public sealed record SipDiversion(SipNameAddress Address)
{
    /// <summary>Gets the <c>reason</c> parameter (unquoted), or null.</summary>
    public string? Reason => Address.Parameters.GetUnquoted("reason");

    /// <summary>Gets the <c>counter</c> parameter, or null when absent or not a number.</summary>
    public int? Counter => int.TryParse(Address.Parameters["counter"], NumberStyles.None, CultureInfo.InvariantCulture, out int c) ? c : null;

    /// <summary>Gets the <c>limit</c> parameter, or null when absent or not a number.</summary>
    public int? Limit => int.TryParse(Address.Parameters["limit"], NumberStyles.None, CultureInfo.InvariantCulture, out int l) ? l : null;

    /// <summary>Gets the <c>privacy</c> parameter (unquoted), or null.</summary>
    public string? Privacy => Address.Parameters.GetUnquoted("privacy");

    /// <summary>Gets the <c>screen</c> parameter (unquoted), or null.</summary>
    public string? Screen => Address.Parameters.GetUnquoted("screen");

    /// <summary>Parses a Diversion value.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipDiversion? value)
    {
        value = SipNameAddress.TryParse(text, out SipNameAddress? address) ? new SipDiversion(address) : null;
        return value is not null;
    }

    /// <inheritdoc />
    public override string ToString() => Address.ToString();
}

/// <summary>A Content-Disposition value (RFC 3261 section 20.11).</summary>
/// <param name="Type">The disposition type: <c>session</c>, <c>render</c>, <c>icon</c>, <c>alert</c>, or an extension.</param>
/// <param name="Parameters">The parameters (<c>handling</c> and extensions), values as written.</param>
public sealed record SipContentDisposition(string Type, SipParameters Parameters)
{
    /// <summary>Gets whether <c>handling=optional</c> is present (otherwise the body is required, RFC 3261 section 20.11).</summary>
    public bool IsOptional => string.Equals(Parameters["handling"], "optional", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses <c>disp-type *( SEMI disp-param )</c>.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipContentDisposition? value)
    {
        value = SipTokenWithParameters.TryParse(text, out string? type, out SipParameters? parameters)
            ? new SipContentDisposition(type, parameters)
            : null;
        return value is not null;
    }

    /// <inheritdoc />
    public override string ToString() => Type + Parameters;
}

/// <summary>A Timestamp value (RFC 3261 section 20.38), kept as written so a 100 Trying can echo it (section 8.2.6.1).</summary>
/// <param name="Value">The timestamp.</param>
/// <param name="Delay">The delay, or null.</param>
public sealed record SipTimestamp(string Value, string? Delay = null)
{
    /// <summary>Parses <c>1*DIGIT [ "." *DIGIT ] [ LWS delay ]</c>.</summary>
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out SipTimestamp? value)
    {
        value = null;
        ReadOnlySpan<char> trimmed = SipTextScanner.TrimLws(text);
        int space = trimmed.IndexOfAny(' ', '\t');
        ReadOnlySpan<char> stamp = space < 0 ? trimmed : trimmed[..space];
        ReadOnlySpan<char> delay = space < 0 ? default : SipTextScanner.TrimLws(trimmed[space..]);
        if (!IsDecimal(stamp, requireLeadingDigit: true) || (space >= 0 && !IsDecimal(delay, requireLeadingDigit: false)))
        {
            return false;
        }

        value = new SipTimestamp(stamp.ToString(), space < 0 ? null : delay.ToString());
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Delay is null ? Value : Value + " " + Delay;

    private static bool IsDecimal(ReadOnlySpan<char> text, bool requireLeadingDigit)
    {
        if (text.IsEmpty || (requireLeadingDigit && !SipTextScanner.IsDigit(text[0])))
        {
            return false;
        }

        bool dot = false;
        foreach (char c in text)
        {
            if (c == '.' && !dot)
            {
                dot = true;
            }
            else if (!SipTextScanner.IsDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Shared parsing of <c>token *( SEMI param )</c> values.</summary>
internal static class SipTokenWithParameters
{
    public static bool TryParse(ReadOnlySpan<char> text, [NotNullWhen(true)] out string? token, [NotNullWhen(true)] out SipParameters? parameters)
    {
        token = null;
        parameters = null;
        var scanner = new SipTextScanner(text);
        scanner.SkipLws();
        if (!scanner.TryReadToken(out SipTextRange range))
        {
            return false;
        }

        var list = new List<SipParameter>();
        if (!SipParameterSyntax.TryScan(ref scanner, false, SipParameterSyntax.DefaultMaxParameters, list, out _, out _))
        {
            return false;
        }

        token = range.Slice(text).ToString();
        parameters = SipParameters.FromList(list);
        return true;
    }
}

/// <summary>Shared parsing of <c>delta-seconds *( SEMI param )</c> values.</summary>
internal static class SipNumberWithParameters
{
    public static bool TryParse(ReadOnlySpan<char> text, out uint number, [NotNullWhen(true)] out SipParameters? parameters)
    {
        number = 0;
        parameters = null;
        var scanner = new SipTextScanner(text);
        scanner.SkipLws();
        int start = scanner.Position;
        while (!scanner.AtEnd && SipTextScanner.IsDigit(scanner.Current))
        {
            scanner.Position++;
        }

        var list = new List<SipParameter>();
        if (!SipTextScanner.TryParseUInt32(text[start..scanner.Position], out number) ||
            !SipParameterSyntax.TryScan(ref scanner, false, SipParameterSyntax.DefaultMaxParameters, list, out _, out _))
        {
            return false;
        }

        parameters = SipParameters.FromList(list);
        return true;
    }
}

/// <summary>Call-ID syntax (RFC 3261 section 25.1: <c>word [ "@" word ]</c>).</summary>
internal static class SipCallIdSyntax
{
    /// <summary>
    /// Gets whether <paramref name="callId"/> is a valid Call-ID. Real peers put characters outside RFC 3261's word set into
    /// Call-IDs (base64 '=' padding, '#', '&amp;'), so any visible ASCII or UTF-8 octet is accepted; whitespace, control
    /// characters, and an empty value are not.
    /// </summary>
    public static bool IsValid(ReadOnlySpan<char> callId)
    {
        if (callId.IsEmpty)
        {
            return false;
        }

        foreach (char c in callId)
        {
            if (c <= 0x20 || c == 0x7F)
            {
                return false;
            }
        }

        return true;
    }
}
