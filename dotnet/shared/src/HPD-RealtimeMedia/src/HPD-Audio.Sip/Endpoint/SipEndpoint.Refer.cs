#nullable enable

using System.Diagnostics;
using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>Incoming transfers: a peer's REFER (design section 5.3, RFC 3515).</summary>
public sealed partial class SipEndpoint
{
    /// <summary>How long the transferred call waits for the peer's BYE after the new call connected (livekit waits 1 s, <c>sip/pkg/sip/inbound.go:2100</c>).</summary>
    private static readonly TimeSpan TransferHangUpWait = TimeSpan.FromSeconds(2);

    /// <summary>Takes a REFER off the session's executor; the decision and the new call run outside it (finding 13).</summary>
    private void OnReferReceived(TrackedCall tracked, SipReferRequest refer) => _ = Task.Run(() => HandleReferAsync(tracked, refer));

    /// <summary>
    /// Decides and carries out an incoming transfer: <see cref="SipEndpointOptions.TransferRequested"/> (603 by default, 500
    /// when it fails or takes too long); accepted, 202 (the stack sends the first NOTIFY, 100 Trying), a new outbound call to
    /// the target through the same trunk, NOTIFY 180/183 as it progresses and its final status, and the original call ends
    /// with <see cref="AudioCallEnd.Transferred"/> once the new call connects. On failure the original call goes on.
    /// </summary>
    private async Task HandleReferAsync(TrackedCall tracked, SipReferRequest refer)
    {
        SipAudioCall call = tracked.Call;
        if (IsStopping)
        {
            await RejectReferAsync(refer, 503, null).ConfigureAwait(false);
            return;
        }

        if (Interlocked.CompareExchange(ref tracked.Transferring, 1, 0) != 0)
        {
            // One incoming transfer of a call at a time (RFC 3261 section 14.2's 491 for a request in progress).
            await RejectReferAsync(refer, 491, null).ConfigureAwait(false);
            return;
        }

        try
        {
            SipUri target = refer.Target.Headers.Count > 0 ? refer.Target.WithHeaders(SipParameters.Empty) : refer.Target;
            bool? allowed = await DecideTransferAsync(new SipTransferRequest(call, refer, target)).ConfigureAwait(false);
            if (allowed is not true)
            {
                await RejectReferAsync(refer, allowed is null ? 500 : 603, null).ConfigureAwait(false);
                return;
            }

            Placement placement;
            try
            {
                placement = PrepareTransfer(tracked, refer, target);
            }
            catch (ArgumentException exception)
            {
                Trace.TraceWarning($"SIP endpoint: refusing a REFER on call {call.Id}: {exception.Message}");
                await RejectReferAsync(refer, 400, "Bad Refer-To").ConfigureAwait(false);
                return;
            }

            try
            {
                await refer.AcceptAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }

            // From here a BYE from the referrer ends the call as transferred, not as hung up.
            call.MarkIncomingTransferAccepted();
            SipAudioCall transferred;
            try
            {
                transferred = await PlaceAsync(placement, options.RingingTimeout, null, null, call, stopping.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is AudioCallException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
            {
                Trace.TraceWarning($"SIP endpoint: the call for a transfer of {call.Id} could not be placed: {exception.Message}");
                call.MarkIncomingTransferFailed();
                await NotifyAsync(refer, 503, "Service Unavailable").ConfigureAwait(false);
                return;
            }

            if (await ReportTransferAsync(refer, transferred).ConfigureAwait(false))
            {
                await call.EndTransferredAsync(TransferHangUpWait).ConfigureAwait(false);
            }
            else
            {
                call.MarkIncomingTransferFailed();
            }
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"SIP endpoint: the transfer of call {call.Id} failed: {exception.Message}");
            call.MarkIncomingTransferFailed();
        }
        finally
        {
            Volatile.Write(ref tracked.Transferring, 0);
        }
    }

    /// <summary>Runs the transfer hook with its deadline: true to accept, false to refuse (603), null when it failed or took too long (500).</summary>
    private async Task<bool?> DecideTransferAsync(SipTransferRequest request)
    {
        if (options.TransferRequested is not { } decide)
        {
            return false;
        }

        using var deadline = new CancellationTokenSource(options.DecisionTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stopping.Token);
        try
        {
            return await decide(request, linked.Token).AsTask().WaitAsync(options.DecisionTimeout, time).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"SIP endpoint: the transfer decision for call {request.Call.Id} failed or took too long; answering 500: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Builds the INVITE of a transfer's new call (design section 5.3): through the call's trunk when it can place calls, with
    /// the referrer's route set when the target is on the referrer's host; without such a trunk, back along the referrer's
    /// route. The new INVITE carries the Refer-To's Replaces (attended transfer, RFC 3891 section 6.2), its other URI headers
    /// the stack does not own (RFC 3515 section 2.1), and Referred-By (RFC 3892 section 3).
    /// </summary>
    private Placement PrepareTransfer(TrackedCall tracked, SipReferRequest refer, SipUri target)
    {
        SipAudioCall call = tracked.Call;
        SipInviteSession session = call.SipSession;
        SipDialog? dialog = session.Dialog;
        TrunkState? trunk = tracked.Trunk;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (SipParameter header in refer.Target.Headers)
        {
            if (header.Value is { } value && !header.Name.Equals("body", StringComparison.OrdinalIgnoreCase) &&
                !header.Name.Equals(SipHeaderNames.Replaces, StringComparison.OrdinalIgnoreCase) && !SipOutboundTrunk.IsReservedHeader(header.Name))
            {
                headers[header.Name] = value;
            }
        }

        if (refer.Replaces is { } replaces)
        {
            headers[SipHeaderNames.Replaces] = replaces.ToString();
        }

        if (refer.ReferredBy is { } referredBy && !headers.ContainsKey(SipHeaderNames.ReferredBy))
        {
            headers[SipHeaderNames.ReferredBy] = referredBy.ToString();
        }

        SipOutboundTrunk.ValidateHeaders(headers, "The Refer-To", "refer");
        bool sameHost = target.IsSip && dialog is not null && SameHost(target, dialog.RemoteTarget);
        IReadOnlyList<SipUri>? referrerRoute = dialog is null ? null : [.. dialog.RouteSet.Select(static hop => hop.Uri)];
        SipTransportProtocol? referrerTransport = target.Transport is null ? session.Request.Transport?.Protocol : null;

        if (trunk is { Trunk.Outbound: not null } or { Trunk.Registration: not null })
        {
            string to = target.IsSip ? target.ToString() : NumberOf(target);
            SipOutboundAddressing addressing = SipOutboundAddressing.Create(trunk!.Trunk, to, headers: headers);
            SipInviteOptions invite = WithRegistration(trunk, SipAudioCall.CreateInviteOptions(addressing, trunk.Trunk));
            if (sameHost)
            {
                invite = invite with { Route = referrerRoute, Transport = invite.Transport ?? referrerTransport };
            }

            return new Placement(trunk, invite, trunk.CallOptions);
        }

        // No trunk that places calls: back to the referrer, along the dialog's route set.
        SipUri peer = dialog?.RemoteTarget ?? session.RemoteParty.Uri;
        SipUri requestUri = target.IsSip
            ? target
            : peer.IsSip ? SipUri.Create(peer.Scheme, NumberOf(target), peer.Host, peer.Port) : throw new ArgumentException("The Refer-To is a number and the call has no SIP route for it.");
        bool routeBack = sameHost || !target.IsSip;
        var addressingHeaders = new List<SipHeader>(headers.Count);
        foreach (KeyValuePair<string, string> header in headers)
        {
            addressingHeaders.Add(new SipHeader(header.Key, header.Value));
        }

        SipNameAddress local = session.LocalParty;
        return new Placement(
            trunk,
            new SipInviteOptions
            {
                Target = requestUri,
                From = new SipNameAddress(local.Uri, local.DisplayName),
                To = new SipNameAddress(WithoutParameters(requestUri)),
                Route = routeBack ? referrerRoute : null,
                Transport = routeBack ? referrerTransport : null,
                Decorate = addressingHeaders.Count == 0 ? null : request =>
                {
                    foreach (SipHeader header in addressingHeaders)
                    {
                        request.Headers.Add(header.Name, header.Value);
                    }
                }
            },
            trunk?.CallOptions ?? directCallOptions);
    }

    /// <summary>
    /// Reports the new call's progress to the referrer (RFC 3515 section 2.4.5): 180 when it rings, 183 for early media, then
    /// its final status. Returns whether it connected.
    /// </summary>
    private async Task<bool> ReportTransferAsync(SipReferRequest refer, SipAudioCall transferred)
    {
        using var done = new CancellationTokenSource();
        Task progress = Task.Run(async () =>
        {
            bool ringing = false;
            bool early = false;
            try
            {
                await foreach (SipCallProgress step in transferred.ReadProgressAsync(done.Token).ConfigureAwait(false))
                {
                    if (step == SipCallProgress.Ringing && !ringing)
                    {
                        ringing = true;
                        await NotifyAsync(refer, 180, "Ringing").ConfigureAwait(false);
                    }
                    else if (step == SipCallProgress.EarlyMedia && !early)
                    {
                        early = true;
                        await NotifyAsync(refer, 183, "Session Progress").ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        bool connected;
        try
        {
            await transferred.WaitForConnectedAsync().ConfigureAwait(false);
            connected = true;
        }
        catch (AudioCallException)
        {
            connected = false;
        }

        await done.CancelAsync().ConfigureAwait(false);
        await progress.ConfigureAwait(false);
        if (connected)
        {
            await NotifyAsync(refer, 200, "OK").ConfigureAwait(false);
        }
        else
        {
            (int status, string reason) = FinalStatusOf(transferred);
            await NotifyAsync(refer, status, reason).ConfigureAwait(false);
        }

        return connected;
    }

    /// <summary>The final status a failed transfer call reports: the far end's own refusal, else the status of its failure reason.</summary>
    private static (int Status, string Reason) FinalStatusOf(SipAudioCall call)
    {
        if (call.Termination is { Cause: SipSessionEndCause.RemoteReject or SipSessionEndCause.Redirected, StatusCode: >= 300 and var status, Response: var response })
        {
            return (status, response?.ReasonPhrase ?? "Failed");
        }

        return call.Failure switch
        {
            AudioCallFailure.RemoteBusy => (486, "Busy Here"),
            AudioCallFailure.NoAnswer => (480, "Temporarily Unavailable"),
            AudioCallFailure.Declined => (603, "Decline"),
            AudioCallFailure.NotFound => (404, "Not Found"),
            AudioCallFailure.AuthenticationFailed => (403, "Forbidden"),
            AudioCallFailure.NotAcceptable => (488, "Not Acceptable Here"),
            AudioCallFailure.Unreachable or AudioCallFailure.Busy => (503, "Service Unavailable"),
            null => (487, "Request Terminated"),
            _ => (500, "Server Internal Error")
        };
    }

    private static async Task NotifyAsync(SipReferRequest refer, int status, string reason)
    {
        try
        {
            await refer.NotifyAsync(status, reason).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or OperationCanceledException or SipSessionException)
        {
            // The subscription or the dialog ended (the referrer hung up or unsubscribed).
        }
    }

    private static async Task RejectReferAsync(SipReferRequest refer, int status, string? reason)
    {
        try
        {
            await refer.RejectAsync(status, reason).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private static string NumberOf(SipUri target)
    {
        if (SipPhoneNumber.TryFromUri(target, out SipPhoneNumber? number) && number.TryFormat(SipNumberFormat.AsDialed, null, out string? text))
        {
            return text;
        }

        throw new ArgumentException($"The Refer-To '{target}' is neither a SIP URI nor a telephone number.");
    }

    private static bool SameHost(SipUri a, SipUri b) =>
        string.Equals(a.Host.Trim('[', ']'), b.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase);

    private static SipUri WithoutParameters(SipUri uri)
    {
        SipUri result = uri;
        foreach (SipParameter parameter in uri.Parameters)
        {
            if (!parameter.Name.Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                result = result.WithoutParameter(parameter.Name);
            }
        }

        return result;
    }
}
