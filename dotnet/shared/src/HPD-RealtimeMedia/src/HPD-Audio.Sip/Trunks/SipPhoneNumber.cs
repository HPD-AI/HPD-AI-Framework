#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Text;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>
/// A telephone number, normalized for comparison and formatting (RFC 3966): a global number (<c>+15551234567</c>) or a
/// local number with an optional <c>phone-context</c> (<c>7042;phone-context=example.com</c>,
/// <c>863-1234;phone-context=+1-914-555</c>).
/// </summary>
/// <remarks>
/// <para>
/// Parsing strips the visual separators <c>- . ( )</c> (RFC 3966 section 5.1.1) and, in text typed by people, spaces; keeps
/// a leading <c>+</c>; and accepts <c>tel:</c> URIs and the <c>ext</c> and <c>phone-context</c> parameters. Free text and
/// SIP user parts without <c>user=phone</c> hold decimal digits, <c>*</c>, and <c>#</c>; <c>tel:</c> URIs and
/// <c>user=phone</c> user parts may also hold the hexadecimal digits RFC 3966 allows in local numbers. A global number has
/// 1 to 15 digits (ITU-T E.164).
/// </para>
/// <para>
/// <see cref="Equals(SipPhoneNumber?)"/> is the exact RFC 3966 section 4 comparison. <see cref="Matches"/> is the looser
/// comparison trunks use: digits only, so <c>+15551234567</c>, <c>15551234567</c> (Telnyx sends numbers without the plus by
/// default), and <c>tel:+1-555-123-4567</c> match. A national number without its country code (<c>5551234567</c>) never
/// matches an E.164 number unless a default country code is given.
/// </para>
/// </remarks>
public sealed class SipPhoneNumber : IEquatable<SipPhoneNumber>
{
    /// <summary>The most digits of an E.164 number (ITU-T E.164 section 6).</summary>
    public const int MaxE164Digits = 15;

    private const int MaxLocalDigits = 32;

    private SipPhoneNumber(string digits, bool isGlobal, string? phoneContext, string? extension)
    {
        Digits = digits;
        IsGlobal = isGlobal;
        PhoneContext = phoneContext;
        Extension = extension;
    }

    /// <summary>
    /// Gets the digits without the plus or separators: decimal digits for a global number; for a local number decimal
    /// digits, <c>*</c>, <c>#</c>, and upper-case <c>A</c>-<c>F</c>.
    /// </summary>
    public string Digits { get; }

    /// <summary>Gets whether the number was written with a leading <c>+</c> (an RFC 3966 global number).</summary>
    public bool IsGlobal { get; }

    /// <summary>
    /// Gets the <c>phone-context</c> of a local number, normalized: <c>+</c> and digits for a number prefix, or a lower-case
    /// domain name; null when absent and always null for global numbers.
    /// </summary>
    public string? PhoneContext { get; }

    /// <summary>Gets the <c>ext</c> parameter's digits, or null. Extensions do not take part in <see cref="Matches"/>.</summary>
    public string? Extension { get; }

    /// <summary>Gets whether <see cref="Digits"/> holds only decimal digits.</summary>
    public bool IsDecimal => IsAllDecimal(Digits);

    /// <summary>
    /// Gets the E.164 digits (without the plus) when the number states them: a global number, or a local number whose
    /// <c>phone-context</c> is a number prefix (RFC 3966 section 5.1.5); otherwise null.
    /// </summary>
    public string? E164Digits
    {
        get
        {
            if (IsGlobal)
            {
                return Digits;
            }

            if (PhoneContext is ['+', ..] && IsDecimal)
            {
                string digits = string.Concat(PhoneContext.AsSpan(1), Digits);
                return digits.Length <= MaxE164Digits ? digits : null;
            }

            return null;
        }
    }

    /// <summary>
    /// Parses a number written by people or configuration: <c>+1 (555) 123-4567</c>, <c>15551234567</c>,
    /// <c>tel:+1-555-123-4567</c>, <c>8631234;phone-context=+1-914-555</c>.
    /// </summary>
    /// <param name="text">The number text.</param>
    /// <param name="number">The parsed number.</param>
    /// <returns>Whether <paramref name="text"/> is a telephone number.</returns>
    public static bool TryParse(string? text, [NotNullWhen(true)] out SipPhoneNumber? number)
    {
        number = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            return SipUri.TryParse(span, out SipUri? uri) && uri.Scheme == SipUriScheme.Tel && TryFromUri(uri, out number);
        }

