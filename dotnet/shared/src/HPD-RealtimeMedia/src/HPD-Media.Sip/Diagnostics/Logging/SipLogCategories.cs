#nullable enable

namespace HPD.Media.Sip;

/// <summary>
/// The logger categories of the SIP stack. Each category names the type whose work it reports, so an application filters
/// the stack's log by type (for example <c>"HPD.Media.Sip.SipRegistration": "Debug"</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>Event ids.</b> HPD.Media.Sip owns the event id range 2000-2999; no other package uses it. Each area takes a block:
/// </para>
/// <list type="table">
/// <listheader><term>Ids</term><description>Area (class with the <c>[LoggerMessage]</c> methods)</description></listheader>
/// <item><term>2000-2099</term><description>The stack and its rate limiter (<see cref="SipStackLog"/>).</description></item>
/// <item><term>2100-2149</term><description>Registrations (<see cref="SipRegistrationLog"/>).</description></item>
/// <item><term>2150-2199</term><description>OPTIONS pingers (<see cref="SipOptionsPingerLog"/>).</description></item>
/// <item><term>2200-2299</term><description>Transports (<see cref="SipTransportLog"/>).</description></item>
/// <item><term>2300-2399</term><description>Transactions (<see cref="SipTransactionLog"/>).</description></item>
/// <item><term>2400-2499</term><description>Dialogs and serial executors (<see cref="SipDialogLog"/>).</description></item>
/// <item><term>2500-2599</term><description>INVITE sessions (<see cref="SipSessionLog"/>).</description></item>
/// <item><term>2600-2649</term><description>Reliable provisional responses, RFC 3262 (<see cref="SipReliableProvisionalsLog"/>).</description></item>
/// <item><term>2650-2699</term><description>Session timers, RFC 4028 (<see cref="SipSessionTimerLog"/>).</description></item>
/// <item><term>2700-2749</term><description>REFER, RFC 3515 (<see cref="SipReferLog"/>).</description></item>
/// <item><term>2900-2999</term><description>The message trace (<see cref="SipTraceLog"/>).</description></item>
/// </list>
/// <para>
/// <b>Levels.</b> Warning and Error report faults and protocol problems an operator acts on; Debug reports decisions and
/// retries; Trace carries every SIP message, redacted. No event is written per media packet.
/// </para>
/// <para>
/// <b>Personal data and secrets.</b> Events at Information and above carry no URIs or phone numbers: they name a host, an
/// endpoint, a Call-ID, a method, or a status code. Full URIs appear only at Debug and Trace. Passwords, digest responses,
/// nonces, credential header values, and SDES keys are never written: messages traced at Trace level always pass through
/// <see cref="SipRedaction.Default"/>.
/// </para>
/// </remarks>
internal static class SipLogCategories
{
    /// <summary>The stack: request dispatch, handlers, stray responses.</summary>
    public const string Stack = "HPD.Media.Sip.SipStack";

    /// <summary>The per-source rate limiter.</summary>
    public const string Limiter = "HPD.Media.Sip.SipLimiter";

    /// <summary>Registrations.</summary>
    public const string Registration = "HPD.Media.Sip.SipRegistration";

    /// <summary>OPTIONS pingers.</summary>
    public const string OptionsPinger = "HPD.Media.Sip.SipOptionsPinger";

    /// <summary>The UDP listeners.</summary>
    public const string UdpTransport = "HPD.Media.Sip.SipUdpTransport";

    /// <summary>The TLS listeners and connectors.</summary>
    public const string TlsTransport = "HPD.Media.Sip.SipTlsTransport";

    /// <summary>The transaction layer and its client and server transactions.</summary>
    public const string Transactions = "HPD.Media.Sip.SipTransactionLayer";

    /// <summary>The dialog layer and its dialog sets.</summary>
    public const string DialogLayer = "HPD.Media.Sip.SipDialogLayer";

    /// <summary>Dialogs.</summary>
    public const string Dialog = "HPD.Media.Sip.SipDialog";

    /// <summary>The serial executors of dialog sets.</summary>
    public const string SerialExecutor = "HPD.Media.Sip.SipSerialExecutor";

    /// <summary>INVITE sessions.</summary>
    public const string InviteSession = "HPD.Media.Sip.SipInviteSession";

    /// <summary>Reliable provisional responses (RFC 3262).</summary>
    public const string ReliableProvisionals = "HPD.Media.Sip.SipReliableProvisionals";

    /// <summary>Session timers (RFC 4028).</summary>
    public const string SessionTimer = "HPD.Media.Sip.SipSessionTimer";

    /// <summary>REFER (RFC 3515).</summary>
    public const string Refer = "HPD.Media.Sip.SipRefer";

    /// <summary>The message trace: every SIP message sent and received, redacted, at Trace level.</summary>
    public const string Trace = "HPD.Media.Sip.SipTrace";
}
