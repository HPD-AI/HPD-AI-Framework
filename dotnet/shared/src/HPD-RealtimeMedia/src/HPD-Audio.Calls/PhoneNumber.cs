#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace HPD.Audio.Calls;

/// <summary>How <see cref="PhoneNumber.Format"/> writes a number.</summary>
public enum PhoneNumberFormat
{
    /// <summary>E.164 with a leading plus, <c>+15551234567</c>.</summary>
    E164WithPlus = 0,

    /// <summary>E.164 digits without the plus, <c>15551234567</c>.</summary>
    E164 = 1,

    /// <summary>The number as dialed, with visual separators removed and no country code added: <c>1001</c>, <c>*67</c>.</summary>
    AsDialed = 2
}

/// <summary>
/// A telephone number, normalized for comparison and formatting (RFC 3966): a global number (<c>+15551234567</c>) or a
/// local number with an optional <c>phone-context</c> (<c>7042;phone-context=example.com</c>,
/// <c>863-1234;phone-context=+1-914-555</c>).
/// </summary>
/// <remarks>
/// <para>
/// Parsing strips the visual separators <c>- . ( )</c> (RFC 3966 section 5.1.1) and, in text typed by people, spaces; keeps
/// a leading <c>+</c>; and accepts <c>tel:</c> URIs and the <c>ext</c> and <c>phone-context</c> parameters. Free text holds
/// decimal digits, <c>*</c>, and <c>#</c>; <c>tel:</c> URIs (and subscribers parsed with hexadecimal digits allowed) may also
/// hold the hexadecimal digits RFC 3966 allows in local numbers. A global number has 1 to 15 digits (ITU-T E.164).
/// </para>
/// <para>
/// <see cref="Equals(PhoneNumber?)"/> is the exact RFC 3966 section 4 comparison. <see cref="Matches"/> is the looser
/// comparison telephone networks use: digits only, so <c>+15551234567</c>, <c>15551234567</c> (some carriers send numbers
/// without the plus), and <c>tel:+1-555-123-4567</c> match. A national number without its country code (<c>5551234567</c>)
/// never matches an E.164 number unless a default country code is given.
/// </para>
/// </remarks>
public sealed class PhoneNumber : IEquatable<PhoneNumber>
{
    /// <summary>The most digits of an E.164 number (ITU-T E.164 section 6).</summary>
    public const int MaxE164Digits = 15;

    private const int MaxLocalDigits = 32;

    private PhoneNumber(string digits, bool isGlobal, string? phoneContext, string? extension)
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
    public static bool TryParse(string? text, [NotNullWhen(true)] out PhoneNumber? number)
    {
        number = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();
        if (span.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            // RFC 3966: tel: telephone-subscriber, whose parameters may carry %-escapes.
            return TryParseSubscriber(span[4..], allowHexDigits: true, allowSpaces: false, decodeParameters: true, out number);
        }

        return TryParseSubscriber(span, allowHexDigits: false, allowSpaces: true, decodeParameters: false, out number);
    }

