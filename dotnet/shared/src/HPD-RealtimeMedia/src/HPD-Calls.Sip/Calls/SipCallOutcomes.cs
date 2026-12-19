#nullable enable

using System.Globalization;
using HPD.Calls;
using HPD.Media.Sip;

namespace HPD.Calls.Sip;

/// <summary>
/// Maps SIP outcomes to the call model (design section 8): final responses and Reason headers to
/// <see cref="CallFailure"/>, and session terminations to the call's end. RFC 3398 section 8.2.6.1 (SIP to Q.850) and
/// section 7.2.4.1 (Q.850 to SIP) underlie the table; livekit's classification is <c>sip/pkg/sip/errors.go:230-342</c>.
/// </summary>
/// <remarks>
/// <para>
/// Precedence: a Q.850 cause in a Reason header of the response (RFC 6432 allows it on responses) wins over the status code,
/// except cause 16 (normal clearing), which says nothing about a failure and leaves the status code to decide. Capacity is not
/// busy: a 503 is <see cref="CallFailure.Unreachable"/> whatever its text, and a 486 or 403 carrying a provider capacity
/// marker known to this table (<see cref="IsCapacityRejection"/>) is <see cref="CallFailure.Unreachable"/> too.
/// </para>
/// <para>The endpoint reuses these mappings for outbound failures it detects before a call exists.</para>
/// </remarks>
internal static class SipCallOutcomes
{
    /// <summary>The Twilio header that carries its error code and text on a rejection.</summary>
    internal const string TwilioErrorHeader = "X-Twilio-Error";

    /// <summary>Maps a final failure response (300-699) to the failure it reports.</summary>
    /// <param name="statusCode">The status code.</param>
    /// <param name="response">The response, for its Reason headers and capacity markers; null when synthesized or unknown.</param>
    public static CallFailure MapFinalResponse(int statusCode, SipMessage? response)
    {
        // A Q.850 cause the table lists wins over the status code; normal clearing (16) and causes the table does not list
        // (Asterisk sends "603 Decline" with "Q.850;cause=0") leave the decision to the status code.
        if (response is not null && TryGetQ850Cause(response, out int cause) && cause != 16 && TryMapQ850(cause, out CallFailure byCause))
        {
            return byCause;
        }

        if (response is SipResponse rejection && statusCode is 486 or 403 && IsCapacityRejection(rejection))
        {
            return CallFailure.Unreachable;
        }

        return MapStatus(statusCode);
    }

    /// <summary>Maps a status code alone (the status-code column of design section 8).</summary>
    public static CallFailure MapStatus(int statusCode) => statusCode switch
    {
        486 or 600 => CallFailure.RemoteBusy,
        408 or 480 => CallFailure.NoAnswer,
        404 or 410 or 484 or 485 or 604 => CallFailure.NotFound,
        401 or 407 => CallFailure.AuthenticationFailed,
        488 or 606 or 415 or 406 => CallFailure.NotAcceptable,
        603 or 403 => CallFailure.Declined,
        >= 600 and <= 699 => CallFailure.Declined,
        _ => CallFailure.Unreachable
    };

    /// <summary>Maps a Q.850 cause (the Reason column of design section 8); causes the table does not list are <see cref="CallFailure.Unreachable"/>.</summary>
    public static CallFailure MapQ850(int cause) => TryMapQ850(cause, out CallFailure failure) ? failure : CallFailure.Unreachable;

    /// <summary>Maps a Q.850 cause the table lists (RFC 3398 section 7.2.4.1); false for every other cause.</summary>
    public static bool TryMapQ850(int cause, out CallFailure failure)
    {
        CallFailure? mapped = cause switch
        {
            17 => CallFailure.RemoteBusy,
            18 or 19 or 20 or 31 => CallFailure.NoAnswer,
            21 => CallFailure.Declined,
            1 or 2 or 3 or 22 or 28 => CallFailure.NotFound,
            65 or 79 or 88 => CallFailure.NotAcceptable,
            27 or 34 or 38 or 41 or 42 or 47 or 102 or 111 or 127 => CallFailure.Unreachable,
            _ => null
        };
        failure = mapped ?? CallFailure.Unreachable;
        return mapped is not null;
    }

