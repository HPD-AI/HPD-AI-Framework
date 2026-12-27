#nullable enable

using System.Globalization;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.Sip;

namespace HPD.Calls.Sip;

/// <summary>Hold, and the call's offer/answer handler.</summary>
public sealed partial class SipCall
{
    /// <summary>
    /// Holds the call: a re-INVITE (an UPDATE while the dialog is early) offering <c>sendonly</c>, <c>inactive</c>, or
    /// <c>sendonly</c> with <c>c=0.0.0.0</c> (<see cref="SipCallOptions.HoldStyle"/>); <c>inactive</c> when the peer
    /// already holds this side. While held, the application's outbound audio is not sent (the audio pipeline's idle fill keeps
    /// the RTP flowing for NATs and PBX timers) and the media timeout is suspended. Running playbacks
    /// (<see cref="CallAudio.PlayAsync(HPD.Audio.Primitives.IAudioSource, CancellationToken)"/>) pause as with
    /// <see cref="CallAudio.PauseAsync"/>, their unplayed audio kept, and a playback started while held waits;
    /// <see cref="ResumeAsync"/> lets them go on. This pause is separate from the application's own: playback goes on once
    /// neither holds it. Frames written straight to <see cref="CallAudio.Outbound"/> while held are dropped. Does
    /// nothing when already held.
    /// </summary>
    /// <param name="cancellationToken">Cancels the pending re-INVITE (CANCEL); the call then stays as it was.</param>
    /// <exception cref="CallException">
    /// The peer refused the re-INVITE (488, or 491 after the retries): <see cref="CallFailure.RenegotiationRejected"/>, and
    /// the call stays as it was; the call is not connected or ended: <see cref="CallFailure.InvalidState"/>. A 481 or 408
    /// ends the call.
    /// </exception>
    public ValueTask HoldAsync(CancellationToken cancellationToken = default) => ChangeHoldAsync(held: true, cancellationToken);

    /// <summary>
    /// Resumes a call this side held: a re-INVITE offering <c>sendrecv</c>; the outbound audio flows again, and playbacks the
    /// hold paused go on, unless the application paused them too (<see cref="CallAudio.PauseAsync"/>). Does
    /// nothing when not held.
    /// </summary>
    /// <param name="cancellationToken">Cancels the pending re-INVITE (CANCEL); the call then stays held.</param>
    /// <exception cref="CallException">
    /// The peer refused the re-INVITE: <see cref="CallFailure.RenegotiationRejected"/>, and the call stays held; the call
    /// is not connected or ended: <see cref="CallFailure.InvalidState"/>.
    /// </exception>
    public ValueTask ResumeAsync(CancellationToken cancellationToken = default) => ChangeHoldAsync(held: false, cancellationToken);

    private async ValueTask ChangeHoldAsync(bool held, CancellationToken cancellationToken)
    {
        ThrowIfEnded();
        if (State != CallState.Connected && session.State != SipInviteSessionState.Early)
        {
            throw new CallException(CallFailure.InvalidState, "A call is held or resumed once it is connected, or in an early dialog that allows UPDATE.");
        }

        await modifyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfEnded();
            if (IsOnHold == held)
            {
                return;
            }

            descriptions.SetDesiredHold(held);
            SipModifyMethod method = State == CallState.Connected ? SipModifyMethod.Reinvite : SipModifyMethod.Update;
            SipModifyOutcome outcome;
            try
            {
                outcome = await session.ModifyAsync(new SipModifyOptions { Method = method }, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                descriptions.SetDesiredHold(!held);
                throw new CallException(CallFailure.InvalidState, "The call cannot be " + (held ? "held" : "resumed") + " now: " + exception.Message);
            }
            catch (SipSessionException exception)
            {
                descriptions.SetDesiredHold(!held);
                throw EndedException(exception.Termination);
            }

            if (outcome.Kind != SipModifyOutcomeKind.Accepted)
            {
                descriptions.SetDesiredHold(!held);
            }

            switch (outcome.Kind)
            {
                case SipModifyOutcomeKind.Accepted:
                    SetLocalHold(held);
                    await descriptions.RunMediaAsync(async () =>
                    {
                        if (held)
                        {
                            // The application's playbacks pause before their audio would be dropped: what they queued is
                            // taken back, nothing counts as heard while held, and they go on from there on resume.
                            await PauseOutboundAudioForCallKindAsync().ConfigureAwait(false);
                            ApplyOutboundHold(held: true);
                        }
                        else
                        {
                            ApplyOutboundHold(held: false);
                            ResumeOutboundAudioForCallKind();
                        }
                    }).ConfigureAwait(false);
                    break;
                case SipModifyOutcomeKind.Rejected:
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new CallException(
                        CallFailure.RenegotiationRejected,
                        "The peer refused the " + (held ? "hold" : "resume") + " re-offer (" + outcome.StatusCode.ToString(CultureInfo.InvariantCulture) + "); the call is unchanged.");
                default:
                    throw new CallException(CallFailure.InvalidState, "The call ended during the " + (held ? "hold" : "resume") + " re-offer.");
            }
        }
        finally
        {
            modifyGate.Release();
        }
    }

