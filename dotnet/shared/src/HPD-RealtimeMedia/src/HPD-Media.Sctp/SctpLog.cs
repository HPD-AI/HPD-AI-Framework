#nullable enable

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace HPD.Media.Sctp;

/// <summary>
/// Log events of <see cref="SctpAssociation"/> (category <c>HPD.Media.Sctp.SctpAssociation</c>), ids 5600-5699. Nothing is
/// logged per packet: retransmissions, drops and malformed packets are summed and written at most once per five seconds.
/// Message payloads are never written.
/// </summary>
internal static partial class SctpLog
{
    public const string Category = "HPD.Media.Sctp.SctpAssociation";

    [LoggerMessage(EventId = 5600, EventName = "SctpAssociationEstablished", Level = LogLevel.Debug,
        Message = "SCTP association established (initiate collision: {Collision}; peer forward TSN: {ForwardTsn}, stream reset: {Reconfig}; packet size {PacketSize}).")]
    public static partial void Established(ILogger logger, bool collision, bool forwardTsn, bool reconfig, int packetSize);

    [LoggerMessage(EventId = 5601, EventName = "SctpAssociationShutDown", Level = LogLevel.Debug,
        Message = "SCTP association shut down gracefully.")]
    public static partial void ShutDown(ILogger logger);

    [LoggerMessage(EventId = 5602, EventName = "SctpAssociationAbortedByPeer", Level = LogLevel.Warning,
        Message = "SCTP association aborted by the peer: {Cause}.")]
    public static partial void AbortedByPeer(ILogger logger, string cause);

    [LoggerMessage(EventId = 5603, EventName = "SctpAssociationAborted", Level = LogLevel.Information,
        Message = "SCTP association aborted by this side: {Reason}.")]
    public static partial void Aborted(ILogger logger, string reason);

    [LoggerMessage(EventId = 5604, EventName = "SctpAssociationSetupFailed", Level = LogLevel.Warning,
        Message = "SCTP association could not be set up: {Reason}.")]
    public static partial void SetupFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 5605, EventName = "SctpAssociationRestarted", Level = LogLevel.Warning,
        Message = "SCTP association restarted by the peer; data in flight is dropped and stream sequence numbers start over.")]
    public static partial void Restarted(ILogger logger);

    [LoggerMessage(EventId = 5606, EventName = "SctpTransportClosed", Level = LogLevel.Information,
        Message = "SCTP association ended because its secure transport closed ({Kind}: {Reason}).")]
    public static partial void TransportClosed(ILogger logger, string kind, string reason);

    [LoggerMessage(EventId = 5607, EventName = "SctpStaleCookie", Level = LogLevel.Debug,
        Message = "SCTP: the peer reported a stale cookie ({StalenessMicroseconds} us); setup restarts with a cookie preservative.")]
    public static partial void StaleCookie(ILogger logger, uint stalenessMicroseconds);

    [LoggerMessage(EventId = 5608, EventName = "SctpPeerError", Level = LogLevel.Debug,
        Message = "SCTP: the peer reported an error: {Cause}.")]
    public static partial void PeerError(ILogger logger, string cause);

    [LoggerMessage(EventId = 5610, EventName = "SctpRetransmissions", Level = LogLevel.Debug,
        Message = "SCTP: {Chunks} chunks retransmitted in {Seconds:F1} s ({Timeouts} retransmission timeouts, {FastRetransmits} fast retransmits); congestion window {Cwnd} bytes, RTO {RtoMs} ms.")]
    public static partial void Retransmissions(ILogger logger, long chunks, double seconds, long timeouts, long fastRetransmits, long cwnd, long rtoMs);

    [LoggerMessage(EventId = 5611, EventName = "SctpMalformedPackets", Level = LogLevel.Debug,
        Message = "SCTP: {Count} packets discarded in {Seconds:F1} s (bad checksum, wrong port or verification tag, or malformed chunks).")]
    public static partial void MalformedPackets(ILogger logger, long count, double seconds);

    [LoggerMessage(EventId = 5620, EventName = "SctpDataChannelOpened", Level = LogLevel.Debug,
        Message = "SCTP: data channel {Id} ({Label}) opened (ordered: {Ordered}, max retransmits: {MaxRetransmits}, max lifetime: {MaxLifetime}).")]
    public static partial void ChannelOpened(ILogger logger, ushort id, string label, bool ordered, int? maxRetransmits, TimeSpan? maxLifetime);

    [LoggerMessage(EventId = 5621, EventName = "SctpDataChannelClosed", Level = LogLevel.Debug,
        Message = "SCTP: data channel {Id} ({Label}) closed ({Reason}).")]
    public static partial void ChannelClosed(ILogger logger, ushort id, string label, string reason);

    [LoggerMessage(EventId = 5622, EventName = "SctpDataChannelRemoteClose", Level = LogLevel.Debug,
        Message = "SCTP: the peer reset stream {Id}; data channel {Label} closes.")]
    public static partial void ChannelRemoteClose(ILogger logger, ushort id, string label);

    [LoggerMessage(EventId = 5623, EventName = "SctpStreamResetRefused", Level = LogLevel.Information,
        Message = "SCTP: the peer answered the reset of {StreamCount} streams with {Result}; their channels close on this side only.")]
    public static partial void StreamResetRefused(ILogger logger, int streamCount, string result);

    [LoggerMessage(EventId = 5630, EventName = "SctpMessagesDropped", Level = LogLevel.Debug,
        Message = "SCTP: data messages dropped in {Seconds:F1} s: {NoChannel} on streams with no channel, {ReceiveQueueFull} from full lossy receive queues, {SendBufferFull} from full lossy send buffers, {Abandoned} abandoned (retransmit or lifetime limit), {TooLarge} too large, {UnsupportedPpid} with an unsupported PPID.")]
    public static partial void MessagesDropped(ILogger logger, double seconds, long noChannel, long receiveQueueFull, long sendBufferFull, long abandoned, long tooLarge, long unsupportedPpid);
}

