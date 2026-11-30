#nullable enable

using System.Diagnostics.Metrics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sctp;

/// <summary>
/// Configures an <see cref="SctpAssociation"/>. Defaults follow RFC 9260 section 16 and RFC 8831; every value is checked
/// when the association is created.
/// </summary>
public sealed record SctpAssociationOptions
{
    /// <summary>Gets this side's SCTP port (RFC 8841 <c>a=sctp-port</c>). 5000 by default.</summary>
    public ushort LocalPort { get; init; } = 5000;

    /// <summary>Gets the peer's SCTP port. 5000 by default.</summary>
    public ushort RemotePort { get; init; } = 5000;

    /// <summary>
    /// Gets the receive buffer, which is the receiver window this side advertises (RFC 9260 <c>a_rwnd</c>): bytes of
    /// fragments, out-of-order messages, and delivered messages the application has not read. 1 MiB by default.
    /// </summary>
    public int ReceiveBufferSize { get; init; } = 1024 * 1024;

    /// <summary>
    /// Gets the largest message this side accepts (RFC 8841 <c>a=max-message-size</c>); larger messages are dropped and
    /// counted. 256 KiB by default.
    /// </summary>
    public long MaxMessageSize { get; init; } = 262144;

    /// <summary>
    /// Gets the largest message the peer accepts, from its <c>a=max-message-size</c>; 0 means no limit. 64 KiB by default,
    /// the RFC 8841 value when the peer states none. <see cref="SctpAssociation.SetRemoteMaxMessageSize"/> changes it.
    /// </summary>
    public long RemoteMaxMessageSize { get; init; } = 65536;

    /// <summary>
    /// Gets the largest SCTP packet sent; the transport's own limit (<see cref="HPD.Media.Transport.ISecureApplicationDataTransport.MaximumPayloadSize"/>)
    /// lowers it. 1200 bytes by default, the safe path MTU RFC 8261 recommends.
    /// </summary>
    public int MaxPacketSize { get; init; } = 1200;

    /// <summary>Gets the initial retransmission timeout (RFC 9260 RTO.Initial). One second by default.</summary>
    public TimeSpan RtoInitial { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the lowest retransmission timeout (RFC 9260 RTO.Min); longer than <see cref="DelayedAckTime"/>. One second by default.</summary>
    public TimeSpan RtoMin { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the highest retransmission timeout (RFC 9260 RTO.Max). 60 seconds by default.</summary>
    public TimeSpan RtoMax { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets how many consecutive retransmission timeouts end the association (RFC 9260 Association.Max.Retrans). There
    /// are no heartbeats: ICE consent watches the path, and data retransmissions watch the peer. 10 by default.
    /// </summary>
    public int MaxRetransmissions { get; init; } = 10;

    /// <summary>Gets how often INIT and COOKIE ECHO are retransmitted before setup fails (RFC 9260 Max.Init.Retransmits). 8 by default.</summary>
    public int MaxInitRetransmissions { get; init; } = 8;

    /// <summary>Gets how long a state cookie stays valid (RFC 9260 Valid.Cookie.Life). 60 seconds by default.</summary>
    public TimeSpan CookieLifetime { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets the delayed acknowledgement time (RFC 9260 section 6.2; at most 500 ms). 200 ms by default.</summary>
    public TimeSpan DelayedAckTime { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Gets the clock behind every timer. <see cref="TimeProvider.System"/> by default.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets the logger factory (category <c>HPD.Media.Sctp.SctpAssociation</c>, events 5600-5699), or null for none.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Gets the meter factory for <c>hpd.sctp.retransmissions</c> and <c>hpd.sctp.data.dropped</c>, or null for the process-wide meter.</summary>
    public IMeterFactory? MeterFactory { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        ArgumentOutOfRangeException.ThrowIfZero(LocalPort, "options.LocalPort");
        ArgumentOutOfRangeException.ThrowIfZero(RemotePort, "options.RemotePort");
        ArgumentOutOfRangeException.ThrowIfLessThan(ReceiveBufferSize, 1500, "options.ReceiveBufferSize");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxMessageSize, 1, "options.MaxMessageSize");
        ArgumentOutOfRangeException.ThrowIfNegative(RemoteMaxMessageSize, "options.RemoteMaxMessageSize");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPacketSize, 256, "options.MaxPacketSize");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxPacketSize, 65535, "options.MaxPacketSize");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RtoMin, TimeSpan.Zero, "options.RtoMin");
        ArgumentOutOfRangeException.ThrowIfLessThan(RtoInitial, RtoMin, "options.RtoInitial");
        ArgumentOutOfRangeException.ThrowIfLessThan(RtoMax, RtoInitial, "options.RtoMax");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRetransmissions, 1, "options.MaxRetransmissions");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxInitRetransmissions, 1, "options.MaxInitRetransmissions");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(CookieLifetime, TimeSpan.Zero, "options.CookieLifetime");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(DelayedAckTime, TimeSpan.Zero, "options.DelayedAckTime");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(DelayedAckTime, TimeSpan.FromMilliseconds(500), "options.DelayedAckTime");
        if (RtoMin <= DelayedAckTime)
        {
            // A retransmission timeout at or below the peer's delayed acknowledgement retransmits data that arrived.
            throw new ArgumentOutOfRangeException("options.RtoMin", RtoMin, "RtoMin must be longer than DelayedAckTime.");
        }
    }
}

