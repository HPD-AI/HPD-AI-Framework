#nullable enable

using System.Net;

namespace HPD.Media.Sip;

/// <summary>
/// Locates the servers for a SIP or SIPS URI (RFC 3263): the transport, address, and port of every
/// candidate next hop, in the order to try them.
/// </summary>
/// <remarks>
/// <para>
/// The transaction layer resolves once per request and walks the returned list on failure (RFC 3263
/// section 4.3): on a transport error, when Timer B or Timer F fires without any response, and on a 503.
/// Each attempt is a new client transaction with a new Via branch. After a failure it calls
/// <see cref="ReportFailure"/> so later resolutions try that target last for a while.
/// </para>
/// <para>
/// Implementations must be safe for concurrent use.
/// </para>
/// </remarks>
public interface ISipResolver
{
    /// <summary>
    /// Resolves <paramref name="target"/> into the ordered list of next hops to try.
    /// </summary>
    /// <param name="target">
    /// The URI to resolve: the first Route, else the Request-URI (RFC 3261 section 8.1.2). Its <c>maddr</c>
    /// parameter, when present, names the host to resolve (RFC 3263 section 4).
    /// </param>
    /// <param name="request">The transports the caller can send on, and whether it requires TLS.</param>
    /// <param name="cancellationToken">Cancels the resolution.</param>
    /// <returns>At least one target, most preferred first.</returns>
    /// <exception cref="SipResolutionException">The URI cannot be resolved to any usable target.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    ValueTask<IReadOnlyList<SipTarget>> ResolveAsync(SipUri target, SipResolveRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Records that sending to <paramref name="target"/> failed (a transport error, a timeout without any
    /// response, or a 503), so later resolutions list it after the targets that have not failed.
    /// </summary>
    /// <param name="target">The target that failed.</param>
    /// <param name="retryAfter">
    /// The Retry-After of a 503, or null. When given, the target stays demoted for at least that long
    /// (RFC 3261 section 21.5.4).
    /// </param>
    void ReportFailure(SipTarget target, TimeSpan? retryAfter);
}

/// <summary>
/// What the caller of <see cref="ISipResolver.ResolveAsync"/> can use.
/// </summary>
/// <param name="Available">
/// The transports the caller has listeners for, or null for all of them. Resolution never returns a target
/// whose transport is not in this list; narrowing it to one transport forces that transport.
/// </param>
/// <param name="Secure">
/// True when the request must travel over TLS even for a <c>sip</c> URI (RFC 3263 section 4.2: a client that
/// wishes to use TLS uses the <c>_sips</c> service). A <c>sips</c> URI always requires TLS.
/// </param>
public readonly record struct SipResolveRequest(IReadOnlyList<SipTransportProtocol>? Available, bool Secure);

/// <summary>
/// One next hop: where and how to send a request.
/// </summary>
/// <param name="Protocol">The transport to send on.</param>
/// <param name="EndPoint">The address and port to send to.</param>
/// <param name="TlsHost">
/// For <see cref="SipTransportProtocol.Tls"/>, the identity the server certificate must match: the domain of
/// the resolved URI, never a name learned from DNS (RFC 5922 section 4). Null for UDP and TCP.
/// </param>
/// <param name="Domain">
/// The host that was resolved: the URI's <c>maddr</c> or host, as written (an IPv6 address without brackets).
/// </param>
public readonly record struct SipTarget(SipTransportProtocol Protocol, IPEndPoint EndPoint, string? TlsHost, string Domain);

/// <summary>
/// Why a SIP URI could not be resolved to a target.
/// </summary>
public enum SipResolutionFailure
{
    /// <summary>The name does not exist or has no usable address records.</summary>
    NotFound = 0,

    /// <summary>
    /// The URI requires a transport the caller cannot use: a <c>transport</c> parameter naming an unsupported or
    /// unavailable transport, <c>sips</c> without TLS available, or <c>sips</c> with <c>transport=udp</c>.
    /// </summary>
    NoUsableTransport = 1,

    /// <summary>The URI is not a <c>sip</c> or <c>sips</c> URI, or has no host.</summary>
    UnsupportedUri = 2,

    /// <summary>No name server answered in time.</summary>
    Timeout = 3,

    /// <summary>Every name server that answered reported a failure (SERVFAIL, REFUSED, NOTIMP) or sent malformed data.</summary>
    ServerFailure = 4
}

/// <summary>
/// Thrown by <see cref="ISipResolver.ResolveAsync"/> when a URI resolves to no usable target.
/// </summary>
public sealed class SipResolutionException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="failure">Why resolution failed.</param>
    /// <param name="host">The host that was being resolved.</param>
    /// <param name="message">A description of the failure.</param>
    /// <param name="innerException">The underlying exception, or null.</param>
    public SipResolutionException(SipResolutionFailure failure, string host, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        Host = host;
    }

    /// <summary>Gets why resolution failed.</summary>
    public SipResolutionFailure Failure { get; }

    /// <summary>Gets the host that was being resolved.</summary>
    public string Host { get; }
}
