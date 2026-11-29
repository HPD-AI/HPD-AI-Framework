#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using HPD.Media.Diagnostics;

namespace HPD.Media.Sip;

/// <summary>
/// The handler of new incoming INVITEs. It runs after 100 Trying went out and the core checks passed;
/// it accepts the INVITE into a session (<see cref="SipIncomingInvite.Accept"/>) or rejects it, and should return quickly
/// (the session answers later). The token fires when the peer cancels or the stack is disposed. A handler that throws
/// before the INVITE was accepted or rejected gets a 500 sent for it.
/// </summary>
/// <param name="invite">The incoming INVITE.</param>
/// <param name="cancellationToken">Cancelled on peer CANCEL or stack disposal.</param>
public delegate ValueTask SipIncomingInviteHandler(SipIncomingInvite invite, CancellationToken cancellationToken);

public sealed partial class SipStack
{
    private readonly ConcurrentDictionary<SipInviteSession, byte> sessions = new();
    private SipSessionHost? sessionHost;

    /// <summary>
    /// Gets or sets the handler of new incoming INVITEs; null answers them 480 Temporarily Unavailable.
    /// INVITEs in a dialog (re-INVITEs) go to their session, never here.
    /// </summary>
    public SipIncomingInviteHandler? IncomingInvite { get; set; }

    /// <summary>Gets the session host every INVITE session of the stack shares.</summary>
    internal SipSessionHost SessionHost => sessionHost ?? throw new InvalidOperationException("The stack has no session host.");

