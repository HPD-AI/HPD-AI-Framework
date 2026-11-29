#nullable enable

using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>Configures a <see cref="SipEndpoint"/>: where it listens, its trunks, its calls, and its policies. Validated when the endpoint is created.</summary>
public sealed record SipEndpointOptions
{
    /// <summary>The longest <see cref="DecisionTimeout"/>: a provider gives up on an INVITE after 64·T1 (32 s) without a final response.</summary>
    public static readonly TimeSpan MaxDecisionTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Gets the addresses and transports the endpoint listens on (UDP, TCP, TLS); at least one.</summary>
    public required IReadOnlyList<SipListenerOptions> Listeners { get; init; }

    /// <summary>
    /// Gets the trunks: the providers and PBXs that send calls to the endpoint and through which it places calls. Validated
    /// together (<see cref="SipTrunkMatcher"/>): names unique, no two trunks matching the same call with equal specificity.
    /// </summary>
    public IReadOnlyList<SipTrunk> Trunks { get; init; } = [];

    /// <summary>Gets the call options of calls without a trunk, and of trunks without their own <see cref="SipTrunk.Media"/>.</summary>
    public SipAudioCallOptions Calls { get; init; } = new();

    /// <summary>
    /// Gets the decision hook of incoming calls, run after the trunk match, authentication, caller filter, capacity, and offer
    /// checks and before admission, with the trunk, numbers, identity, and INVITE in hand; or null to answer every call
    /// (<see cref="SipCallDecision.Answer"/>). It has <see cref="DecisionTimeout"/> to decide: after that, or when it throws,
    /// the INVITE is answered 500 and the call is not admitted. Its token fires at the deadline, when the caller cancels, or
    /// when the endpoint stops.
    /// </summary>
    public Func<SipIncomingCall, CancellationToken, ValueTask<SipCallDecision>>? IncomingCall { get; init; }

    /// <summary>
    /// Gets the hook that decides whether to accept a transfer the peer asks for (an incoming REFER): true accepts it
    /// (202, a new outbound call to the target, NOTIFY progress), false refuses it with 603 Decline; or null to refuse every
    /// transfer. It has <see cref="DecisionTimeout"/> to decide: after that, or when it throws, the REFER is answered 500.
    /// </summary>
    public Func<SipTransferRequest, CancellationToken, ValueTask<bool>>? TransferRequested { get; init; }

    /// <summary>
    /// Gets whether calls that match no trunk are accepted anyway, with the endpoint's <see cref="Calls"/> options and no
    /// trunk (direct SIP from any source: softphones, labs). Off by default: unmatched calls get 403 (unknown source) or 404
    /// (number not accepted).
    /// </summary>
    public bool AcceptCallsWithoutTrunk { get; init; }

    /// <summary>
    /// Gets how long an incoming call may ring after a <see cref="SipCallDecision.Ring"/> decision before it is refused with
    /// 480, and how long an outbound call waits for the answer before it is cancelled (<see cref="SipDialRequest.RingingTimeout"/>
    /// overrides it per call). The default is 60 s.
    /// </summary>
    public TimeSpan RingingTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets the longest call, after which it is hung up with BYE <c>Reason: Q.850;cause=16;text="max duration"</c>, or null to
    /// use <see cref="SipAudioCallOptions.MaxCallDuration"/> of the call options. A trunk's <see cref="SipTrunk.Media"/> with its
    /// own <see cref="SipAudioCallOptions.MaxCallDuration"/> overrides it.
    /// </summary>
    public TimeSpan? MaxCallDuration { get; init; }

    /// <summary>
    /// Gets how long <see cref="IncomingCall"/> and <see cref="TransferRequested"/> may take to decide. The default is 10 s;
    /// at most <see cref="MaxDecisionTimeout"/>.
    /// </summary>
    public TimeSpan DecisionTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets the realm of digest challenges of trunks whose <see cref="SipInboundTrunk.Realm"/> and credentials realm do not
    /// name one. The default is <c>hpd</c>.
    /// </summary>
    public string DigestRealm { get; init; } = "hpd";

    /// <summary>
    /// Gets the key that signs digest nonces (at least 32 random bytes), or null for a random key per endpoint. Endpoints that
    /// share the key verify each other's nonces, so a provider may be challenged by one server of a farm and answer another.
    /// </summary>
    public ReadOnlyMemory<byte>? DigestKey { get; init; }

    /// <summary>
    /// Gets the per-source limits on digest challenges and failed credentials, so the endpoint can be neither brute-forced nor
    /// used to reflect challenges (<see cref="SipAuthenticationLimits"/>): by default a source is limited after 32
    /// unauthenticated or failed INVITEs within 30 s, and at most 16384 sources are tracked.
    /// </summary>
    public SipAuthenticationLimits AuthenticationLimits { get; init; } = new();

    /// <summary>
    /// Gets advanced stack settings (timers, limits, TLS client, resolver, trace and redaction, telemetry), or null for the
    /// defaults. Its <see cref="SipStackOptions.Listeners"/> are replaced by <see cref="Listeners"/>, and the stack's INVITE
    /// handler belongs to the endpoint. Unless set otherwise, the provisional refresh interval is 150 s (RFC 3261 section
    /// 13.3.1.1: a ringing call refreshes its 180 so proxies keep their Timer C).
    /// </summary>
    public SipStackOptions? Stack { get; init; }

    /// <summary>Checks the options and throws on the first problem.</summary>
    /// <exception cref="ArgumentException">A value is missing, malformed, or out of range.</exception>
    internal void Validate()
    {
        if (Listeners is null || Listeners.Count == 0)
        {
            throw new ArgumentException("The endpoint needs at least one listener.", "options.Listeners");
        }

        for (int i = 0; i < Listeners.Count; i++)
        {
            if (Listeners[i] is null)
            {
                throw new ArgumentException($"Listener {i} is null.", "options.Listeners");
            }
        }

        if (Trunks is null)
        {
            throw new ArgumentException("Trunks must not be null; use an empty list.", "options.Trunks");
        }

        if (Calls is null)
        {
            throw new ArgumentException("Calls must not be null.", "options.Calls");
        }

        SipAudioCall.ValidateOptions(Calls);
        if (RingingTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException("options.RingingTimeout", RingingTimeout, "The ringing timeout must be positive.");
        }

        if (MaxCallDuration is { } duration && duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException("options.MaxCallDuration", duration, "The longest call must be positive.");
        }

        if (DecisionTimeout <= TimeSpan.Zero || DecisionTimeout > MaxDecisionTimeout)
        {
            throw new ArgumentOutOfRangeException("options.DecisionTimeout", DecisionTimeout, "The decision timeout must be positive and at most 30 s.");
        }

        if (string.IsNullOrEmpty(DigestRealm) || DigestRealm.AsSpan().ContainsAny("\"\\\r\n\0"))
        {
            throw new ArgumentException("DigestRealm must be non-empty text without quotes, backslashes, or line breaks.", "options.DigestRealm");
        }

        if (AuthenticationLimits is null)
        {
            throw new ArgumentException("AuthenticationLimits must not be null.", "options.AuthenticationLimits");
        }

        AuthenticationLimits.Validate();
        if (DigestKey is { Length: < 32 })
        {
            throw new ArgumentException("DigestKey must hold at least 32 random bytes.", "options.DigestKey");
        }
    }
}