    /// <summary>
    /// The call's <see cref="ISipSessionDescriptionHandler"/> (design section 5.1): RFC 3264 through a
    /// <see cref="SipSdpNegotiator"/> and RTP through a <see cref="SipRtpMedia"/>, reattaching every audio pipeline to the call's
    /// audio endpoints.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every callback runs on the session's executor, one at a time; the handler state below is confined to it, except the
    /// volatile flags the call reads. Callbacks await only the negotiator and the call's own media work, never a session
    /// operation (the session's executor would wait for itself). Media work (start, apply, rollback re-apply, release) runs in
    /// one FIFO chain, so the synchronous callbacks (<see cref="OfferFailed"/>, <see cref="AnswerDiscarded"/>) queue theirs in
    /// order with the asynchronous ones and with the call's teardown.
    /// </para>
    /// <para>
    /// Forking (RFC 3960 section 3.1): the first early dialog with SDP owns early media; other forks' early answers are
    /// recorded, not applied. Early answers enter the negotiator as provisional, so the 2xx of any fork completes the offer;
    /// when that fork is not the early-media fork, the media switches to it. A 2xx that repeats (or omits) the early answer of
    /// its own fork never reaches the handler; the next exchange then completes the offer with the recorded answer first.
    /// </para>
    /// </remarks>
    private sealed class DescriptionHandler : ISipSessionDescriptionHandler
    {
        private static readonly IReadOnlyList<string> SdpOnly = ["application/sdp"];

        private readonly SipCall call;
        private readonly SipCallOptions options;
        private readonly bool refusesEverything;
        private readonly SipRtpMediaHandlers handlers;
        private readonly object chainGate = new();
        private readonly Dictionary<string, string> earlyAnswers = new(StringComparer.Ordinal);
        private Task chain = Task.CompletedTask;
        private SipRtpMedia? media;
        private SipSdpNegotiator? negotiator;
        private SipMediaOptions mediaOptions;
        private int sdes;
        private bool committedHold;
        private SdpMediaDirection? offeredDirection;
        private string? earlyMediaTag;
        private volatile bool desiredHold;
        private volatile bool renewKeys;
        private volatile bool earlyMediaActive;
        private volatile bool timeoutSuppressed;
        private volatile bool closed;

        public DescriptionHandler(SipCall call, SipCallOptions options, SipRtpMedia media, SdesMode sdes, bool refusesEverything)
        {
            this.call = call;
            this.options = options;
            this.media = media;
            this.sdes = (int)sdes;
            this.refusesEverything = refusesEverything;
            mediaOptions = options.ToMediaOptions(sdes);
            negotiator = new SipSdpNegotiator(mediaOptions, media.LocalAddresses);
            handlers = new SipRtpMediaHandlers
            {
                TelephoneEventReceived = call.OnRfc4733,
                Alert = call.TransportAlertHandler,
                CaptureTimeline = call.CaptureTimeline
            };
        }

        public IReadOnlyList<string> ContentTypes => SdpOnly;

        /// <summary>Gets whether early media from a provisional answer runs (outbound).</summary>
        public bool EarlyMediaActive => earlyMediaActive;

        /// <summary>Gets whether the next initial offer carries best-effort crypto (<c>RTP/AVP</c> with <c>a=crypto</c>).</summary>
        public bool OffersBestEffortCrypto => (SdesMode)Volatile.Read(ref sdes) == SdesMode.BestEffort;

        // ---- the call's controls (any thread) ----

        /// <summary>Makes the next initial offer plain RTP: the retry after a 488 to a best-effort SRTP offer.</summary>
        public void DropCrypto()
        {
            Volatile.Write(ref sdes, (int)SdesMode.Off);
            Volatile.Write(ref mediaOptions, options.ToMediaOptions(SdesMode.Off));

            // The 488 released the media (OfferFailed); the retry's CreateOfferAsync binds new ports with a plain negotiator.
            Volatile.Write(ref negotiator, null);
        }

