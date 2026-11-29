#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Net;
using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>Incoming calls: the INVITE flow of design section 6.1, admission, and incoming Replaces.</summary>
public sealed partial class SipEndpoint
{
    private static readonly SipHeader RetryAfter = new(SipHeaderNames.RetryAfter, "5");

    /// <summary>
    /// Handles a new INVITE (design section 6.1). The stack has sent 100 Trying and checked <c>Require</c>; this runs the
    /// trunk match, digest, caller filter, capacity, offer check, Replaces, and decision, then admits the call with its media
    /// bound and rings or answers it without waiting. The token fires when the caller cancels or the stack stops.
    /// </summary>
    private async ValueTask OnIncomingInviteAsync(SipIncomingInvite invite, CancellationToken cancellationToken)
    {
        SipRequest request = invite.Request;
        if (IsStopping)
        {
            await RefuseAsync(invite, 503, null, [RetryAfter], cache: false).ConfigureAwait(false);
            return;
        }

        bool cacheable = SipRejectionCache.TryGetKey(request, out var key);
        if (cacheable && rejections.TryGet(key, out SipRejection? replay))
        {
            await RefuseAsync(invite, replay.StatusCode, replay.ReasonPhrase, replay.Headers, cache: false).ConfigureAwait(false);
            return;
        }

        // Steps 2-4: trunk, digest, caller filter.
        (bool proceed, TrunkState? trunk) = await AuthorizeAsync(invite, cancellationToken).ConfigureAwait(false);
        if (!proceed)
        {
            return;
        }

        // Step 5: capacity of the host and of the trunk. 503 makes providers fail over to another server (decision 18).
        if (host.MaxCalls is { } max && host.ActiveCalls >= max)
        {
            await RefuseAsync(invite, 503, null, [RetryAfter], cache: false).ConfigureAwait(false);
            return;
        }

        SipCallLease? lease = null;
        if (trunk is not null && !trunk.Limiter.TryAcquire(out lease))
        {
            await RefuseAsync(invite, 503, null, [RetryAfter], cache: false).ConfigureAwait(false);
            return;
        }

        bool admitted = false;
        try
        {
            admitted = await ContinueIncomingAsync(invite, trunk, lease, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!admitted)
            {
                lease?.Dispose();
            }
        }
    }