/// <summary>Why a data message was dropped (the <c>reason</c> tag of <c>hpd.sctp.data.dropped</c>).</summary>
internal enum SctpDropReason
{
    NoChannel = 0,
    ReceiveQueueFull = 1,
    SendBufferFull = 2,
    Abandoned = 3,
    TooLarge = 4,
    UnsupportedPpid = 5
}

/// <summary>
/// The SCTP instruments on the <c>HPD.RealtimeMedia</c> meter: <c>hpd.sctp.retransmissions</c>, a Counter in <c>{chunk}</c>
/// of DATA chunks retransmitted; and <c>hpd.sctp.data.dropped</c>, a Counter in <c>{message}</c> of data channel messages
/// dropped, by <c>reason</c>: <c>no_channel</c>, <c>receive_queue_full</c>, <c>send_buffer_full</c>, <c>abandoned</c>,
/// <c>too_large</c>, <c>unsupported_ppid</c>. Both are added in batches at most once per second.
/// </summary>
internal sealed class SctpMetrics
{
    public const string MeterName = "HPD.RealtimeMedia";

    private static readonly Meter SharedMeter = new(MeterName);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Meter, SctpMetrics> ByMeter = new();
    private static readonly string[] ReasonNames = ["no_channel", "receive_queue_full", "send_buffer_full", "abandoned", "too_large", "unsupported_ppid"];

    private SctpMetrics(Meter meter)
    {
        Retransmissions = meter.CreateCounter<long>("hpd.sctp.retransmissions", "{chunk}", "SCTP DATA chunks retransmitted.");
        Dropped = meter.CreateCounter<long>("hpd.sctp.data.dropped", "{message}", "Data channel messages dropped, by reason.");
    }

    public Counter<long> Retransmissions { get; }

    public Counter<long> Dropped { get; }

    public static SctpMetrics Get(IMeterFactory? meterFactory)
    {
        Meter meter = meterFactory is null ? SharedMeter : meterFactory.Create(new MeterOptions(MeterName));
        return ByMeter.GetValue(meter, static m => new SctpMetrics(m));
    }

    public void AddDropped(SctpDropReason reason, long count)
    {
        if (count > 0)
        {
            Dropped.Add(count, new KeyValuePair<string, object?>("reason", ReasonNames[(int)reason]));
        }
    }
}

/// <summary>Converts between <see cref="TimeProvider"/> timestamps and spans.</summary>
internal static class Ticks
{
    public static long From(TimeProvider time, TimeSpan span) =>
        span <= TimeSpan.Zero ? 0 : (long)Math.Min(long.MaxValue / 4, span.TotalSeconds * time.TimestampFrequency);

    public static TimeSpan ToSpan(TimeProvider time, long ticks) => TimeSpan.FromSeconds((double)ticks / time.TimestampFrequency);}