    /// <summary>Parses a number or throws <see cref="FormatException"/>.</summary>
    /// <param name="text">The number text.</param>
    /// <exception cref="FormatException"><paramref name="text"/> is not a telephone number.</exception>
    public static PhoneNumber Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return TryParse(text, out PhoneNumber? number) ? number : throw new FormatException($"'{text}' is not a telephone number.");
    }

    /// <summary>
    /// Parses an RFC 3966 <c>telephone-subscriber</c>: a number and its parameters (<c>;ext=</c>, <c>;phone-context=</c>),
    /// with no spaces, as it appears after <c>tel:</c> or in the decoded user part of a <c>sip:</c> URI. Parameters other
    /// than <c>ext</c> and <c>phone-context</c> are accepted and dropped.
    /// </summary>
    /// <param name="subscriber">The subscriber text.</param>
    /// <param name="allowHexDigits">
    /// Whether a local number may hold the hexadecimal digits RFC 3966 allows: true for <c>tel:</c> URIs and SIP user parts
    /// with <c>user=phone</c>; false for user parts without it, which trunks fill with decimal digits.
    /// </param>
    /// <param name="number">The parsed number.</param>
    /// <returns>Whether <paramref name="subscriber"/> is a telephone number.</returns>
    public static bool TryParseSubscriber(ReadOnlySpan<char> subscriber, bool allowHexDigits, [NotNullWhen(true)] out PhoneNumber? number) =>
        TryParseSubscriber(subscriber, allowHexDigits, allowSpaces: false, decodeParameters: false, out number);

    /// <summary>Gets whether <paramref name="countryCode"/> is an ITU-T E.164 country code: 1 to 3 digits, not starting with 0.</summary>
    /// <param name="countryCode">The country code without a plus, such as <c>1</c> or <c>44</c>.</param>
    public static bool IsValidCountryCode(string? countryCode) =>
        countryCode is { Length: >= 1 and <= 3 } && countryCode[0] != '0' && IsAllDecimal(countryCode);

    /// <summary>Returns this number with its <c>phone-context</c> and <c>ext</c> replaced, normalized as parsing does.</summary>
    /// <param name="phoneContext">The <c>phone-context</c> text, or null to keep the current one; ignored for global numbers.</param>
    /// <param name="extension">The <c>ext</c> text, or null to keep the current one.</param>
    /// <param name="number">The number with the parameters.</param>
    /// <returns>Whether both parameters are valid.</returns>
    public bool TryWithParameters(string? phoneContext, string? extension, [NotNullWhen(true)] out PhoneNumber? number)
    {
        number = null;
        string? context = PhoneContext;
        string? ext = Extension;
        if (!IsGlobal && phoneContext is not null && !TryNormalizeContext(phoneContext, out context))
        {
            return false;
        }

        if (extension is not null && !TryNormalizeExtension(extension, out ext))
        {
            return false;
        }

        number = new PhoneNumber(Digits, IsGlobal, IsGlobal ? null : context, ext);
        return true;
    }

    /// <summary>
    /// Compares two numbers by digits, as telephone networks do. Global numbers, local numbers with a number-prefix context,
    /// and decimal numbers without a plus (taken as E.164 digits) match when their digits are equal; with
    /// <paramref name="defaultCountryCode"/>, a decimal number without a plus also matches as a national number of that
    /// country. Local numbers with a domain context match only the same digits in the same domain. Extensions are ignored.
    /// </summary>
    /// <param name="other">The other number.</param>
    /// <param name="defaultCountryCode">The country code of national numbers written without one, or null.</param>
    /// <exception cref="ArgumentException"><paramref name="defaultCountryCode"/> is not a valid country code.</exception>
    public bool Matches(PhoneNumber? other, string? defaultCountryCode = null)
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

        PhoneNumber bare = thisE164 is null ? this : other;
        string e164 = thisE164 ?? otherE164!;
        if (!bare.IsDecimal || bare.PhoneContext is not null)
        {
            return false;
        }

        return string.Equals(bare.Digits, e164, StringComparison.Ordinal) ||
               (defaultCountryCode is not null && IsNationalOf(bare.Digits, e164, defaultCountryCode));
    }

    /// <summary>
    /// Writes the number. <see cref="PhoneNumberFormat.E164WithPlus"/> and <see cref="PhoneNumberFormat.E164"/> need E.164
    /// digits: a global number, a local number with a number-prefix context, or a decimal number without a plus, which is a
    /// national number of <paramref name="defaultCountryCode"/> when one is given and E.164 digits written without the plus
    /// otherwise. <see cref="PhoneNumberFormat.AsDialed"/> writes the number as parsed (plus and digits).
    /// </summary>
    /// <param name="format">The format.</param>
    /// <param name="defaultCountryCode">The country code of national numbers, or null.</param>
    /// <param name="text">The formatted number.</param>
    /// <returns>Whether the number can be written in <paramref name="format"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="defaultCountryCode"/> is not a valid country code.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="format"/> is not defined.</exception>
    public bool TryFormat(PhoneNumberFormat format, string? defaultCountryCode, [NotNullWhen(true)] out string? text)
    {
        text = null;
        if (defaultCountryCode is not null && !IsValidCountryCode(defaultCountryCode))
        {
            throw new ArgumentException("The default country code must be 1 to 3 digits, not starting with 0.", nameof(defaultCountryCode));
        }

        if (format == PhoneNumberFormat.AsDialed)
        {
            text = IsGlobal ? "+" + Digits : Digits;
            return true;
        }

        if (format is not (PhoneNumberFormat.E164WithPlus or PhoneNumberFormat.E164))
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

        text = format == PhoneNumberFormat.E164WithPlus ? "+" + e164 : e164;
        return true;
    }

    /// <summary>Writes the number, or throws when it cannot be written in <paramref name="format"/>.</summary>
    /// <param name="format">The format.</param>
    /// <param name="defaultCountryCode">The country code of national numbers, or null.</param>
    /// <exception cref="FormatException">The number has no E.164 form (a local number with a domain context, or one with <c>*</c>, <c>#</c>, or letters).</exception>
    public string Format(PhoneNumberFormat format, string? defaultCountryCode = null) =>
        TryFormat(format, defaultCountryCode, out string? text)
            ? text
            : throw new FormatException($"The number '{this}' has no E.164 form; dial it as dialed or as a URI.");

    /// <inheritdoc />
    public bool Equals([NotNullWhen(true)] PhoneNumber? other) =>
        other is not null &&
        IsGlobal == other.IsGlobal &&
        string.Equals(Digits, other.Digits, StringComparison.Ordinal) &&
        string.Equals(PhoneContext, other.PhoneContext, StringComparison.Ordinal) &&
        string.Equals(Extension, other.Extension, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is PhoneNumber other && Equals(other);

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

    // Whether national is e164 without the country code.
    private static bool IsNationalOf(string national, string e164, string countryCode) =>
        e164.Length == countryCode.Length + national.Length &&
        e164.AsSpan().StartsWith(countryCode) &&
        e164.AsSpan(countryCode.Length).SequenceEqual(national);

    // telephone-subscriber (RFC 3966 section 3) with the parameters this type keeps (ext, phone-context); isub and other
    // parameters are accepted and dropped. In user parts and free text the parameters follow the number after ';'.
    private static bool TryParseSubscriber(
        ReadOnlySpan<char> text,
        bool allowHexDigits,
        bool allowSpaces,
        bool decodeParameters,
        [NotNullWhen(true)] out PhoneNumber? number)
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
            else if (!global && (c is '*' or '#' || (allowHexDigits && char.IsAsciiHexDigit(c))))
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
            ReadOnlySpan<char> parameters = text[(semicolon + 1)..];
            foreach (Range range in parameters.Split(';'))
            {
                ReadOnlySpan<char> parameter = parameters[range].Trim();
                if (parameter.IsEmpty)
                {
                    return false;
                }

                int equals = parameter.IndexOf('=');
                ReadOnlySpan<char> name = equals < 0 ? parameter : parameter[..equals];
                string value = equals < 0 ? string.Empty : parameter[(equals + 1)..].ToString();
                if (decodeParameters && !TryDecodeEscapes(value, out value))
                {
                    return false;
                }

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

        number = new PhoneNumber(digits.ToString(), global, global ? null : context, extension);
        return true;
    }

    // URI %-escapes (RFC 3986 section 2.1) in a parameter value, decoded as UTF-8.
    private static bool TryDecodeEscapes(string value, out string decoded)
    {
        decoded = value;
        if (!value.Contains('%', StringComparison.Ordinal))
        {
            return true;
        }

        var bytes = new List<byte>(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '%')
            {
                if (i + 2 >= value.Length || !char.IsAsciiHexDigit(value[i + 1]) || !char.IsAsciiHexDigit(value[i + 2]))
                {
                    return false;
                }

                bytes.Add((byte)Convert.ToInt32(value.Substring(i + 1, 2), 16));
                i += 2;
            }
            else if (c > 0x7F)
            {
                return false;
            }
            else
            {
                bytes.Add((byte)c);
            }
        }

        decoded = Encoding.UTF8.GetString(bytes.ToArray());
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