    /// <summary>Steps 5 (after capacity) to 10: Replaces, the offer check, the decision, media, admission, ring or answer.</summary>
    /// <returns>True when the call was admitted (the lease then belongs to it).</returns>
    private async Task<bool> ContinueIncomingAsync(SipIncomingInvite invite, TrunkState? trunk, SipCallLease? lease, CancellationToken cancellationToken)
    {
        SipRequest request = invite.Request;
        SipStack sipStack = Stack;

        // An INVITE with Replaces (RFC 3891 section 3, pjsip's rules): 400, 481, 486, 603 when no dialog may be replaced.
        SipAudioCall? replaced = null;
        if (sipStack.TryFindDialogForReplaces(request, out SipDialog? dialog, out int replacesStatus))
        {
            replaced = FindCall(dialog);
            if (replaced is null)
            {
                await RefuseAsync(invite, 481, null, [], cache: false).ConfigureAwait(false);
                return false;
            }
        }
        else if (replacesStatus != 0)
        {
            await RefuseAsync(invite, replacesStatus, null, [], cache: false).ConfigureAwait(false);
            return false;
        }

        // Step 6: an offer nothing here can answer is refused before the application is involved.
        SipAudioCallOptions callOptions = trunk?.CallOptions ?? directCallOptions;
        if (await SipAudioCall.CheckOfferAsync(invite, callOptions, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            await RefuseAsync(invite, refusal.Status, null, [new SipHeader(SipHeaderNames.Warning, refusal.Warning)], cache: true).ConfigureAwait(false);
            return false;
        }

        SipCallIdentity identity = SipCallIdentity.FromInvite(request, trunk?.Trunk.Inbound?.TrustIdentity == true);
        SipCallInfo info = SipCallInfo.ForIncoming(request, identity, trunk?.Trunk) with { Replaces = replaced };

        // Step 7: the decision. A replacing INVITE is answered at once: its party already talks to this side (RFC 3891).
        SipCallDecision decision = SipCallDecision.Answer;
        if (replaced is null && options.IncomingCall is { } decide)
        {
            if (await DecideAsync(decide, new SipIncomingCall(info, invite.Source), cancellationToken).ConfigureAwait(false) is not { } decided)
            {
                if (IsStopping)
                {
                    await RefuseAsync(invite, 503, null, [RetryAfter], cache: false).ConfigureAwait(false);
                }
                else if (!invite.Cancelled.IsCancellationRequested)
                {
                    await RefuseAsync(invite, 500, "Decision Failed", [], cache: false).ConfigureAwait(false);
                }

                return false;
            }

            decision = decided;
        }

        if (invite.Cancelled.IsCancellationRequested)
        {
            // The caller cancelled while the decision ran; the stack answered 487.
            return false;
        }

        switch (decision.Kind)
        {
            case SipCallDecisionKind.Reject:
                await RefuseAsync(invite, decision.StatusCode, decision.ReasonPhrase, [], cache: true).ConfigureAwait(false);
                return false;
            case SipCallDecisionKind.Redirect:
                SipHeader contact = new(SipHeaderNames.Contact, new SipNameAddress(decision.Target!).ToString());
                await RefuseAsync(invite, decision.StatusCode, null, [contact], cache: true).ConfigureAwait(false);
                return false;
        }

        if (IsStopping)
        {
            await RefuseAsync(invite, 503, null, [RetryAfter], cache: false).ConfigureAwait(false);
            return false;
        }

        // Step 8: media bound before admission (exhaustion is 503, not a failed call), then admission with a call built
        // synchronously, so the host's admission lock is held only for the construction (finding 2).
        SipCallMediaBinding binding;
        try
        {
            binding = SipCallMediaBinding.Bind(callOptions);
        }
        catch (AudioCallException exception) when (exception.Reason == AudioCallFailure.Busy)
        {
            Trace.TraceWarning($"SIP endpoint: refusing a call with 503: {exception.Message}");
            await RefuseAsync(invite, 503, null, [RetryAfter], cache: false).ConfigureAwait(false);
            return false;
        }

        SipAudioCall call;
        string id = NewCallId();
        try
        {
            call = await host.AdmitAsync(
                id,
                _ =>
                {
                    SipAudioCall created = SipAudioCall.CreateIncoming(invite, info, callOptions, binding, id);
                    if (decision.Kind == SipCallDecisionKind.Ring && replaced is null)
                    {
                        // The handler starts on a ringing call (design 6.1 step 7); the 180 follows right after admission.
                        created.MarkRinging();
                    }

                    return Task.FromResult(created);
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is AudioCallException or ObjectDisposedException)
        {
            // The host filled up (or stopped) between the capacity check and admission; the INVITE is still ours.
            await RefuseAsync(invite, 503, null, [RetryAfter], cache: false).ConfigureAwait(false);
            return false;
        }
        catch (SipSessionException)
        {
            // The INVITE cannot create a dialog; the stack already answered it (400, or 503 at its dialog limit).
            return false;
        }
        catch (InvalidOperationException)
        {
            // The INVITE was answered meanwhile (the stack stopped).
            return false;
        }
        finally
        {
            // Releases the ports unless the call took them.
            await binding.DisposeAsync().ConfigureAwait(false);
        }

        Track(call, trunk, lease);

        // Steps 9-10: ring or answer without waiting; a caller's CANCEL ends the call RemoteHungUp, a missing ACK fails it.
        if (replaced is not null)
        {
            _ = Task.Run(() => AnswerReplacingAsync(call, replaced));
        }
        else if (decision.Kind == SipCallDecisionKind.Ring)
        {
            Observe(call.RingAsync(options.RingingTimeout).AsTask(), $"ringing call {call.Id}");
        }
        else
        {
            Observe(call.AnswerAsync().AsTask(), $"answering call {call.Id}");
        }

        return true;
    }

    /// <summary>
    /// Matches the trunk (step 2), challenges or verifies the trunk's digest (step 3), and applies the caller filter (step 4).
    /// Refuses the INVITE itself when it may not proceed.
    /// </summary>
    /// <returns>Whether the call proceeds, and its trunk (null for a call accepted without one).</returns>
    private async Task<(bool Proceed, TrunkState? Trunk)> AuthorizeAsync(SipIncomingInvite invite, CancellationToken cancellationToken)
    {
        SipRequest request = invite.Request;
        var context = new SipTrunkMatchContext
        {
            ConnectionId = invite.Source.ConnectionId,
            Registrations = RegistrationBindings()
        };

        SipTrunkMatch match = matcher.Match(invite.Source.RemoteEndPoint, request, context);
        if (match.Status == SipTrunkMatchStatus.AuthenticationRequired)
        {
            TrunkDigest digest = trunkLookup[match.Trunk!].Digest!;
            IPAddress source = invite.Source.RemoteEndPoint.Address;
            if (authenticationLimiter.IsLimited(source))
            {
                // Over the source's limit: no challenge (nothing to reflect) and no verification (nothing to guess against).
                // A bare 403 at a bounded endpoint-wide rate, then silence, as the stack does for its own authentication.
                Interlocked.Increment(ref authenticationRateLimited);
                if (TryTakeLimitedRefusal())
                {
                    await RefuseAsync(invite, 403, null, [], cache: false).ConfigureAwait(false);
                }
                else
                {
                    invite.Drop();
                }

                return (false, null);
            }

            SipDigestVerification verification;
            try
            {
                verification = await digest.Server.VerifyAsync(request, digest.Lookup, proxy: false, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return (false, null);
            }

            switch (verification.Status)
            {
                case SipDigestVerificationStatus.Valid:
                    authenticationLimiter.RecordSuccess(source);
                    match = matcher.Match(invite.Source.RemoteEndPoint, request, context with { AuthenticatedUser = verification.UserName });
                    break;
                case SipDigestVerificationStatus.Malformed:
                    authenticationLimiter.RecordFailure(source);
                    await RefuseAsync(invite, 400, "Malformed Credentials", [], cache: false).ConfigureAwait(false);
                    return (false, null);
                case SipDigestVerificationStatus.UnknownUser or SipDigestVerificationStatus.WrongResponse or SipDigestVerificationStatus.Replayed:
                    // A retry with credentials that do not verify: 403, not another challenge (design section 6.1 step 3).
                    authenticationLimiter.RecordFailure(source);
                    Interlocked.Increment(ref authenticationFailures);
                    await RefuseAsync(invite, 403, null, [], cache: true).ConfigureAwait(false);
                    return (false, null);
                default:
                    // Missing, StaleNonce (stale=true), ForeignNonce, AlgorithmNotAllowed: a fresh challenge; never cached,
                    // since the answer reuses the Call-ID and From tag. An INVITE without credentials and one with a nonce
                    // this endpoint did not issue for its Call-ID count against the source; an expired nonce or an algorithm
                    // choice does not.
                    if (verification.Status is SipDigestVerificationStatus.Missing or SipDigestVerificationStatus.ForeignNonce)
                    {
                        authenticationLimiter.RecordFailure(source);
                        if (verification.Status == SipDigestVerificationStatus.ForeignNonce)
                        {
                            Interlocked.Increment(ref authenticationFailures);
                        }
                    }

                    Interlocked.Increment(ref challengesSent);
                    SipResponse challenge = digest.Server.CreateChallenge(request, proxy: false, stale: verification.ChallengeStale);
                    var headers = new List<SipHeader>();
                    foreach (string value in challenge.Headers.GetAll(SipHeaderNames.WwwAuthenticate))
                    {
                        headers.Add(new SipHeader(SipHeaderNames.WwwAuthenticate, value));
                    }

                    await RefuseAsync(invite, 401, null, headers, cache: false).ConfigureAwait(false);
                    return (false, null);
            }
        }

        switch (match.Status)
        {
            case SipTrunkMatchStatus.Matched:
                return (true, trunkLookup[match.Trunk!]);
            case SipTrunkMatchStatus.UnknownSource or SipTrunkMatchStatus.NumberNotAccepted when options.AcceptCallsWithoutTrunk:
                return (true, null);
            default:
                // 403 unknown source, 404 number not accepted (providers do not fail over on either: the call is
                // misaddressed), 403 for a foreign user or a caller the trunk does not allow.
                await RefuseAsync(invite, match.ResponseStatus ?? 403, null, [], cache: true).ConfigureAwait(false);
                return (false, null);
        }
    }

    /// <summary>The live state of the registration trunks for the matcher: their registered Contact user and flow connection.</summary>
    private SipRegistrationBinding[]? RegistrationBindings()
    {
        List<SipRegistrationBinding>? bindings = null;
        foreach (TrunkState trunk in trunkStates)
        {
            if (trunk.Registration is not { } registration)
            {
                continue;
            }

            bindings ??= [];
            bindings.Add(new SipRegistrationBinding(trunk.Trunk.Name, registration.Contact?.User, registration.CreateSendOptions().ConnectionId));
        }

        return bindings?.ToArray();
    }

    /// <summary>
    /// Runs the decision hook with its deadline (design section 11): null when it threw, returned null, or did not decide in
    /// time; also null when the caller cancelled or the endpoint stopped.
    /// </summary>
    private async Task<SipCallDecision?> DecideAsync(
        Func<SipIncomingCall, CancellationToken, ValueTask<SipCallDecision>> decide,
        SipIncomingCall incoming,
        CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(options.DecisionTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken, stopping.Token);
        try
        {
            Task<SipCallDecision> decided = decide(incoming, linked.Token).AsTask();
            return await decided.WaitAsync(options.DecisionTimeout, time, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is TimeoutException || (exception is OperationCanceledException && deadline.IsCancellationRequested))
        {
            Trace.TraceWarning($"SIP endpoint: the incoming call decision took longer than {options.DecisionTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s; answering 500.");
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || stopping.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"SIP endpoint: the incoming call decision failed; answering 500: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Answers an INVITE with Replaces and, once the new call is connected, ends the call it replaces with
    /// <see cref="AudioCallEnd.Transferred"/> (BYE at once, RFC 3891 section 3). If the new call never connects, the old one
    /// goes on.
    /// </summary>
    private static async Task AnswerReplacingAsync(SipAudioCall call, SipAudioCall replaced)
    {
        try
        {
            await call.AnswerAsync().ConfigureAwait(false);
            await call.WaitForConnectedAsync().ConfigureAwait(false);
        }
        catch (AudioCallException)
        {
            return;
        }

        await replaced.EndTransferredAsync(TimeSpan.Zero).ConfigureAwait(false);
    }

    /// <summary>Refuses an INVITE before admission with a final response, and caches the refusal when it is a final decision.</summary>
    private async Task RefuseAsync(SipIncomingInvite invite, int status, string? reasonPhrase, IReadOnlyList<SipHeader> headers, bool cache)
    {
        var rejection = new SipRejection(status, reasonPhrase, headers);
        if (cache && SipRejectionCache.TryGetKey(invite.Request, out var key))
        {
            rejections.Add(key, rejection);
        }

        try
        {
            await invite.RejectAsync(status, reasonPhrase, headers.Count == 0 ? null : rejection.Decorate).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Already answered (the stack stopped, or the session took it).
        }
    }

    private long limitedRefusalWindow;
    private int limitedRefusals;

    /// <summary>At most <see cref="MaxLimitedRefusalsPerSecond"/> bare 403s per second to over-limit sources; the rest are dropped.</summary>
    private bool TryTakeLimitedRefusal()
    {
        long second = time.GetTimestamp() / time.TimestampFrequency;
        lock (limitedRefusalGate)
        {
            if (second != limitedRefusalWindow)
            {
                limitedRefusalWindow = second;
                limitedRefusals = 0;
            }

            return ++limitedRefusals <= MaxLimitedRefusalsPerSecond;
        }
    }

    private const int MaxLimitedRefusalsPerSecond = 10;
    private readonly Lock limitedRefusalGate = new();
}