    /// <summary>
    /// Creates a user agent client INVITE session with <paramref name="descriptions"/> as its offer/answer
    /// handler; <see cref="SipInviteSession.InviteAsync"/> sends the INVITE. The stack's outbound proxy is preloaded unless
    /// <see cref="SipInviteOptions.Route"/> names a route, and the stack ends the session when it is disposed (CANCEL while
    /// calling, BYE once confirmed). Sessions accepted from <see cref="IncomingInvite"/> are tracked and ended the same way.
    /// </summary>
    /// <exception cref="ArgumentException">The options are invalid.</exception>
    /// <exception cref="ObjectDisposedException">The stack is disposed.</exception>
    public SipInviteSession CreateInvite(SipInviteOptions options, ISipSessionDescriptionHandler descriptions)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(descriptions);
        ThrowIfDisposing();
        return SipInviteSession.CreateUac(SessionHost, options, descriptions);
    }

    /// <summary>Maps a session end cause to its telemetry value.</summary>
    internal static SipTelemetrySessionEndCause TelemetryCause(SipSessionTermination end) => end.Cause switch
    {
        SipSessionEndCause.LocalBye => SipTelemetrySessionEndCause.LocalBye,
        SipSessionEndCause.RemoteBye => SipTelemetrySessionEndCause.RemoteBye,
        SipSessionEndCause.LocalCancel => SipTelemetrySessionEndCause.LocalCancel,
        SipSessionEndCause.RemoteCancel => SipTelemetrySessionEndCause.RemoteCancel,
        SipSessionEndCause.LocalReject or SipSessionEndCause.RemoteReject => SipTelemetrySessionEndCause.Rejected,
        SipSessionEndCause.Redirected => SipTelemetrySessionEndCause.Redirected,
        SipSessionEndCause.AckTimeout => SipTelemetrySessionEndCause.AckTimeout,
        SipSessionEndCause.SessionExpired => SipTelemetrySessionEndCause.SessionExpired,
        SipSessionEndCause.PrackTimeout => SipTelemetrySessionEndCause.PrackTimeout,
        SipSessionEndCause.Timeout => SipTelemetrySessionEndCause.Timeout,
        SipSessionEndCause.TransportFailed => SipTelemetrySessionEndCause.TransportFailed,
        SipSessionEndCause.AuthenticationFailed => SipTelemetrySessionEndCause.AuthenticationFailed,

        // The session ends for a missing answer with "no answer in ACK" or "no answer in PRACK" (design section 8.2).
        SipSessionEndCause.OfferAnswerFailed when end.Reason?.Text?.StartsWith("no answer", StringComparison.Ordinal) == true =>
            SipTelemetrySessionEndCause.MissingAnswer,
        SipSessionEndCause.OfferAnswerFailed => SipTelemetrySessionEndCause.AnswerNotAcceptable,
        SipSessionEndCause.DialogTerminated => SipTelemetrySessionEndCause.DialogTerminated,
        _ => SipTelemetrySessionEndCause.Disposed
    };

    /// <summary>Tracks a new session of either role so the stack can end it on disposal and count it while it lives.</summary>
    private void OnSessionCreated(SipInviteSession session)
    {
        if (sessions.TryAdd(session, 0))
        {
            Statistics.SessionStarted();
        }
    }

    /// <summary>Forgets an ended session, counts its cause, and emits its <see cref="SipSessionEndSample"/>.</summary>
    private void OnSessionTerminated(SipInviteSession session, SipSessionTermination end)
    {
        if (!sessions.TryRemove(session, out _))
        {
            return;
        }

        Statistics.SessionEnded(end.Cause);
        if (Options.Telemetry is { } telemetry)
        {
            long duration = (long)Time.GetElapsedTime(session.CreatedTimestamp).TotalMilliseconds;
            _ = telemetry.SessionEnd.Emit(new SipSessionEndSample { Cause = TelemetryCause(end), DurationMs = duration });
        }
    }

    private void InitializeSessions()
    {
        ISipSessionExtensionFactory[] extensions =
        [
            new SipReliableProvisionalsExtensionFactory(Options.ReliableProvisionals, Options.OfferReliableProvisionals),
            new SipSessionTimerExtensionFactory(Options.SessionTimers),
            new SipReferExtensionFactory()
        ];
        IReadOnlyList<string> hostTags = ["replaces"];
        sessionHost = new SipSessionHost(Dialogs, LocalContactFor)
        {
            Timers = () => Timers,
            UserAgent = Options.UserAgent,
            OptionTags = hostTags,
            Extensions = extensions,
            OutboundRoute = Options.OutboundProxy is { } proxy ? [proxy] : null,
            SessionCreated = OnSessionCreated,
            SessionTerminated = OnSessionTerminated,
            UnhandledException = static exception => Trace.TraceWarning($"SIP INVITE session failed: {exception.Message}")
        };

        // Supported and the Require check list exactly what is implemented and enabled (design 10.6).
        Responder.SupportedOptionTags = hostTags.Concat(extensions.SelectMany(static factory => factory.OptionTags))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var core = new List<SipMethod> { SipMethod.Invite, SipMethod.Ack, SipMethod.Bye, SipMethod.Cancel, SipMethod.Options, SipMethod.Update };
        if (Options.ReliableProvisionals != SipReliableProvisionals.Never || Options.OfferReliableProvisionals)
        {
            core.Add(SipMethod.Prack);
        }

        Responder.CoreMethods = core;
        Statistics.ActiveSessionCount = CountActiveSessions;
    }

    /// <summary>
    /// The local Contact of a session: for an INVITE we received, the address of the listener it arrived
    /// on toward its source; for one we send, the address advertised toward the Request-URI. <c>transport=</c> for TCP/TLS,
    /// <c>sips</c> for a sips remote URI.
    /// </summary>
    private SipNameAddress LocalContactFor(SipUri remote, SipTransportInfo? arrivedOn)
    {
        if (arrivedOn is not null)
        {
            SipAdvertisedAddress advertised = Transport.GetAdvertisedAddress(arrivedOn.Protocol, arrivedOn.RemoteEndPoint.Address);
            bool secure = remote.IsSecure && arrivedOn.Protocol == SipTransportProtocol.Tls;
            return new SipNameAddress(ContactUri(null, advertised.Host, advertised.Port, arrivedOn.Protocol, secure));
        }

        return new SipNameAddress(CreateContactUri(null, remote, null));
    }

    /// <summary>Hands a new INVITE to <see cref="IncomingInvite"/> after the session layer's own checks (420, 422).</summary>
    private ValueTask DispatchInviteAsync(ISipServerTransaction transaction)
    {
        if (IncomingInvite is not { } handler)
        {
            RespondCore(transaction, 480, null);
            return ValueTask.CompletedTask;
        }

        if (SipIncomingInvite.TryCreate(SessionHost, transaction) is not { } invite)
        {
            return ValueTask.CompletedTask;
        }

        Interlocked.Increment(ref inFlightHandlers);
        Task task = RunAsync();
        handlerTasks[task] = 0;
        _ = task.ContinueWith(
            static (completed, state) => ((SipStack)state!).handlerTasks.TryRemove(completed, out _),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return ValueTask.CompletedTask;

        async Task RunAsync()
        {
            await Task.Yield();
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(DisposalToken, transaction.Cancelled);
            try
            {
                await handler(invite, linked.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Statistics.CountHandlerFailure();
                if (exception is not OperationCanceledException || !linked.IsCancellationRequested)
                {
                    Trace.TraceWarning($"SIP INVITE handler failed: {exception.Message}");
                }

                if (transaction.LastResponse is null or { IsProvisional: true })
                {
                    try
                    {
                        await invite.RejectAsync(500).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                        // Already accepted into a session, which owns the INVITE now.
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref inFlightHandlers);
            }
        }
    }

    private int CountActiveSessions()
    {
        int count = 0;
        foreach (SipInviteSession session in sessions.Keys)
        {
            if (session.State != SipInviteSessionState.Terminated)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Ends every live session of either role the way its state requires: CANCEL for a calling user agent
    /// client, a final response for an unanswered user agent server, BYE for a confirmed session (held until the ACK of an
    /// unacknowledged 2xx).
    /// </summary>
    private IEnumerable<Task> EndSessionsForDisposal()
    {
        foreach (SipInviteSession session in sessions.Keys)
        {
            if (session.State != SipInviteSessionState.Terminated)
            {
                yield return EndAsync(session);
            }
        }

        static async Task EndAsync(SipInviteSession session)
        {
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or SipSessionException)
            {
            }
        }
    }

    private ValueTask DisposeSessionsAsync()
    {
        sessions.Clear();
        return ValueTask.CompletedTask;
    }
}
