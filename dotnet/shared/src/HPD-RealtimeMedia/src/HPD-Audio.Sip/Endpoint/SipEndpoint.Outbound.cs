#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>Outbound calls: placement through a trunk (design section 6.2), registration trunks, digits after answer.</summary>
public sealed partial class SipEndpoint
{
    private static readonly TimeSpan DigitPause = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Places a call: validates the request against its trunk, takes a slot of the trunk's limiter (calls-per-second pacing
    /// waits up to <see cref="SipOutboundTrunk.CallsPerSecondWait"/>), binds media, admits the call to the host (so the
    /// handler runs it like any call, with <see cref="AudioCall.Direction"/> <see cref="AudioCallDirection.Outbound"/>), then
    /// sends the INVITE and returns the call. The outcome is observed with <see cref="AudioCall.WaitForConnectedAsync"/>
    /// (which faults with the mapped reason: <see cref="AudioCallFailure.RemoteBusy"/>, <see cref="AudioCallFailure.NoAnswer"/>,
    /// <see cref="AudioCallFailure.Declined"/>, <see cref="AudioCallFailure.NotFound"/>, <see cref="AudioCallFailure.Unreachable"/>,
    /// <see cref="AudioCallFailure.AuthenticationFailed"/>, <see cref="AudioCallFailure.NotAcceptable"/>) or the state feed; the
    /// exact SIP outcome is on <see cref="SipAudioCall.Termination"/>.
    /// </summary>
    /// <param name="request">Whom to call, through which trunk, and as whom.</param>
    /// <param name="cancellationToken">Cancels the wait for a calls-per-second slot; the INVITE, once sent, is not cancelled by it.</param>
    /// <returns>The call, admitted and calling.</returns>
    /// <exception cref="ArgumentException">
    /// The request is invalid: no target, a reserved header, malformed digits, a caller ID the trunk does not list, an unknown
    /// trunk, or a number target with no trunk to route it.
    /// </exception>
    /// <exception cref="AudioCallException">
    /// <see cref="AudioCallFailure.Busy"/>: the trunk is at its concurrency limit, its next calls-per-second slot is further
    /// away than its wait, no RTP ports are free, or the host is full; <see cref="AudioCallFailure.InvalidState"/>: the call id
    /// is in use; <see cref="AudioCallFailure.NotAcceptable"/>: the call requires SRTP over signaling that may not carry keys.
    /// </exception>
    /// <exception cref="InvalidOperationException">The endpoint is not started.</exception>
    /// <exception cref="ObjectDisposedException">The endpoint is disposed.</exception>
    public async ValueTask<SipAudioCall> PlaceCallAsync(SipDialRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfNotRunning();
        request.Validate();
        Placement placement = Prepare(request);
        return await PlaceAsync(placement, request.RingingTimeout ?? options.RingingTimeout, request.DigitsAfterAnswer, request.Id, transferredFrom: null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Admits and starts a prepared call: the trunk slot, media, admission, then the INVITE. The slot is released when the
    /// call ends, or at once when it is never admitted.
    /// </summary>
    private async Task<SipAudioCall> PlaceAsync(
        Placement placement,
        TimeSpan ringingTimeout,
        string? digitsAfterAnswer,
        string? id,
        SipAudioCall? transferredFrom,
        CancellationToken cancellationToken)
    {
        SipStack sipStack = Stack;
        TrunkState? trunk = placement.Trunk;
        string route = SipAudioCall.RouteName(trunk?.Trunk.Name);
        SipCallLease? lease = null;
        if (trunk is not null)
        {
            try
            {
                lease = await trunk.Limiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (AudioCallException exception) when (exception.Reason == AudioCallFailure.Busy)
            {
                callMetrics.RecordRefused(route, AudioCallRefusalReasons.TrunkLimit);
                SipEndpointLog.OutboundCallRefused(logger, name, route, AudioCallRefusalReasons.TrunkLimit);
                throw;
            }
        }

        SipAudioCall call;
        try
        {
            ThrowIfNotRunning();
            string callId = id ?? NewCallId();
            SipCallMediaBinding binding;
            try
            {
                binding = SipCallMediaBinding.Bind(placement.CallOptions);
            }
            catch (AudioCallException exception) when (exception.Reason == AudioCallFailure.Busy)
            {
                callMetrics.RecordRefused(route, AudioCallRefusalReasons.NoMediaPorts);
                SipEndpointLog.OutboundCallRefused(logger, name, route, AudioCallRefusalReasons.NoMediaPorts);
                throw;
            }

            try
            {
                call = await host.AdmitAsync(
                    callId,
                    route,
                    _ => Task.FromResult(SipAudioCall.CreateOutbound(
                        sipStack, placement.Invite, trunk?.Trunk, placement.CallOptions, binding, callId, transferredFrom, callLogger)),
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Releases the ports unless the call took them.
                await binding.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            lease?.Dispose();
            throw;
        }

        Track(call, trunk, lease);
        LogCallIdentity(call, call.Info.Request.CallId, incoming: false);
        try
        {
            // Runs the attempts (488 retry, redirects, ringing CANCEL) and maps the outcome; never faults.
            _ = call.StartOutboundAsync(ringingTimeout);
        }
        catch (AudioCallException)
        {
            // Hung up before its INVITE (the endpoint is stopping, or the handler already ended it).
        }

        if (digitsAfterAnswer is not null)
        {
            _ = Task.Run(() => SendDigitsAfterAnswerAsync(call, digitsAfterAnswer));
        }

        return call;
    }

    /// <summary>
    /// Builds where a dial request's INVITE goes (design section 4.2): through the named trunk, the only trunk that can place
    /// calls, or, for a SIP URI with no such trunk, directly to the URI's host.
    /// </summary>
    private Placement Prepare(SipDialRequest request)
    {
        TrunkState? trunk = ResolveOutboundTrunk(request.Trunk, request.To);
        if (trunk is not null)
        {
            SipOutboundAddressing addressing = SipOutboundAddressing.Create(
                trunk.Trunk, request.To, request.From, request.DisplayName, request.AssertIdentity, request.Anonymous, request.Headers);
            return new Placement(trunk, WithRegistration(trunk, SipAudioCall.CreateInviteOptions(addressing, trunk.Trunk)), trunk.CallOptions);
        }

        SipOutboundAddressing direct = DirectAddressing(request.To, request.From, request.DisplayName, request.AssertIdentity, request.Anonymous, request.Headers);
        return new Placement(null, DirectInvite(direct), directCallOptions);
    }

    /// <summary>Finds the trunk of an outbound call: named, the only one that can place calls, or none for a SIP URI target.</summary>
    private TrunkState? ResolveOutboundTrunk(string? name, string to)
    {
        if (name is not null)
        {
            if (!matcher.TryGetOutboundTrunk(name, out SipTrunk? named))
            {
                throw new ArgumentException($"No trunk named '{name}' can place calls (it needs an Outbound or Registration part).", "request.Trunk");
            }

            return trunkLookup[named];
        }

        if (matcher.TryGetOutboundTrunk(null, out SipTrunk? only))
        {
            return trunkLookup[only];
        }

        if (IsSipUri(to))
        {
            return null;
        }

        throw new ArgumentException(
            "A number target needs a trunk: name one with Trunk (the endpoint has no trunk that can place calls, or several), or dial a SIP URI.",
            "request.To");
    }

    /// <summary>
    /// The addressing of a call without a trunk: the SIP URI as the Request-URI, a From at this side's host (with the caller
    /// ID as its user, or no user), and the request's privacy, assertion, and headers.
    /// </summary>
    private SipOutboundAddressing DirectAddressing(
        string to,
        string? from,
        string? displayName,
        bool assertIdentity,
        bool anonymous,
        IReadOnlyDictionary<string, string>? headers)
    {
        if (!SipUri.TryParse(to.Trim(), out SipUri? target) || !target.IsSip || SipTrunkValidation.IsUnspecified(target))
        {
            throw new ArgumentException($"'{to}' is not a valid sip or sips URI.", "request.To");
        }

        if (assertIdentity && from is null)
        {
            throw new ArgumentException("AssertIdentity on a call without a trunk needs the caller ID (From).", "request.From");
        }

        string host = target.HostKind == SipHostKind.IPv6 ? "[" + target.Host.Trim('[', ']') + "]" : target.Host;
        string targetHost = target.Port is { } port ? FormatHostPort(host, port) : host;
        string fromHost = LocalHost() ?? target.Host;
        var direct = new SipTrunk
        {
            Name = "direct",
            Outbound = new SipOutboundTrunk { Address = targetHost, FromHost = fromHost.Trim('[', ']'), NumberFormat = PhoneNumberFormat.AsDialed }
        };

        SipOutboundAddressing addressing;
        try
        {
            addressing = SipOutboundAddressing.Create(direct, to, from ?? "anonymous", displayName, assertIdentity, anonymous, headers);
        }
        catch (ArgumentException exception) when (exception.ParamName is "to" or "from" or "headers" or "displayName")
        {
            throw new ArgumentException(exception.Message, "request." + char.ToUpperInvariant(exception.ParamName[0]) + exception.ParamName[1..], exception);
        }

        if (from is null && !anonymous)
        {
            // No caller ID: a From with this side's host and no user (RFC 3261 section 20.20 allows it).
            addressing = addressing with { From = new SipNameAddress(SipUri.Create(target.Scheme, null, fromHost), displayName) };
        }

        return addressing;
    }

    private static SipInviteOptions DirectInvite(SipOutboundAddressing addressing) => new()
    {
        Target = addressing.RequestUri,
        From = addressing.From,
        To = addressing.To,
        Decorate = addressing.Headers.Count == 0 ? null : addressing.ApplyHeaders
    };

    /// <summary>
    /// A registration trunk without an outbound part places calls through its registrar (design section 4.3): the
    /// registration's Service-Route and outbound proxy are preloaded and its flow is reused.
    /// </summary>
    private static SipInviteOptions WithRegistration(TrunkState trunk, SipInviteOptions invite)
    {
        if (trunk.Trunk.Outbound is not null || trunk.Registration is not { } registration)
        {
            return invite;
        }

        SipSendOptions send = registration.CreateSendOptions();
        return invite with
        {
            Route = send.Route is { Count: > 0 } route ? route : invite.Route,
            ConnectionId = send.ConnectionId ?? invite.ConnectionId
        };
    }

    /// <summary>The host this side advertises: the first listener's public host, else its bound address unless that is a wildcard.</summary>
    private string? LocalHost()
    {
        SipStack sipStack = Stack;
        foreach (SipListenerOptions listener in options.Listeners)
        {
            if (listener.PublicHost is { Length: > 0 } publicHost)
            {
                return publicHost;
            }
        }

        foreach (SipListener listener in sipStack.Listeners)
        {
            IPAddress address = listener.BoundEndPoint.Address;
            if (!SipCallMediaBinding.IsWildcard(address))
            {
                return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + address + "]" : address.ToString();
            }
        }

        return null;
    }

    /// <summary>Sends <see cref="SipDialRequest.DigitsAfterAnswer"/> once the call connects; <c>w</c> pauses 0.5 s.</summary>
    private async Task SendDigitsAfterAnswerAsync(SipAudioCall call, string digits)
    {
        try
        {
            await call.WaitForConnectedAsync().ConfigureAwait(false);
            int start = 0;
            for (int i = 0; i <= digits.Length; i++)
            {
                if (i < digits.Length && digits[i] is not ('w' or 'W'))
                {
                    continue;
                }

                if (i > start)
                {
                    await call.SendDtmfAsync(digits[start..i]).ConfigureAwait(false);
                }

                if (i < digits.Length)
                {
                    await Task.Delay(DigitPause, time).ConfigureAwait(false);
                }

                start = i + 1;
            }
        }
        catch (Exception exception) when (exception is AudioCallException or ObjectDisposedException or OperationCanceledException)
        {
            // The call failed or ended before every digit was sent.
        }
        catch (Exception exception)
        {
            SipEndpointLog.DigitsAfterAnswerFailed(logger, exception, name, call.Id);
        }
    }

    private void ThrowIfNotRunning()
    {
        int current = Volatile.Read(ref state);
        ObjectDisposedException.ThrowIf(current == StateStopping, this);
        if (current != StateStarted)
        {
            throw new InvalidOperationException("The endpoint is not started.");
        }
    }

    private static bool IsSipUri(string text)
    {
        string trimmed = text.Trim();
        return trimmed.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("sips:", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatHostPort(string host, int port) => host + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Where a call goes: its trunk (null without one), its INVITE options, and its call options.</summary>
    private readonly record struct Placement(TrunkState? Trunk, SipInviteOptions Invite, SipAudioCallOptions CallOptions);
}