/// <summary>The state of an <see cref="SctpAssociation"/> (RFC 9260 section 4).</summary>
public enum SctpAssociationState
{
    /// <summary>Created; not started.</summary>
    New = 0,

    /// <summary>INIT sent; waiting for INIT ACK.</summary>
    CookieWait = 1,

    /// <summary>COOKIE ECHO sent; waiting for COOKIE ACK.</summary>
    CookieEchoed = 2,

    /// <summary>Established: data flows both ways.</summary>
    Established = 3,

    /// <summary>A shutdown was asked for; queued data is still sent.</summary>
    ShutdownPending = 4,

    /// <summary>SHUTDOWN sent.</summary>
    ShutdownSent = 5,

    /// <summary>The peer sent SHUTDOWN; this side finishes its data and acknowledges.</summary>
    ShutdownReceived = 6,

    /// <summary>SHUTDOWN ACK sent.</summary>
    ShutdownAckSent = 7,

    /// <summary>Ended: shut down, aborted by either side, failed to set up, or its secure transport closed (<see cref="SctpAssociation.CloseReason"/>).</summary>
    Closed = 8
}

/// <summary>
/// Describes a negotiated data channel (RFC 8831 section 6.5, W3C <c>negotiated: true</c>): both sides open the same
/// stream id with the same options out of band.
/// </summary>
public sealed record DataChannelOptions
{
    /// <summary>Gets the SCTP stream id, 0-65534.</summary>
    public required ushort Id { get; init; }

    /// <summary>Gets the label, for the application only (nothing is sent for it).</summary>
    public required string Label { get; init; }

    /// <summary>Gets a value indicating whether messages this side sends are delivered in order. True by default.</summary>
    public bool Ordered { get; init; } = true;

    /// <summary>
    /// Gets how often a message is retransmitted before it is abandoned (RFC 7496 limited retransmissions), or null for no
    /// limit. 0 sends each message once. Cannot be combined with <see cref="MaxPacketLifeTime"/>.
    /// </summary>
    public int? MaxRetransmits { get; init; }

    /// <summary>
    /// Gets how long a message may take to be delivered before it is abandoned (RFC 3758 timed reliability), or null for
    /// no limit. Cannot be combined with <see cref="MaxRetransmits"/>.
    /// </summary>
    public TimeSpan? MaxPacketLifeTime { get; init; }

