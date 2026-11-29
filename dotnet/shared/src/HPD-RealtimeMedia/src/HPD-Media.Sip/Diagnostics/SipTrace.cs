#nullable enable

using System.Net;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>Whether a traced message was received or sent.</summary>
public enum SipTraceDirection
{
    /// <summary>The message arrived from the network.</summary>
    Received = 0,

    /// <summary>The message was handed to a socket or connection.</summary>
    Sent = 1
}

/// <summary>
/// One message seen by the stack's transports: direction, transport, endpoints, connection,
/// time, and the message bytes with the configured <see cref="SipRedaction"/> applied. Messages that could not be parsed
/// or framed are traced with the error.
/// </summary>
/// <remarks>
/// Entries are produced only when <see cref="SipStackOptions.Trace"/> is set, so tracing costs nothing otherwise. The
/// handler runs on the receive loop or the sending thread and must return quickly; it must not throw (exceptions are
/// caught and reported through <see cref="System.Diagnostics.Trace"/>).
/// </remarks>
public sealed class SipTraceEntry
{
    internal SipTraceEntry(
        SipTraceDirection direction,
        SipTransportProtocol protocol,
        IPEndPoint? localEndPoint,
        IPEndPoint remoteEndPoint,
        string? connectionId,
        DateTimeOffset timestamp,
        ReadOnlyMemory<byte> message,
        string? error)
    {
        Direction = direction;
        Protocol = protocol;
        LocalEndPoint = localEndPoint;
        RemoteEndPoint = remoteEndPoint;
        ConnectionId = connectionId;
        Timestamp = timestamp;
        Message = message;
        Error = error;
    }

    /// <summary>Gets whether the message was received or sent.</summary>
    public SipTraceDirection Direction { get; }

    /// <summary>Gets the transport.</summary>
    public SipTransportProtocol Protocol { get; }

    /// <summary>Gets the local endpoint (listener or connection), or null when the transport did not report one.</summary>
    public IPEndPoint? LocalEndPoint { get; }

    /// <summary>Gets the remote endpoint: the source of a received message, the destination of a sent one.</summary>
    public IPEndPoint RemoteEndPoint { get; }

    /// <summary>Gets the stream connection identifier for TCP and TLS, or null for UDP.</summary>
    public string? ConnectionId { get; }

    /// <summary>Gets when the stack saw the message, from the stack's <see cref="TimeProvider"/>.</summary>
    public DateTimeOffset Timestamp { get; }

    /// <summary>Gets the message bytes after redaction; the memory belongs to the entry and stays valid.</summary>
    public ReadOnlyMemory<byte> Message { get; }

    /// <summary>
    /// Gets why the message could not be parsed or framed (the parse error kind and detail, or the framing error), or
    /// null for a well-formed message.
    /// </summary>
    public string? Error { get; }

    /// <summary>Gets the message as UTF-8 text.</summary>
    public string Text => Encoding.UTF8.GetString(Message.Span);

    /// <inheritdoc />
    public override string ToString()
    {
        string arrow = Direction == SipTraceDirection.Received ? "<-" : "->";
        string header = $"{Timestamp:O} {Protocol} {arrow} {RemoteEndPoint}" + (ConnectionId is null ? "" : $" [{ConnectionId}]") +
                        (Error is null ? "" : $" ({Error})");
        return header + Environment.NewLine + Text;
    }
}

/// <summary>
/// Produces trace entries for the stack's transport decorator: redacts, timestamps, and calls the handler, isolating it.
/// </summary>
internal sealed class SipTracer
{
    private readonly Action<SipTraceEntry> handler;
    private readonly SipRedaction redaction;
    private readonly TimeProvider time;
    private int failures;

    public SipTracer(Action<SipTraceEntry> handler, SipRedaction redaction, TimeProvider time)
    {
        this.handler = handler;
        this.redaction = redaction;
        this.time = time;
    }

    /// <summary>Traces a message; <paramref name="message"/> is copied (or redacted into a new array) before the call returns.</summary>
    public void Trace(
        SipTraceDirection direction,
        SipTransportProtocol protocol,
        IPEndPoint? local,
        IPEndPoint remote,
        string? connectionId,
        ReadOnlySpan<byte> message,
        string? error)
    {
        byte[] copy = message.ToArray();
        ReadOnlyMemory<byte> shown = redaction.Apply(copy);
        var entry = new SipTraceEntry(direction, protocol, local, remote, connectionId, time.GetUtcNow(), shown, error);
        try
        {
            handler(entry);
        }
        catch (Exception exception)
        {
            // One warning per handler fault burst: a broken tracer must not flood the operator log.
            if (Interlocked.Increment(ref failures) == 1)
            {
                System.Diagnostics.Trace.TraceWarning($"SIP trace handler failed: {exception.Message}");
            }
        }
    }

    /// <summary>Describes a parse failure of a received datagram or framed message for the trace entry.</summary>
    public static string? DescribeParseFailure(ReadOnlySpan<byte> message, bool reliable, SipParserLimits limits)
    {
        SipParseResult result = SipMessageParser.Parse(message.ToArray(), reliable ? SipParseMode.Stream : SipParseMode.Datagram, limits);
        return result.Status == SipParseStatus.Success || result.Error is not { } error ? null : $"{error.Kind}: {error.Detail}";
    }
}
