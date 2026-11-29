#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace HPD.Media.Sip;

/// <summary>
/// Identifies a dialog at one user agent (RFC 3261 section 12): the Call-ID, the local tag, and the remote tag. The ID
/// differs at the two ends: the local tag of one is the remote tag of the other.
/// </summary>
/// <remarks>
/// <para>
/// Equality compares the Call-ID byte for byte (RFC 3261 section 8.1.1.4: Call-IDs are case-sensitive) and the tags
/// without regard to case (RFC 3261 section 7.3.1: parameter values are case-insensitive unless a header says otherwise,
/// and the tag parameter does not; pjsip compares tags the same way, <c>pj/sip_ua_layer.c:690</c>).
/// </para>
/// <para>
/// A null <see cref="RemoteTag"/> stands for a peer that sent no tag (RFC 2543 peers, RFC 3261 sections 12.1.1 and
/// 12.1.2: "the tag is considered to have a value of null"). The ID of an early dialog and of the confirmed dialog it
/// becomes are the same; <see cref="SipDialogState"/> tells them apart.
/// </para>
/// </remarks>
/// <param name="CallId">The Call-ID.</param>
/// <param name="LocalTag">The tag this user agent chose: the From tag of requests it sends in the dialog.</param>
/// <param name="RemoteTag">The tag the peer chose, or null when the peer sent none.</param>
public readonly record struct SipDialogId(string CallId, string LocalTag, string? RemoteTag)
{
    /// <summary>
    /// Gets the dialog ID a user agent client computes for a message of a dialog it created (RFC 3261 section 12):
    /// local tag from From, remote tag from To. Used for responses to requests the local side sent.
    /// </summary>
    /// <exception cref="ArgumentException">The message has no From tag.</exception>
    public static SipDialogId ForUacMessage(SipMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return TryForUacMessage(message, out SipDialogId id)
            ? id
            : throw new ArgumentException("The message has no From tag, so it belongs to no dialog of the local side.", nameof(message));
    }

    /// <summary>
    /// Gets the dialog ID a user agent server computes for a request it received (RFC 3261 section 12): local tag from
    /// To, remote tag from From.
    /// </summary>
    /// <exception cref="ArgumentException">The message has no To tag.</exception>
    public static SipDialogId ForUasMessage(SipMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return TryForUasMessage(message, out SipDialogId id)
            ? id
            : throw new ArgumentException("The message has no To tag, so it belongs to no dialog of the local side.", nameof(message));
    }

    /// <summary>Gets the UAC-side dialog ID of a message (see <see cref="ForUacMessage"/>); false when it has no From tag or no valid From, To, or Call-ID.</summary>
    public static bool TryForUacMessage(SipMessage message, out SipDialogId id)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!TryReadParties(message, out string? callId, out SipNameAddress? from, out SipNameAddress? to) ||
            from.Tag is not { Length: > 0 } local)
        {
            id = default;
            return false;
        }

        id = new SipDialogId(callId, local, NullIfEmpty(to.Tag));
        return true;
    }

    /// <summary>Gets the UAS-side dialog ID of a message (see <see cref="ForUasMessage"/>); false when it has no To tag or no valid From, To, or Call-ID.</summary>
    public static bool TryForUasMessage(SipMessage message, out SipDialogId id)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!TryReadParties(message, out string? callId, out SipNameAddress? from, out SipNameAddress? to) ||
            to.Tag is not { Length: > 0 } local)
        {
            id = default;
            return false;
        }

        id = new SipDialogId(callId, local, NullIfEmpty(from.Tag));
        return true;
    }

    /// <inheritdoc />
    public bool Equals(SipDialogId other) =>
        string.Equals(CallId, other.CallId, StringComparison.Ordinal) &&
        string.Equals(LocalTag, other.LocalTag, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(RemoteTag, other.RemoteTag, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(
        CallId is null ? 0 : StringComparer.Ordinal.GetHashCode(CallId),
        LocalTag is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(LocalTag),
        RemoteTag is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(RemoteTag));

    /// <summary>Returns <c>Call-ID;local-tag;remote-tag</c> for diagnostics.</summary>
    public override string ToString() => CallId + ";local=" + LocalTag + ";remote=" + (RemoteTag ?? "(none)");

    /// <summary>
    /// Creates a local tag: 64 random bits as 16 lower-case hexadecimal digits (tags must be
    /// unguessable; RFC 3261 section 19.3 asks for at least 32 random bits).
    /// </summary>
    internal static string CreateTag() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    /// <summary>
    /// Creates a Call-ID: 128 random bits as 32 lower-case hexadecimal digits, then <c>@</c> and
    /// <paramref name="host"/> (RFC 3261 section 8.1.1.4: nothing beyond the advertised host leaks).
    /// </summary>
    /// <param name="host">The advertised host, or null for a Call-ID without a host part.</param>
    internal static string CreateCallId(string? host)
    {
        string random = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        return string.IsNullOrEmpty(host) ? random : random + "@" + host;
    }

    /// <summary>Picks an initial local CSeq number at random in [1, 2^31 - 1] (RFC 3261 section 8.1.1.5; <c>re/sip/dialog.c:121</c>).</summary>
    internal static uint CreateInitialCSeq() => (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);

    private static bool TryReadParties(
        SipMessage message,
        [NotNullWhen(true)] out string? callId,
        [NotNullWhen(true)] out SipNameAddress? from,
        [NotNullWhen(true)] out SipNameAddress? to)
    {
        callId = null;
        to = null;
        return message.Headers.TryGet(SipHeaderFields.From, out from) &&
               message.Headers.TryGet(SipHeaderFields.To, out to) &&
               message.Headers.TryGet(SipHeaderFields.CallId, out callId);
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

/// <summary>
/// The state of a dialog (RFC 3261 section 12).
/// </summary>
public enum SipDialogState
{
    /// <summary>Created by a provisional response with a To tag (101-199); ends unless a 2xx confirms it.</summary>
    Early = 0,

    /// <summary>Confirmed by a 2xx response.</summary>
    Confirmed = 1,

    /// <summary>Ended: by BYE, a failure response, a dialog-ending error (RFC 5057), or because another fork won.</summary>
    Terminated = 2
}