        return TryParseSubscriber(span, allowHex: false, allowSpaces: true, out number);
    }

    /// <summary>Parses a number or throws <see cref="FormatException"/>.</summary>
    /// <param name="text">The number text.</param>
    public static SipPhoneNumber Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, out SipPhoneNumber? number) ? number : throw new FormatException($"'{text}' is not a telephone number.");
    }

    /// <summary>
    /// Reads the number of a URI: the subscriber of a <c>tel:</c> URI (RFC 3966) or the user part of a <c>sip:</c>/<c>sips:</c>
    /// URI that is a telephone number (with <c>user=phone</c> the user part is an RFC 3966 telephone-subscriber, RFC 3261
    /// section 19.1.6; without it, decimal digits with an optional plus, as trunks send). <c>sip:anonymous@...</c> and other
    /// names are not numbers.
    /// </summary>
    /// <param name="uri">The URI.</param>
    /// <param name="number">The number.</param>
    /// <returns>Whether the URI carries a telephone number.</returns>
    public static bool TryFromUri(SipUri? uri, [NotNullWhen(true)] out SipPhoneNumber? number)
    {
        number = null;
        if (uri is null)
        {
            return false;
        }

        switch (uri.Scheme)
        {
            case SipUriScheme.Tel:
                if (uri.Opaque is not { Length: > 0 } subscriber ||
                    !TryParseSubscriber(subscriber, allowHex: true, allowSpaces: false, out SipPhoneNumber? parsed))
                {
                    return false;
                }

                string? context = parsed.PhoneContext;
                string? extension = parsed.Extension;
                if (!parsed.IsGlobal && uri.Parameters["phone-context"] is { } contextText)
                {
                    if (!TryNormalizeContext(contextText, out context))
                    {
                        return false;
                    }
                }

                if (uri.Parameters["ext"] is { } extensionText)
                {
                    if (!TryNormalizeExtension(extensionText, out extension))
                    {
                        return false;
                    }
                }

                number = new SipPhoneNumber(parsed.Digits, parsed.IsGlobal, parsed.IsGlobal ? null : context, extension);
                return true;

            case SipUriScheme.Sip or SipUriScheme.Sips:
                if (uri.User is not { Length: > 0 } user)
                {
                    return false;
                }

                bool userPhone = string.Equals(uri.Parameters["user"], "phone", StringComparison.OrdinalIgnoreCase);
                return TryParseSubscriber(user, allowHex: userPhone, allowSpaces: false, out number);

            default:
                return false;
        }
    }

    /// <summary>Gets whether <paramref name="countryCode"/> is an ITU-T E.164 country code: 1 to 3 digits, not starting with 0.</summary>
    /// <param name="countryCode">The country code without a plus, such as <c>1</c> or <c>44</c>.</param>
    public static bool IsValidCountryCode(string? countryCode) =>
        countryCode is { Length: >= 1 and <= 3 } && countryCode[0] != '0' && IsAllDecimal(countryCode);

    /// <summary>
    /// Compares two numbers by digits, as trunks do. Global numbers, local numbers with a number-prefix context, and
    /// decimal numbers without a plus (taken as E.164 digits) match when their digits are equal; with
    /// <paramref name="defaultCountryCode"/>, a decimal number without a plus also matches as a national number of that
    /// country. Local numbers with a domain context match only the same digits in the same domain. Extensions are ignored.
    /// </summary>
    /// <param name="other">The other number.</param>
    /// <param name="defaultCountryCode">The country code of national numbers written without one (<see cref="SipTrunk.DefaultCountryCode"/>), or null.</param>
    public bool Matches(SipPhoneNumber? other, string? defaultCountryCode = null)
    {
        if (other is null)
        {
            return false;
        }

        if (defaultCountryCode is not null && !IsValidCountryCode(defaultCountryCode))
        {
            throw new ArgumentException("The default country code must be 1 to 3 digits, not starting with 0.", nameof(defaultCountryCode));
        }

        bool thisDomain = HasDomainContext;
        bool otherDomain = other.HasDomainContext;
        if (thisDomain || otherDomain)
        {
            return thisDomain && otherDomain &&
                   string.Equals(Digits, other.Digits, StringComparison.Ordinal) &&
                   string.Equals(PhoneContext, other.PhoneContext, StringComparison.Ordinal);
        }

        string? thisE164 = E164Digits;
        string? otherE164 = other.E164Digits;
        if (thisE164 is not null && otherE164 is not null)
        {
            return string.Equals(thisE164, otherE164, StringComparison.Ordinal);
        }

        if (thisE164 is null && otherE164 is null)
        {
            // Two numbers without a plus or context: the same digits, or one is the other's national form.
            if (!string.Equals(PhoneContext, other.PhoneContext, StringComparison.Ordinal))
            {
                return false;
            }

            return string.Equals(Digits, other.Digits, StringComparison.Ordinal) ||
                   (defaultCountryCode is not null && PhoneContext is null && IsDecimal && other.IsDecimal &&
                    (IsNationalOf(Digits, other.Digits, defaultCountryCode) || IsNationalOf(other.Digits, Digits, defaultCountryCode)));
        }

        SipPhoneNumber bare = thisE164 is null ? this : other;
        string e164 = thisE164 ?? otherE164!;
        if (!bare.IsDecimal || bare.PhoneContext is not null)
        {
            return false;
        }

        return string.Equals(bare.Digits, e164, StringComparison.Ordinal) ||
               (defaultCountryCode is not null && IsNationalOf(bare.Digits, e164, defaultCountryCode));
    }

    // Whether national is e164 without the country code.
    private static bool IsNationalOf(string national, string e164, string countryCode) =>
        e164.Length == countryCode.Length + national.Length &&
        e164.AsSpan().StartsWith(countryCode) &&
        e164.AsSpan(countryCode.Length).SequenceEqual(national);

    /// <summary>
    /// Writes the number for an outbound request. <see cref="SipNumberFormat.E164WithPlus"/> and <see cref="SipNumberFormat.E164"/>
    /// need E.164 digits: a global number, a local number with a number-prefix context, or a decimal number without a plus,
    /// which is a national number of <paramref name="defaultCountryCode"/> when one is given and E.164 digits written
    /// without the plus otherwise. <see cref="SipNumberFormat.AsDialed"/> writes the number as parsed (plus and digits).
    /// </summary>
    /// <param name="format">The format.</param>
    /// <param name="defaultCountryCode">The country code of national numbers, or null.</param>
    /// <param name="text">The formatted number.</param>
    /// <returns>Whether the number can be written in <paramref name="format"/>.</returns>
    public bool TryFormat(SipNumberFormat format, string? defaultCountryCode, [NotNullWhen(true)] out string? text)
    {
        text = null;
        if (defaultCountryCode is not null && !IsValidCountryCode(defaultCountryCode))
        {
            throw new ArgumentException("The default country code must be 1 to 3 digits, not starting with 0.", nameof(defaultCountryCode));
        }

        if (format == SipNumberFormat.AsDialed)
        {
            text = IsGlobal ? "+" + Digits : Digits;
            return true;
        }

        if (format is not (SipNumberFormat.E164WithPlus or SipNumberFormat.E164))
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "The number format is not defined.");
        }

        string? e164 = E164Digits;
        if (e164 is null)
        {
            if (PhoneContext is not null || !IsDecimal)
            {
                return false;
            }

            e164 = defaultCountryCode is null ? Digits : defaultCountryCode + Digits;
            if (e164.Length > MaxE164Digits)
            {
                return false;
            }
        }

        text = format == SipNumberFormat.E164WithPlus ? "+" + e164 : e164;
        return true;
    }

    /// <summary>Writes the number for an outbound request, or throws when it cannot be written in <paramref name="format"/>.</summary>
    /// <param name="format">The format.</param>
    /// <param name="defaultCountryCode">The country code of national numbers, or null.</param>
    /// <exception cref="FormatException">The number has no E.164 form (a local number with a domain context, or one with <c>*</c>, <c>#</c>, or letters).</exception>
    public string Format(SipNumberFormat format, string? defaultCountryCode = null) =>
        TryFormat(format, defaultCountryCode, out string? text)
            ? text
            : throw new FormatException($"The number '{this}' has no E.164 form; dial it with SipNumberFormat.AsDialed or as a SIP URI.");

    /// <inheritdoc />
    public bool Equals([NotNullWhen(true)] SipPhoneNumber? other) =>
        other is not null &&
        IsGlobal == other.IsGlobal &&
        string.Equals(Digits, other.Digits, StringComparison.Ordinal) &&
        string.Equals(PhoneContext, other.PhoneContext, StringComparison.Ordinal) &&
        string.Equals(Extension, other.Extension, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is SipPhoneNumber other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(IsGlobal, Digits, PhoneContext, Extension);

    /// <summary>
    /// Returns the normalized number: <c>+15551234567</c>, <c>15551234567</c>, or a local number with its parameters
    /// (<c>8631234;phone-context=+1914555</c>, <c>1234;ext=56</c>).
    /// </summary>
    public override string ToString()
    {
        var builder = new StringBuilder(Digits.Length + 8);
        if (IsGlobal)
        {
            builder.Append('+');
        }

        builder.Append(Digits);
        if (Extension is not null)
        {
            builder.Append(";ext=").Append(Extension);
        }

        if (PhoneContext is not null)
        {
            builder.Append(";phone-context=").Append(PhoneContext);
        }

        return builder.ToString();
    }

    private bool HasDomainContext => PhoneContext is not null && PhoneContext[0] != '+';

    // telephone-subscriber (RFC 3966 section 3) with the parameters this type keeps (ext, phone-context); isub and other
    // parameters are accepted and dropped. In user parts and free text the parameters follow the number after ';'.
    private static bool TryParseSubscriber(ReadOnlySpan<char> text, bool allowHex, bool allowSpaces, [NotNullWhen(true)] out SipPhoneNumber? number)
    {
        number = null;
        int semicolon = text.IndexOf(';');
        ReadOnlySpan<char> numberText = (semicolon < 0 ? text : text[..semicolon]).Trim();
        if (numberText.IsEmpty)
        {
            return false;
        }

        bool global = numberText[0] == '+';
        var digits = new StringBuilder(numberText.Length);
        foreach (char c in global ? numberText[1..] : numberText)
        {
            if (c is >= '0' and <= '9')
            {
                digits.Append(c);
            }
            else if (!global && (c is '*' or '#' || (allowHex && char.IsAsciiHexDigit(c))))
            {
                digits.Append(char.ToUpperInvariant(c));
            }
            else if (!(c is '-' or '.' or '(' or ')' || (allowSpaces && c == ' ')))
            {
                return false;
            }
        }

        int limit = global ? MaxE164Digits : MaxLocalDigits;
        if (digits.Length == 0 || digits.Length > limit)
        {
            return false;
        }

        string? context = null;
        string? extension = null;
        if (semicolon >= 0)
        {
            foreach (Range range in text[(semicolon + 1)..].Split(';'))
            {
                ReadOnlySpan<char> parameter = text[(semicolon + 1)..][range].Trim();
                if (parameter.IsEmpty)
                {
                    return false;
                }

                int equals = parameter.IndexOf('=');
                ReadOnlySpan<char> name = equals < 0 ? parameter : parameter[..equals];
                string value = equals < 0 ? string.Empty : parameter[(equals + 1)..].ToString();

                if (name.Equals("phone-context", StringComparison.OrdinalIgnoreCase))
                {
                    if (context is not null || !TryNormalizeContext(value, out context))
                    {
                        return false;
                    }
                }
                else if (name.Equals("ext", StringComparison.OrdinalIgnoreCase))
                {
                    if (extension is not null || !TryNormalizeExtension(value, out extension))
                    {
                        return false;
                    }
                }
                else if (name.IsEmpty)
                {
                    return false;
                }
            }
        }

        number = new SipPhoneNumber(digits.ToString(), global, global ? null : context, extension);
        return true;
    }

    // descriptor = domainname / global-number-digits (RFC 3966 section 3); compared as a host name or digit by digit (section 4).
    private static bool TryNormalizeContext(string value, [NotNullWhen(true)] out string? context)
    {
        context = null;
        if (value.Length == 0)
        {
            return false;
        }

        if (value[0] == '+')
        {
            var digits = new StringBuilder(value.Length);
            digits.Append('+');
            foreach (char c in value.AsSpan(1))
            {
                if (c is >= '0' and <= '9')
                {
                    digits.Append(c);
                }
                else if (c is not ('-' or '.' or '(' or ')'))
                {
                    return false;
                }
            }

            if (digits.Length == 1)
            {
                return false;
            }

            context = digits.ToString();
            return true;
        }

        string domain = value.EndsWith('.') ? value[..^1] : value;
        if (domain.Length == 0)
        {
            return false;
        }

        foreach (string label in domain.Split('.'))
        {
            if (label.Length == 0 || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }

            foreach (char c in label)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                {
                    return false;
                }
            }
        }

        context = domain.ToLowerInvariant();
        return true;
    }

    // extension = ";ext=" 1*phonedigit
    private static bool TryNormalizeExtension(string value, [NotNullWhen(true)] out string? extension)
    {
        extension = null;
        var digits = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c is >= '0' and <= '9')
            {
                digits.Append(c);
            }
            else if (c is not ('-' or '.' or '(' or ')'))
            {
                return false;
            }
        }

        if (digits.Length == 0)
        {
            return false;
        }

        extension = digits.ToString();
        return true;
    }

    private static bool IsAllDecimal(string text)
    {
        foreach (char c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return text.Length > 0;
    }
}