        public void SetDesiredHold(bool held) => desiredHold = held;

        public void RenewKeysOnNextOffer() => renewKeys = true;

        public void SuppressTimeoutUntilResume() => timeoutSuppressed = true;

        /// <summary>Restarts the media timeout after a hold that suspended an expiry (the session's alert fires once until restarted).</summary>
        public void RestartTimeoutIfSuppressed()
        {
            if (!timeoutSuppressed)
            {
                return;
            }

            timeoutSuppressed = false;
            QueueMedia(() =>
            {
                if (call.Pipeline is { } running && call.Transport is { } carrying && Volatile.Read(ref negotiator)?.CurrentMedia is { } current)
                {
                    // UpdateRemote restarts latching and the media timeout (RtpTransport.UpdateRemote); the pipeline's inbound stream restarts too.
                    carrying.UpdateRemote(current.RemoteRtp, current.RemoteRtcp);
                    running.ResetInbound();
                }

                return Task.CompletedTask;
            });
        }

        /// <summary>Releases the media for good: the call is closing.</summary>
        public async Task CloseAsync()
        {
            closed = true;
            SipRtpMedia? old = Interlocked.Exchange(ref media, null);
            Volatile.Write(ref negotiator, null);
            await RunMediaAsync(async () =>
            {
                call.DetachMedia();
                if (old is not null)
                {
                    await old.DisposeAsync().ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }

        // ---- ISipSessionDescriptionHandler (the session's executor) ----

        public async ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken)
        {
            if (refusesEverything)
            {
                // Required SRTP over signaling that may not carry keys: no offer this call could send (design section 7.1).
                throw new SipSdpException(SipSdpFailure.CryptoRequired, "SRTP is required and its keys need TLS signaling.");
            }

            SipSdpNegotiator current = EnsureNegotiator();
            SdpMediaDirection direction;
            switch (context.Kind)
            {
                case SipOfferKind.InitialInvite:
                    ResetForks();
                    direction = SdpMediaDirection.SendRecv;
                    break;
                case SipOfferKind.SessionRefresh:
                    // RFC 4028 section 7.4: a refresh re-offers the unchanged description; the negotiator keeps its o= version.
                    await CompleteEarlyOfferAsync(cancellationToken).ConfigureAwait(false);
                    direction = OfferDirection(committedHold);
                    break;
                case SipOfferKind.Reinvite or SipOfferKind.Update or SipOfferKind.Prack:
                    await CompleteEarlyOfferAsync(cancellationToken).ConfigureAwait(false);
                    if (renewKeys)
                    {
                        renewKeys = false;
                        current.RenewKeys();
                    }

                    direction = OfferDirection(desiredHold);
                    break;
                default:
                    // Our offer in a 2xx or reliable provisional to an INVITE without one.
                    direction = OfferDirection(committedHold);
                    break;
            }

            offeredDirection = direction;
            return SipBody.Sdp(current.CreateOffer(direction));
        }

        public async ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken)
        {
            bool initial = context.Kind == SipOfferKind.InitialInvite;
            string agent = call.WarningAgentHost;
            if (refusesEverything)
            {
                const string text = "SRTP is required and its keys need TLS signaling";
                if (initial)
                {
                    call.NoteAnswerFailure(CallFailure.NotAcceptable, "The caller's offer was refused: " + text + ".");
                }

                return SipAnswerResult.Reject(488, Warning(399, agent, text));
            }

            SipSdpNegotiator current;
            try
            {
                current = EnsureNegotiator();
            }
            catch (Exception exception) when (exception is CallException or InvalidOperationException)
            {
                return SipAnswerResult.Reject(500, Warning(399, agent, exception.Message));
            }

            if (!initial)
            {
                await CompleteEarlyOfferAsync(cancellationToken).ConfigureAwait(false);
            }

            SdpMediaDirection preferred = committedHold ? OfferDirection(held: true) : SdpMediaDirection.SendRecv;
            string answer;
            SipNegotiatedMedia negotiated;
            try
            {
                (answer, negotiated) = await current.AnswerAsync(offer.GetText(), preferred, cancellationToken).ConfigureAwait(false);
            }
            catch (SipSdpException exception)
            {
                if (initial)
                {
                    call.NoteAnswerFailure(
                        exception.Failure == SipSdpFailure.NoCommonCodec ? CallFailure.NoCommonCodec : CallFailure.NotAcceptable,
                        "The caller's offer was refused with 488: " + exception.Message);
                }

                return SipAnswerResult.Reject(488, WarningFor(exception, agent));
            }

            SipRtpMedia? target = Volatile.Read(ref media);
            try
            {
                await RunMediaAsync(() => StartOrApplyAsync(target, negotiated, cancellationToken)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The peer cancelled the (re-)INVITE while the media started: no answer goes out, so none stays negotiated.
                RollbackAnswer(current);
                throw;
            }
            catch (Exception exception)
            {
                RollbackAnswer(current);
                if (initial)
                {
                    call.NoteAnswerFailure(CallFailure.NotAcceptable, "The media for the caller's offer could not start: " + exception.Message);
                }

                return SipAnswerResult.Reject(500, Warning(399, agent, "media could not start: " + exception.Message));
            }

            if ((negotiated.Changes & SipMediaChange.Removed) != 0)
            {
                // The answer rejects the removed stream; then the call ends (audio is its only stream).
                call.ScheduleRemovedAudio();
            }
            else
            {
                UpdateRemoteHold(negotiated, preferred);
            }

            return SipAnswerResult.Accept(SipBody.Sdp(answer));
        }

        public async ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken)
        {
            SipSdpNegotiator? current = Volatile.Read(ref negotiator);
            if (current is null || closed)
            {
                return SipApplyResult.Reject("the call has ended");
            }

            string text = answer.GetText();
            bool early = context.Response is { IsProvisional: true };
            if (context.OfferKind == SipOfferKind.InitialInvite && call.Direction == CallDirection.Outbound)
            {
                return early
                    ? await ApplyEarlyAnswerAsync(current, text, context.RemoteTag ?? string.Empty, cancellationToken).ConfigureAwait(false)
                    : await ApplyFinalAnswerAsync(current, text, cancellationToken).ConfigureAwait(false);
            }

            // An answer to our re-INVITE, UPDATE, refresh, or PRACK offer, or to our offer in a 2xx or reliable provisional.
            SdpMediaDirection offered = offeredDirection ?? SdpMediaDirection.SendRecv;
            SipNegotiatedMedia negotiated;
            try
            {
                negotiated = await current.ApplyAnswerAsync(text, provisional: early, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SipSdpException or InvalidOperationException)
            {
                return SipApplyResult.Reject(Sanitize(exception.Message));
            }

            if ((negotiated.Changes & SipMediaChange.Removed) != 0)
            {
                // A removed audio stream ends the call: the session acknowledges and sends BYE with Reason: SIP;cause=488.
                return SipApplyResult.Reject("the answer removed the audio stream");
            }

            if (!early)
            {
                if (context.OfferKind is SipOfferKind.Reinvite or SipOfferKind.Update)
                {
                    committedHold = desiredHold;
                }

                offeredDirection = null;
            }

            try
            {
                await RunMediaAsync(() => StartOrApplyAsync(Volatile.Read(ref media), negotiated, cancellationToken)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return SipApplyResult.Reject(Sanitize("media could not be applied: " + exception.Message));
            }

            UpdateRemoteHold(negotiated, offered);
            return SipApplyResult.Accept();
        }

        public void OfferFailed(SipOfferContext context, SipResponse? response)
        {
            // The hold the offer asked for stays desired: a 491 is retried by the session with a new offer, and the call
            // reverts the desired hold itself when the modification ends rejected.
            offeredDirection = null;
            SipSdpNegotiator? current = Volatile.Read(ref negotiator);
            if (current is { HasOutstandingOffer: true })
            {
                // Design decision 26: the local description, its version, the keys, and the media return to before the offer.
                SipNegotiatedMedia? restore = current.RollbackOffer();
                if (restore is not null)
                {
                    SipRtpMedia? target = Volatile.Read(ref media);
                    QueueMedia(() => StartOrApplyAsync(target, restore, CancellationToken.None));
                }
            }

            if (context.Kind == SipOfferKind.InitialInvite && call.Direction == CallDirection.Outbound)
            {
                bool earlyMediaRan = earlyMediaActive;
                ResetForks();

                // A failed INVITE releases its ports at once (finding 11); a retry binds new ones. A 491 is retried by the
                // session itself in a moment with the same media, unless early media had started.
                if (response?.StatusCode != 491 || earlyMediaRan)
                {
                    ReleaseMedia();
                }
            }
        }

        public void AnswerDiscarded(SipOfferContext context)
        {
            SipSdpNegotiator? current = Volatile.Read(ref negotiator);
            if (current is { CanRollbackAnswer: true })
            {
                RollbackAnswer(current);
            }
            else if (context.Kind == SipOfferKind.InitialInvite)
            {
                ReleaseMedia();
            }
        }

        // ---- helpers (the session's executor) ----

        private async ValueTask<SipApplyResult> ApplyEarlyAnswerAsync(SipSdpNegotiator current, string text, string tag, CancellationToken cancellationToken)
        {
            earlyAnswers[tag] = text;
            if (earlyMediaTag is not null && !string.Equals(earlyMediaTag, tag, StringComparison.Ordinal))
            {
                // Another fork already owns early media (RFC 3960 section 3.1): record this answer for its 2xx, do not apply it.
                return SipApplyResult.Accept();
            }

            SipNegotiatedMedia negotiated;
            try
            {
                negotiated = await current.ApplyAnswerAsync(text, provisional: true, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SipSdpException or InvalidOperationException)
            {
                earlyAnswers.Remove(tag);
                return SipApplyResult.Reject(Sanitize(exception.Message));
            }

            earlyMediaTag = tag;
            try
            {
                await RunMediaAsync(() => StartOrApplyAsync(Volatile.Read(ref media), negotiated, cancellationToken)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return SipApplyResult.Reject(Sanitize("early media could not start: " + exception.Message));
            }

            earlyMediaActive = (negotiated.Changes & SipMediaChange.Removed) == 0;
            UpdateRemoteHold(negotiated, SdpMediaDirection.SendRecv);
            return SipApplyResult.Accept();
        }

        private async ValueTask<SipApplyResult> ApplyFinalAnswerAsync(SipSdpNegotiator current, string text, CancellationToken cancellationToken)
        {
            // The answering fork wins: the negotiator answers against its SDP, replacing another fork's early media.
            SipNegotiatedMedia negotiated;
            try
            {
                negotiated = await current.ApplyAnswerAsync(text, provisional: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SipSdpException or InvalidOperationException)
            {
                return SipApplyResult.Reject(Sanitize(exception.Message));
            }

            if ((negotiated.Changes & SipMediaChange.Removed) != 0)
            {
                return SipApplyResult.Reject("the answer rejected the audio stream");
            }

            earlyMediaTag = null;
            earlyAnswers.Clear();
            offeredDirection = null;
            try
            {
                await RunMediaAsync(() => StartOrApplyAsync(Volatile.Read(ref media), negotiated, cancellationToken)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return SipApplyResult.Reject(Sanitize("media could not start: " + exception.Message));
            }

            UpdateRemoteHold(negotiated, SdpMediaDirection.SendRecv);
            return SipApplyResult.Accept();
        }

        /// <summary>
        /// Completes the initial offer with the early answer of the fork that answered, when its 2xx repeated or omitted that
        /// answer (the session then never passes it again).
        /// </summary>
        private async ValueTask CompleteEarlyOfferAsync(CancellationToken cancellationToken)
        {
            if (earlyMediaTag is not { } tag || Volatile.Read(ref negotiator) is not { HasOutstandingOffer: true } current ||
                call.session.Dialog?.Id.RemoteTag is not { } confirmed || !string.Equals(confirmed, tag, StringComparison.Ordinal) ||
                !earlyAnswers.TryGetValue(tag, out string? text))
            {
                return;
            }

            earlyMediaTag = null;
            earlyAnswers.Clear();
            try
            {
                SipNegotiatedMedia negotiated = await current.ApplyAnswerAsync(text, provisional: false, cancellationToken).ConfigureAwait(false);
                await RunMediaAsync(() => StartOrApplyAsync(Volatile.Read(ref media), negotiated, cancellationToken)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is SipSdpException or InvalidOperationException)
            {
                SipEndpointLog.EarlyAnswerFailed(call.logger, exception, call.Id);
            }
        }

        private SipSdpNegotiator EnsureNegotiator()
        {
            if (closed)
            {
                throw new InvalidOperationException("The call has ended.");
            }

            SipRtpMedia? bound = Volatile.Read(ref media);
            if (bound is null)
            {
                // A new INVITE attempt after the previous one released its ports (a 488 retry, a redirect).
                bound = SipCallMediaBinding.BindMedia(options);
                Volatile.Write(ref media, bound);
                Volatile.Write(ref negotiator, null);
            }

            SipSdpNegotiator? current = Volatile.Read(ref negotiator);
            if (current is null)
            {
                current = new SipSdpNegotiator(Volatile.Read(ref mediaOptions), bound.LocalAddresses);
                Volatile.Write(ref negotiator, current);
            }

            return current;
        }

        private SdpMediaDirection OfferDirection(bool held)
        {
            if (!held)
            {
                return SdpMediaDirection.SendRecv;
            }

            // RFC 3264 section 8.4: hold with sendonly, or inactive when the peer already holds this side.
            return call.IsRemoteHold || options.HoldStyle == SipHoldStyle.Inactive ? SdpMediaDirection.Inactive : SdpMediaDirection.SendOnly;
        }

        private void UpdateRemoteHold(SipNegotiatedMedia negotiated, SdpMediaDirection preferred)
        {
            bool wantedToSend = preferred is SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly;
            if (negotiated.RemoteLegacyHold)
            {
                call.SetRemoteHold(true);
            }
            else if (wantedToSend)
            {
                // The peer holds when it narrowed what this side may send: sendonly or inactive from its side.
                call.SetRemoteHold(!negotiated.MediaMap.CanSend);
            }
        }

        private void RollbackAnswer(SipSdpNegotiator current)
        {
            if (!current.CanRollbackAnswer)
            {
                return;
            }

            SipNegotiatedMedia? restore = current.RollbackAnswer();
            if (restore is null)
            {
                // The discarded answer was the dialog's first: no media remains to run.
                ReleaseMedia();
                return;
            }

            SipRtpMedia? target = Volatile.Read(ref media);
            QueueMedia(() => StartOrApplyAsync(target, restore, CancellationToken.None));
            UpdateRemoteHold(restore, committedHold ? OfferDirection(held: true) : SdpMediaDirection.SendRecv);
        }

        private void ReleaseMedia()
        {
            earlyMediaActive = false;
            SipRtpMedia? old = Interlocked.Exchange(ref media, null);
            Volatile.Write(ref negotiator, null);
            if (old is null)
            {
                return;
            }

            QueueMedia(async () =>
            {
                call.DetachMedia();
                await old.DisposeAsync().ConfigureAwait(false);
            });
        }

        private void ResetForks()
        {
            earlyMediaTag = null;
            earlyAnswers.Clear();
            earlyMediaActive = false;
        }

        // ---- the media chain ----

        /// <summary>Starts the media for its first negotiation, or applies a later one, and attaches the pipeline to the call.</summary>
        private async Task StartOrApplyAsync(SipRtpMedia? target, SipNegotiatedMedia negotiated, CancellationToken cancellationToken)
        {
            if (target is null || !ReferenceEquals(target, Volatile.Read(ref media)))
            {
                // Released meanwhile (the INVITE failed or the call closed).
                return;
            }

            AudioPipeline running;
            if (target.Pipeline is null)
            {
                if ((negotiated.Changes & SipMediaChange.Removed) != 0)
                {
                    return;
                }

                running = await target.StartAsync(negotiated, call.PipelineInboundAudioSink, handlers, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // A replacement transport and pipeline (new keys, codec, path, rtcp-mux) keeps the call's endpoints (finding 10).
                running = await target.ApplyAsync(negotiated, cancellationToken).ConfigureAwait(false);
            }

            if (ReferenceEquals(target, Volatile.Read(ref media)))
            {
                call.AttachMedia(running, target.Transport!);
            }
        }

        public Task RunMediaAsync(Func<Task> work)
        {
            lock (chainGate)
            {
                Task next = chain.ContinueWith(static (_, state) => ((Func<Task>)state!)(), work, CancellationToken.None, TaskContinuationOptions.DenyChildAttach, TaskScheduler.Default).Unwrap();
                chain = next.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return next;
            }
        }

        private void QueueMedia(Func<Task> work)
        {
            Task queued = RunMediaAsync(work);
            _ = queued.ContinueWith(
                static (task, state) => SipEndpointLog.MediaWorkFailed(((SipCall)state!).logger, task.Exception?.GetBaseException(), ((SipCall)state!).Id),
                call,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    /// <summary>Gets the warn-agent of this side's Warning headers: the host of the local Contact.</summary>
    private string WarningAgentHost => WarningAgent(session.LocalContact.Uri);
}