    /// <summary>Reads the first Q.850 cause among a message's Reason headers (RFC 3326 allows one per protocol).</summary>
    public static bool TryGetQ850Cause(SipMessage message, out int cause)
    {
        cause = 0;
        if (!message.Headers.Contains(SipHeaderNames.Reason) ||
            !message.Headers.TryGet(SipHeaderFields.Reason, out IReadOnlyList<SipReason>? reasons))
        {
            return false;
        }

        foreach (SipReason reason in reasons)
        {
            // Q.850 causes are 1-127; anything else (Asterisk's cause=0) is not a cause.
            if (reason.Protocol.Equals("Q.850", StringComparison.OrdinalIgnoreCase) && reason.Cause is >= 1 and <= 127)
            {
                cause = reason.Cause;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets whether a 486 or 403 is a provider's capacity rejection rather than the called party's answer: Telnyx's capacity
    /// codes (403 <c>D1</c>-<c>D24</c>, 486 <c>D5</c>/<c>D56</c>) in the reason phrase, a Warning, or a Reason text; a Twilio
    /// <c>X-Twilio-Error</c> or reason phrase that reports a limit (its CPS and concurrent-call limits). Bandwidth answers 486
    /// at its concurrency limit without a marker; such a 486 stays <see cref="CallFailure.RemoteBusy"/>.
    /// </summary>
    public static bool IsCapacityRejection(SipResponse response)
    {
        if (ReportsLimit(response.ReasonPhrase))
        {
            return true;
        }

        foreach (string value in response.Headers.GetAll(TwilioErrorHeader))
        {
            if (ReportsLimit(value))
            {
                return true;
            }
        }

        if (HasTelnyxCapacityCode(response.StatusCode, response.ReasonPhrase))
        {
            return true;
        }

        foreach (string warning in response.Headers.GetAll(SipHeaderNames.Warning))
        {
            if (HasTelnyxCapacityCode(response.StatusCode, warning))
            {
                return true;
            }
        }

        if (response.Headers.Contains(SipHeaderNames.Reason) &&
            response.Headers.TryGet(SipHeaderFields.Reason, out IReadOnlyList<SipReason>? reasons))
        {
            foreach (SipReason reason in reasons)
            {
                if (reason.Text is { } text && HasTelnyxCapacityCode(response.StatusCode, text))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Classifies how a session's end ends the call when the call did not end it itself: the end reason, and the failure
    /// for <see cref="CallEnd.Failed"/>.
    /// </summary>
    /// <param name="termination">The session's termination.</param>
    public static (CallEnd End, CallFailure? Failure) Classify(SipSessionTermination termination)
    {
        ArgumentNullException.ThrowIfNull(termination);
        return termination.Cause switch
        {
            // A BYE or CANCEL from the peer ends the call as hung up, whatever its Reason (design section 8); the cause stays on
            // the termination.
            SipSessionEndCause.RemoteBye or SipSessionEndCause.RemoteCancel => (CallEnd.RemoteHungUp, null),
            SipSessionEndCause.RemoteReject => (CallEnd.Failed, MapFinalResponse(termination.StatusCode ?? 0, termination.Response)),
            SipSessionEndCause.Redirected => (CallEnd.Failed, CallFailure.Unreachable),
            SipSessionEndCause.AuthenticationFailed => (CallEnd.Failed, CallFailure.AuthenticationFailed),
            SipSessionEndCause.OfferAnswerFailed => (CallEnd.Failed, CallFailure.NotAcceptable),

            // 481 Call/Transaction Does Not Exist: the peer no longer has the call; it hung up without this side hearing.
            SipSessionEndCause.DialogTerminated when termination.StatusCode == 481 => (CallEnd.RemoteHungUp, null),
            SipSessionEndCause.DialogTerminated or SipSessionEndCause.Timeout or SipSessionEndCause.TransportFailed or
                SipSessionEndCause.AckTimeout or SipSessionEndCause.PrackTimeout or SipSessionEndCause.SessionExpired =>
                (CallEnd.Failed, CallFailure.Unreachable),
            _ => (CallEnd.HungUp, null)
        };
    }

    /// <summary>Describes a failure response for an exception message: <c>486 Busy Here</c>, with the Q.850 cause when present.</summary>
    public static string Describe(int statusCode, SipMessage? response)
    {
        string text = statusCode.ToString(CultureInfo.InvariantCulture);
        if (response is SipResponse r)
        {
            text += " " + r.ReasonPhrase;
        }

        if (response is not null && TryGetQ850Cause(response, out int cause))
        {
            text += " (Q.850 cause " + cause.ToString(CultureInfo.InvariantCulture) + ")";
        }

        return text;
    }

    private static bool ReportsLimit(string? text) =>
        text is not null &&
        (text.Contains("limit exceeded", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("cps limit", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("concurrent call limit", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("capacity", StringComparison.OrdinalIgnoreCase));

    // A Telnyx capacity code: a "D" and digits as a whole word (403: D1-D24; 486: D5, D56).
    private static bool HasTelnyxCapacityCode(int statusCode, string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        ReadOnlySpan<char> span = text;
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i] != 'D' || (i > 0 && char.IsLetterOrDigit(span[i - 1])))
            {
                continue;
            }

            int start = i + 1;
            int end = start;
            while (end < span.Length && char.IsAsciiDigit(span[end]))
            {
                end++;
            }

            if (end == start || end - start > 3 || (end < span.Length && char.IsLetterOrDigit(span[end])))
            {
                continue;
            }

            int code = int.Parse(span[start..end], NumberStyles.None, CultureInfo.InvariantCulture);
            if ((statusCode == 403 && code is >= 1 and <= 24) || (statusCode == 486 && code is 5 or 56))
            {
                return true;
            }
        }

        return false;
    }
}
