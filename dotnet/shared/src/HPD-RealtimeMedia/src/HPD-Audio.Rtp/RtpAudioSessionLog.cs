#nullable enable

using System.Net;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Rtp;

/// <summary>
/// Log events of <see cref="RtpAudioSession"/>, category <c>HPD.Audio.Rtp.RtpAudioSession</c>; loggers come from
/// <see cref="RtpAudioSessionOptions.LoggerFactory"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Event ids.</b> RTP owns the event id range 5200-5399; no other package uses it. 5200-5299 are the session's
/// lifecycle, keying, and path; 5300-5399 are its media pipeline.
/// </para>
/// <para>
/// <b>Levels.</b> Warning reports a media timeout and an SRTP key that reached its lifetime; Debug reports the session
/// starting and stopping, keying, path and remote changes, renegotiated media, and a remote stream that restarted its
/// sequence or timestamp space. No event is written per packet: each event is written once per occurrence of a
/// condition, such as a remote change, a resynchronization, or a timeout, and alerts are written once until they clear.
/// </para>
/// <para>
/// <b>Personal data and secrets.</b> Addresses appear only at Debug. SRTP keys and keying material are never written.
/// </para>
/// </remarks>
internal static partial class RtpAudioSessionLog
{
    /// <summary>The category of <see cref="RtpAudioSession"/>.</summary>
    public const string Category = "HPD.Audio.Rtp.RtpAudioSession";

    [LoggerMessage(EventId = 5200, EventName = "RtpSessionStarted", Level = LogLevel.Debug,
        Message = "RTP audio session started on {LocalEndPoint} (receiving {CanReceive}, sending {CanSend}).")]
    public static partial void SessionStarted(ILogger logger, IPEndPoint? localEndPoint, bool canReceive, bool canSend);

    [LoggerMessage(EventId = 5201, EventName = "RtpSessionKeyingFailed", Level = LogLevel.Debug,
        Message = "RTP audio session on {LocalEndPoint}: keying failed; the session did not start.")]
    public static partial void KeyingFailed(ILogger logger, IPEndPoint? localEndPoint, Exception exception);

    [LoggerMessage(EventId = 5202, EventName = "RtpSessionStopped", Level = LogLevel.Debug,
        Message = "RTP audio session stopped: {ReceivedPackets} RTP packets received, {DroppedPackets} dropped, {ReceivedRtcpPackets} RTCP received, {SentRtcpPackets} RTCP sent.")]
    public static partial void SessionStopped(ILogger logger, long receivedPackets, long droppedPackets, long receivedRtcpPackets, long sentRtcpPackets);

    [LoggerMessage(EventId = 5203, EventName = "RtpSessionPathReplaced", Level = LogLevel.Debug,
        Message = "RTP audio session moved to a new path from {LocalEndPoint} to {RemoteEndPoint}.")]
    public static partial void PathReplaced(ILogger logger, IPEndPoint? localEndPoint, IPEndPoint? remoteEndPoint);

    [LoggerMessage(EventId = 5204, EventName = "RtpSessionPathReplaceFailed", Level = LogLevel.Debug,
        Message = "RTP audio session: connecting a new path failed; the old path stays in use.")]
    public static partial void PathReplaceFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 5205, EventName = "RtpSessionRemoteChanged", Level = LogLevel.Debug,
        Message = "RTP audio session: the {Stream} remote changed from {OldRemote} to {NewRemote} ({Reason}).")]
    public static partial void RemoteChanged(ILogger logger, string stream, IPEndPoint? oldRemote, IPEndPoint? newRemote, RtpRemoteChangeReason reason);

    [LoggerMessage(EventId = 5206, EventName = "RtpSessionMediaMapUpdated", Level = LogLevel.Debug,
        Message = "RTP audio session: renegotiated media applied (receiving {CanReceive}, sending {CanSend}).")]
    public static partial void MediaMapUpdated(ILogger logger, bool canReceive, bool canSend);

    [LoggerMessage(EventId = 5207, EventName = "RtpSessionMediaMapRejected", Level = LogLevel.Debug,
        Message = "RTP audio session: renegotiated media changes the sending codec; it needs a new session.")]
    public static partial void MediaMapRejected(ILogger logger);

    [LoggerMessage(EventId = 5208, EventName = "RtpSessionKeysUpdated", Level = LogLevel.Debug,
        Message = "RTP audio session switched to new SRTP keys.")]
    public static partial void KeysUpdated(ILogger logger);

    [LoggerMessage(EventId = 5209, EventName = "RtpSessionMediaTimeout", Level = LogLevel.Warning,
        Message = "RTP audio session: no RTP arrived for {Timeout}; the peer is presumably gone.")]
    public static partial void MediaTimeout(ILogger logger, TimeSpan timeout);

    [LoggerMessage(EventId = 5210, EventName = "RtpSessionKeyExpired", Level = LogLevel.Warning,
        Message = "RTP audio session: an SRTP master key reached its lifetime; new keys must be exchanged.")]
    public static partial void KeyExpired(ILogger logger);

    [LoggerMessage(EventId = 5300, EventName = "RtpSessionStreamResynchronized", Level = LogLevel.Debug,
        Message = "RTP audio session: the remote stream restarted its sequence numbers or timestamps on the same SSRC; the jitter buffer resynchronized ({Resyncs} so far).")]
    public static partial void StreamResynchronized(ILogger logger, long resyncs);

    /// <summary>Gets a path's local endpoint for a log line, or null when the path cannot say (it is closed).</summary>
    public static IPEndPoint? LocalEndPointOf(HPD.Media.Transport.IDatagramPath path)
    {
        try
        {
            return path.LocalEndPoint;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or NotSupportedException or NotImplementedException)
        {
            return null;
        }
    }

    /// <summary>Gets a path's remote endpoint for a log line, or null when the path cannot say.</summary>
    public static IPEndPoint? RemoteEndPointOf(HPD.Media.Transport.IDatagramPath path)
    {
        try
        {
            return path.RemoteEndPoint;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or NotSupportedException or NotImplementedException)
        {
            return null;
        }
    }

    /// <summary>Writes a remote change, naming the stream it applies to.</summary>
    public static void RemoteChanged(ILogger logger, in RtpRemoteChange change) =>
        RemoteChanged(logger, change.IsRtcp ? "RTCP" : "RTP", change.Old, change.New, change.Reason);
}