    /// <summary>
    /// Gets the send buffer limit in bytes queued and not yet transmitted. A reliable channel's sends wait while
    /// <see cref="DataChannel.BufferedAmount"/> is above it; a lossy one (a retransmit or lifetime limit) drops its oldest
    /// unsent message instead. 1 MiB by default.
    /// </summary>
    public long BufferedAmountHighWater { get; init; } = 1024 * 1024;

    /// <summary>
    /// Gets how many received messages wait for the reader. A reliable channel at the limit closes the receive window, so
    /// the peer stops sending; a lossy one drops its oldest unread message and counts it. 256 by default.
    /// </summary>
    public int ReceiveCapacity { get; init; } = 256;

    /// <summary>Gets a value indicating whether the channel abandons messages (a retransmit or lifetime limit is set).</summary>
    public bool IsLossy => MaxRetransmits is not null || MaxPacketLifeTime is not null;

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Label, "options.Label");
        ArgumentOutOfRangeException.ThrowIfEqual(Id, ushort.MaxValue, "options.Id");
        if (MaxRetransmits is not null && MaxPacketLifeTime is not null)
        {
            throw new ArgumentException("A data channel has either a retransmit limit or a lifetime, not both.", "options");
        }

        if (MaxRetransmits is { } retransmits)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(retransmits, "options.MaxRetransmits");
        }

        if (MaxPacketLifeTime is { } lifetime)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(lifetime, TimeSpan.Zero, "options.MaxPacketLifeTime");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(BufferedAmountHighWater, 1, "options.BufferedAmountHighWater");
        ArgumentOutOfRangeException.ThrowIfLessThan(ReceiveCapacity, 1, "options.ReceiveCapacity");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ReceiveCapacity, 65536, "options.ReceiveCapacity");
    }
}

/// <summary>How a data channel message is to be read (RFC 8831 section 6.6 PPIDs).</summary>
public enum DataChannelMessageKind
{
    /// <summary>UTF-8 text (PPID 51, or 56 when empty).</summary>
    Text = 0,

    /// <summary>Binary data (PPID 53, or 57 when empty).</summary>
    Binary = 1
}

/// <summary>One message received on a <see cref="DataChannel"/>.</summary>
public readonly struct DataChannelMessage
{
    /// <summary>Initializes a new instance of the <see cref="DataChannelMessage"/> struct.</summary>
    public DataChannelMessage(DataChannelMessageKind kind, ReadOnlyMemory<byte> data)
    {
        Kind = kind;
        Data = data;
    }

    /// <summary>Gets whether the message is text or binary.</summary>
    public DataChannelMessageKind Kind { get; }

    /// <summary>Gets the message bytes; empty for an empty message. The message owns them.</summary>
    public ReadOnlyMemory<byte> Data { get; }

    /// <summary>Decodes the bytes as UTF-8 (for <see cref="DataChannelMessageKind.Text"/>; any kind decodes).</summary>
    public string GetText() => Encoding.UTF8.GetString(Data.Span);
}

/// <summary>The state of a <see cref="DataChannel"/> (W3C <c>RTCDataChannelState</c>).</summary>
public enum DataChannelState
{
    /// <summary>Waiting for the association; sends are queued.</summary>
    Connecting = 0,

    /// <summary>Open.</summary>
    Open = 1,

    /// <summary>Closing: queued messages are sent, then the stream is reset (RFC 8831 section 6.7).</summary>
    Closing = 2,

    /// <summary>Closed: both directions of the stream were reset, or the association ended.</summary>
    Closed = 3
}

/// <summary>The association ended, or could not be set up; <see cref="Exception.Message"/> says why.</summary>
public sealed class SctpAssociationException : IOException
{
    /// <summary>Initializes a new instance of the <see cref="SctpAssociationException"/> class.</summary>
    public SctpAssociationException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="SctpAssociationException"/> class.</summary>
    public SctpAssociationException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="SctpAssociationException"/> class.</summary>
    public SctpAssociationException()
        : base("The SCTP association ended.")
    {
    }
}
