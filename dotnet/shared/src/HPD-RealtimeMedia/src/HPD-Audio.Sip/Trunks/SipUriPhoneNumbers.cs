#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>Reads the telephone number a SIP or tel URI carries, as a <see cref="PhoneNumber"/>.</summary>
public static class SipUriPhoneNumbers
{
    /// <summary>
    /// Reads the number of a URI: the subscriber of a <c>tel:</c> URI (RFC 3966) or the user part of a <c>sip:</c>/<c>sips:</c>
    /// URI that is a telephone number (with <c>user=phone</c> the user part is an RFC 3966 telephone-subscriber, RFC 3261
    /// section 19.1.6, and may hold the hexadecimal digits of local numbers; without it, decimal digits, <c>*</c>, and
    /// <c>#</c> with an optional plus, as trunks send). <c>sip:anonymous@...</c> and other names are not numbers.
    /// </summary>
    /// <param name="uri">The URI, or null.</param>
    /// <param name="number">The number.</param>
    /// <returns>Whether the URI carries a telephone number.</returns>
    public static bool TryGetPhoneNumber(this SipUri? uri, [NotNullWhen(true)] out PhoneNumber? number)
    {
        number = null;
        if (uri is null)
        {
            return false;
        }

        switch (uri.Scheme)
        {
            case SipUriScheme.Tel:
                // The URI parser splits the tel: parameters off the subscriber; they are applied after the number is read.
                if (uri.Opaque is not { Length: > 0 } subscriber ||
                    !PhoneNumber.TryParseSubscriber(subscriber, allowHexDigits: true, out PhoneNumber? parsed))
                {
                    return false;
                }

                return parsed.TryWithParameters(uri.Parameters["phone-context"], uri.Parameters["ext"], out number);

            case SipUriScheme.Sip or SipUriScheme.Sips:
                if (uri.User is not { Length: > 0 } user)
                {
                    return false;
                }

                bool userPhone = string.Equals(uri.Parameters["user"], "phone", StringComparison.OrdinalIgnoreCase);
                return PhoneNumber.TryParseSubscriber(user, allowHexDigits: userPhone, out number);

            default:
                return false;
        }
    }
}
