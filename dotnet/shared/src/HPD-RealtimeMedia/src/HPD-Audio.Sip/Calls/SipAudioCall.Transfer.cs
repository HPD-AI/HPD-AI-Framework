#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>Transfer: blind (REFER) and attended (REFER with Replaces), and the endpoint's hooks for incoming transfers.</summary>
public sealed partial class SipAudioCall
{
    private static readonly SipTransferOptions DefaultTransfer = new();
    private static readonly TimeSpan TransferResultGrace = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Transfers the call blind (RFC 3515): a REFER asks the peer to call <paramref name="target"/>, then the outcome waits for
    /// the final progress report (NOTIFY with a <c>message/sipfrag</c> status) up to <see cref="SipTransferOptions.Timeout"/>.
    /// On success the call ends with <see cref="AudioCallEnd.Transferred"/>: the peer's BYE is awaited up to
    /// <see cref="SipTransferOptions.HangUpWait"/>, then this side sends BYE. On any other outcome the call goes on.
    /// </summary>
    /// <param name="target">
    /// A telephone number, which becomes <c>sip:&lt;number&gt;@&lt;trunk address&gt;</c> formatted per the call's trunk (or
    /// <c>tel:+E164</c> with <see cref="SipTransferOptions.UseTelUri"/>; the peer's host for a call without an outbound trunk),
    /// or a <c>sip:</c>, <c>sips:</c>, or <c>tel:</c> URI, used as given.
    /// </param>
    /// <param name="options">The transfer options, or null for the defaults.</param>
    /// <param name="cancellationToken">Abandons the wait for the REFER's response and the outcome; the transfer may still happen.</param>
    /// <returns>How the transfer ended.</returns>
    /// <exception cref="ArgumentException"><paramref name="target"/> is neither a number nor a usable URI.</exception>
    /// <exception cref="AudioCallException">The call is not connected, or another transfer is in progress (<see cref="AudioCallFailure.InvalidState"/>).</exception>
    public async ValueTask<SipTransferOutcome> TransferAsync(string target, SipTransferOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        options ??= DefaultTransfer;
        options.Validate();
        SipUri referTo = ResolveTransferTarget(target.Trim(), options);
        return await RunTransferAsync(referTo, replaces: null, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Transfers the call attended (RFC 3515, RFC 3891): the peer is asked to call <paramref name="replaceWith"/>'s party with
    /// <c>Replaces</c> naming that call's dialog, so the two remote parties end up talking to each other (pjsua's
    /// <c>pjsua_call_xfer_replaces</c>, <c>pjsua_call.c:5410-5505</c>). Both calls must be this side's and connected. On
    /// success both calls end with <see cref="AudioCallEnd.Transferred"/>; on any other outcome both go on.
    /// </summary>
    /// <param name="replaceWith">The other call, whose party the peer is connected to.</param>
    /// <param name="options">The transfer options (<see cref="SipTransferOptions.UseTelUri"/> does not apply), or null.</param>
    /// <param name="cancellationToken">Abandons the wait; the transfer may still happen.</param>
    /// <returns>How the transfer ended.</returns>
    /// <exception cref="ArgumentException"><paramref name="replaceWith"/> is this call.</exception>
    /// <exception cref="AudioCallException">Either call is not connected, or a transfer is in progress (<see cref="AudioCallFailure.InvalidState"/>).</exception>
    public async ValueTask<SipTransferOutcome> TransferAsync(SipAudioCall replaceWith, SipTransferOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replaceWith);
        if (ReferenceEquals(replaceWith, this))
        {
            throw new ArgumentException("A call cannot be transferred to itself.", nameof(replaceWith));
        }

        options ??= DefaultTransfer;
        options.Validate();
        if (replaceWith.State != AudioCallState.Connected || replaceWith.SipSession.Dialog is not { Id.RemoteTag: not null } || replaceWith.IsClosing)
        {
            throw new AudioCallException(AudioCallFailure.InvalidState, "The call to replace with must be connected.");
        }

        SipDialog dialog = replaceWith.SipSession.Dialog!;

        // RFC 3891 section 3: to-tag and from-tag as the transfer target sees its dialog with us: its tag is our remote tag.
        var replaces = new SipReplaces(dialog.Id.CallId, ToTag: dialog.Id.RemoteTag!, FromTag: dialog.Id.LocalTag);
        return await RunTransferAsync(dialog.RemoteTarget, replaces, options, cancellationToken, replaceWith).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks that the endpoint accepted the peer's REFER (an incoming transfer): a BYE from the peer while the new call is
    /// placed ends this call with <see cref="AudioCallEnd.Transferred"/> rather than <see cref="AudioCallEnd.RemoteHungUp"/>.
    /// </summary>
    internal void MarkIncomingTransferAccepted() => incomingTransferAccepted = true;

    /// <summary>The new call for an accepted incoming transfer failed: the call is no longer leaving through it.</summary>
    internal void MarkIncomingTransferFailed() => incomingTransferAccepted = false;

    /// <summary>
    /// Ends the call because it left through a transfer: waits up to <paramref name="peerHangUpWait"/> for the peer's BYE,
    /// then sends BYE (<c>Reason: Q.850;cause=16</c>) if the session still lasts. The call ends with
    /// <see cref="AudioCallEnd.Transferred"/>. The endpoint calls it when the new call of an accepted incoming REFER
    /// connects (with the same wait as an outgoing transfer), and with <see cref="TimeSpan.Zero"/> for the call an incoming
    /// INVITE with Replaces replaced (RFC 3891 section 3: the replaced dialog is ended with BYE).
    /// </summary>
    internal async Task EndTransferredAsync(TimeSpan peerHangUpWait)
    {
        SetIntended(AudioCallEnd.Transferred);
        if (peerHangUpWait > TimeSpan.Zero && session.State != SipInviteSessionState.Terminated)
        {
            try
            {
                await sessionEnded.Task.WaitAsync(peerHangUpWait, time).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        Interlocked.CompareExchange(ref closingReason, NormalClearing, null);
        await HangUpAsync(AudioCallEnd.Transferred).ConfigureAwait(false);
    }

    private Task<SipTransferOutcome> RunTransferAsync(
        SipUri referTo,
        SipReplaces? replaces,
        SipTransferOptions options,
        CancellationToken cancellationToken,
        SipAudioCall? partner = null) =>
        Task.Run(() => RunTransferCoreAsync(referTo, replaces, options, cancellationToken, partner));

    /// <summary>
    /// Runs one transfer. While it runs, a BYE on this call (or on <paramref name="partner"/>, the attended transfer's other
    /// call, which the target ends with its INVITE with Replaces) waits for the outcome, so a successful transfer ends both
    /// calls with <see cref="AudioCallEnd.Transferred"/> whichever BYE comes first.
    /// </summary>
    private async Task<SipTransferOutcome> RunTransferCoreAsync(
        SipUri referTo,
        SipReplaces? replaces,
        SipTransferOptions options,
        CancellationToken cancellationToken,
        SipAudioCall? partner)
    {
        ThrowIfEnded();
        if (State != AudioCallState.Connected)
        {
            throw new AudioCallException(AudioCallFailure.InvalidState, "A call is transferred once it is connected.");
        }

        var completion = new TaskCompletionSource<SipTransferOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref activeTransfer, completion.Task, null) is not null)
        {
            throw new AudioCallException(AudioCallFailure.InvalidState, "Another transfer of this call is in progress.");
        }

        if (partner is not null && Interlocked.CompareExchange(ref partner.activeTransfer, completion.Task, null) is not null)
        {
            _ = Interlocked.CompareExchange(ref activeTransfer, null, completion.Task);
            throw new AudioCallException(AudioCallFailure.InvalidState, "The call to replace with is in another transfer.");
        }

        try
        {
            SipTransferOutcome outcome = await TransferCoreAsync(referTo, replaces, options, cancellationToken).ConfigureAwait(false);
            if (outcome.Transferred)
            {
                // Decided before the outcome is released, so a BYE already waiting on it ends the call as transferred.
                SetIntended(AudioCallEnd.Transferred);
                partner?.SetIntended(AudioCallEnd.Transferred);
            }

            completion.TrySetResult(outcome);
            if (outcome.Transferred)
            {
                // The peer (and, attended, the target with its INVITE with Replaces) sends BYE, or this side does.
                await Task.WhenAll(
                    EndTransferredAsync(options.HangUpWait),
                    partner?.EndTransferredAsync(options.HangUpWait) ?? Task.CompletedTask).ConfigureAwait(false);
            }

            return outcome;
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
            _ = completion.Task.Exception;
            throw;
        }
        finally
        {
            _ = Interlocked.CompareExchange(ref activeTransfer, null, completion.Task);
            if (partner is not null)
            {
                _ = Interlocked.CompareExchange(ref partner.activeTransfer, null, completion.Task);
            }
        }
    }

    private async Task<SipTransferOutcome> TransferCoreAsync(SipUri referTo, SipReplaces? replaces, SipTransferOptions options, CancellationToken cancellationToken)
    {
        SipNameAddress? referredBy = null;
        if (options.SendReferredBy)
        {
            referredBy = options.ReferredBy ?? new SipNameAddress(session.LocalParty.Uri, session.LocalParty.DisplayName);
        }

        var refer = new SipReferOptions
        {
            ReferredBy = referredBy,
            NoSubscription = options.NoSubscription,
            Replaces = replaces,
            NotifyTimeout = options.Timeout,
            Decorate = options.Decorate
        };

        SipReferProgress progress;
        try
        {
            progress = await session.ReferAsync(referTo, refer, cancellationToken).ConfigureAwait(false);
        }
        catch (SipAuthenticationFailedException exception)
        {
            return new SipTransferOutcome(SipTransferOutcomeKind.Rejected, ReasonPhrase: exception.Message);
        }
        catch (InvalidOperationException) when (session.State == SipInviteSessionState.Terminated)
        {
            return new SipTransferOutcome(SipTransferOutcomeKind.CallEnded);
        }

        Task<SipReferResult> result = progress.Completion;
        Task timeout = Task.Delay(options.Timeout, time, cancellationToken);
        Task first = await Task.WhenAny(result, timeout, sessionEnded.Task).ConfigureAwait(false);
        if (!result.IsCompleted && ReferenceEquals(first, sessionEnded.Task))
        {
            // The call ended first: a result arriving within 1 s still wins (livekit, sip/pkg/sip/protocol.go:582-599).
            await Task.WhenAny(result, Task.Delay(TransferResultGrace, time, CancellationToken.None)).ConfigureAwait(false);
            if (!result.IsCompleted)
            {
                return new SipTransferOutcome(SipTransferOutcomeKind.CallEnded);
            }
        }
        else if (!result.IsCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = Task.Run(() => UnsubscribeQuietlyAsync(progress));
            return new SipTransferOutcome(SipTransferOutcomeKind.TimedOut);
        }

        SipReferResult referResult = await result.ConfigureAwait(false);
        return referResult.Outcome switch
        {
            SipReferOutcome.Succeeded => new SipTransferOutcome(SipTransferOutcomeKind.Succeeded, referResult.FinalStatus, referResult.FinalReason),
            SipReferOutcome.Failed => new SipTransferOutcome(SipTransferOutcomeKind.Failed, referResult.FinalStatus, referResult.FinalReason),
            SipReferOutcome.Rejected => new SipTransferOutcome(SipTransferOutcomeKind.Rejected, referResult.FinalStatus, referResult.FinalReason),
            SipReferOutcome.NoSubscription => new SipTransferOutcome(SipTransferOutcomeKind.NoSubscription, referResult.ReferResponse?.StatusCode),
            _ when referResult.SubscriptionReason == "timeout" => new SipTransferOutcome(SipTransferOutcomeKind.TimedOut),
            _ when session.State == SipInviteSessionState.Terminated &&
                   referResult.SubscriptionReason is "dialog-terminated" or "session-terminated" => new SipTransferOutcome(SipTransferOutcomeKind.CallEnded),
            _ => new SipTransferOutcome(SipTransferOutcomeKind.Unknown, referResult.FinalStatus, referResult.FinalReason)
        };
    }

    private static async Task UnsubscribeQuietlyAsync(SipReferProgress progress)
    {
        try
        {
            await progress.UnsubscribeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException or ObjectDisposedException or SipAuthenticationFailedException)
        {
        }
    }

    /// <summary>The Refer-To of a blind transfer (design section 5.3).</summary>
    private SipUri ResolveTransferTarget(string target, SipTransferOptions options)
    {
        if (target.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("sips:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            if (!SipUri.TryParse(target, out SipUri? uri) || (uri.IsSip && SipTrunkValidation.IsUnspecified(uri)))
            {
                throw new ArgumentException($"'{target}' is not a valid sip, sips, or tel URI.", nameof(target));
            }

            return uri;
        }

        if (!SipPhoneNumber.TryParse(target, out SipPhoneNumber? number))
        {
            throw new ArgumentException($"'{target}' is neither a telephone number nor a sip, sips, or tel URI.", nameof(target));
        }

        SipTrunk? trunk = Info.Trunk;
        if (options.UseTelUri)
        {
            if (!number.TryFormat(SipNumberFormat.E164WithPlus, trunk?.DefaultCountryCode, out string? e164))
            {
                throw new ArgumentException($"'{target}' has no E.164 form for a tel URI.", nameof(target));
            }

            return SipUri.CreateTel(e164);
        }

        if (trunk is { Outbound: not null } or { Registration: not null })
        {
            return SipOutboundAddressing.Create(trunk!, target).RequestUri;
        }

        // No trunk to route through: the number at the peer's own host.
        SipUri peer = session.RemoteParty.Uri;
        string user = number.TryFormat(SipNumberFormat.AsDialed, null, out string? dialed) ? dialed : target;
        return peer.IsSip ? SipUri.Create(peer.Scheme, user, peer.Host, peer.Port) : SipUri.CreateTel(user);
    }
}
