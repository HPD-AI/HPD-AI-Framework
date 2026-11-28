#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using HPD.Media.Rtcp;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp;

/// <summary>
/// RTCP for one audio session (RFC 3550 section 6): reception statistics for the remote stream,
/// SRTCP authentication of what the peer reports, protected compound reports to send, and the
/// round-trip time from report blocks about the local stream.
/// </summary>
/// <remarks>
/// NTP timestamps come from a monotonic clock anchored to wall time at construction. They need
/// to be consistent only with themselves: the peer echoes them back as LSR, and the round trip is
/// measured against the same clock.
/// </remarks>
internal sealed class RtpAudioRtcp
{
    private const int MaxInboundSources = 8;
    private const int MaxReportBlocks = 31;
    private const long NtpEpochOffsetSeconds = 2_208_988_800L;

    private readonly IPacketProtectorFactory protectors;
    private readonly object gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly DateTimeOffset anchor = DateTimeOffset.UtcNow;
    private readonly Dictionary<uint, IPacketProtector> inboundProtectors = new();
    private readonly IPacketProtector outboundProtector;
    private readonly RtcpSourceDescription sourceDescription;
    private readonly RtcpReceptionReportBlock[] blocks = new RtcpReceptionReportBlock[MaxReportBlocks];
    private RtcpReceptionReporter? reporter;
    private uint remoteSsrc;
    private long roundTripTicks = -1;
    private RtcpReceptionReportBlock? remoteReport;
    private long authenticatedPackets;
    private long rejectedPackets;

    public RtpAudioRtcp(IPacketProtectorFactory protectors, uint localSsrc)
    {
        this.protectors = protectors;
        LocalSsrc = localSsrc;
        outboundProtector = protectors.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, localSsrc);

        // RFC 7022: a random, per-session CNAME that reveals nothing about the host.
        byte[] cname = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)));
        sourceDescription = new RtcpSourceDescription
        {
            Chunks = new[]
            {
                new RtcpSdesChunk
                {
                    Ssrc = localSsrc,
                    Items = new[] { new RtcpSdesItem { Type = 1, Utf8Value = cname } }
                }
            }
        };
    }

    public uint LocalSsrc { get; }

    public long AuthenticatedPackets => Interlocked.Read(ref authenticatedPackets);

    public long RejectedPackets => Interlocked.Read(ref rejectedPackets);

    /// <summary>Gets the latest round-trip time from the peer's reports about the local stream.</summary>
    public TimeSpan? RoundTripTime
    {
        get
        {
            long ticks = Interlocked.Read(ref roundTripTicks);
            return ticks < 0 ? null : TimeSpan.FromTicks(ticks);
        }
    }

    /// <summary>Gets the peer's latest reception report block about the local stream.</summary>
    public RtcpReceptionReportBlock? RemoteReport
    {
        get
        {
            lock (gate)
            {
                return remoteReport;
            }
        }
    }

    /// <summary>Observes an authenticated inbound RTP packet.</summary>
    public void OnRtpReceived(uint ssrc, ushort sequenceNumber, uint rtpTimestamp, int clockRate)
    {
        uint arrival = (uint)(long)(clock.Elapsed.TotalSeconds * clockRate);
        lock (gate)
        {
            if (reporter is null || ssrc != remoteSsrc)
            {
                // A new remote stream starts its statistics afresh.
                reporter = new RtcpReceptionReporter();
                remoteSsrc = ssrc;
            }

            reporter.OnRtpPacket(ssrc, sequenceNumber, rtpTimestamp, arrival);
        }
    }

    /// <summary>Authenticates and applies one inbound SRTCP compound packet.</summary>
    public bool HandleSrtcp(byte[] datagram, int length)
    {
        if (length < 8)
        {
            Interlocked.Increment(ref rejectedPackets);
            return false;
        }

        uint senderSsrc = BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(4, 4));
        int clearLength;
        lock (gate)
        {
            if (!inboundProtectors.TryGetValue(senderSsrc, out IPacketProtector? protector))
            {
                // Keep a protector only once a packet from that SSRC authenticates, so forged
                // SSRCs cannot fill the table.
                if (inboundProtectors.Count >= MaxInboundSources)
                {
                    Interlocked.Increment(ref rejectedPackets);
                    return false;
                }

                protector = protectors.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Inbound, senderSsrc);
                if (protector.Unprotect(datagram, length, out clearLength) != PacketProtectionStatus.Success)
                {
                    Interlocked.Increment(ref rejectedPackets);
                    return false;
                }

                inboundProtectors[senderSsrc] = protector;
            }
            else if (protector.Unprotect(datagram, length, out clearLength) != PacketProtectionStatus.Success)
            {
                Interlocked.Increment(ref rejectedPackets);
                return false;
            }

            Interlocked.Increment(ref authenticatedPackets);
            ApplyLocked(datagram.AsSpan(0, clearLength));
        }

        return true;
    }

    /// <summary>
    /// Builds a protected compound report: SR when the session has sent (with a reception block
    /// when it receives), otherwise RR, followed by SDES CNAME (RFC 3550 section 6.1).
    /// </summary>
    /// <param name="sender">The sender statistics, or null before anything was sent.</param>
    /// <param name="sinceLastSent">The time since the last RTP packet was sent.</param>
    /// <param name="buffer">Where the protected report is written; it needs room for SRTCP expansion.</param>
    /// <param name="length">The protected report length.</param>
    public bool TryBuildReport(RtpSenderStatistics? sender, TimeSpan sinceLastSent, Span<byte> buffer, out int length)
    {
        length = 0;
        lock (gate)
        {
            DateTimeOffset now = Now;
            ReadOnlyMemory<RtcpReceptionReportBlock> reports = ReadOnlyMemory<RtcpReceptionReportBlock>.Empty;
            if (reporter is not null &&
                reporter.TryCreateReceiverReport(LocalSsrc, remoteSsrc, now, blocks, out RtcpReceiverReport receiverReport))
            {
                reports = receiverReport.Reports;
            }

            RtcpPacketStatus status;
            int written;
            if (sender is { } stats)
            {
                // RFC 3550 section 6.4.1: the RTP timestamp corresponds to the NTP time of this report.
                uint rtpTimestamp = unchecked(stats.LastRtpTimestamp + (uint)(long)(sinceLastSent.TotalSeconds * stats.ClockRate));
                status = RtcpPacketWriter.TryWriteSenderReport(new RtcpSenderReport
                {
                    SenderSsrc = LocalSsrc,
                    NtpTimestamp = ToNtp(now),
                    RtpTimestamp = rtpTimestamp,
                    SenderPacketCount = stats.PacketCount,
                    SenderOctetCount = stats.OctetCount,
                    Reports = reports
                }, buffer, out written);
            }
            else
            {
                status = RtcpPacketWriter.TryWriteReceiverReport(new RtcpReceiverReport
                {
                    ReporterSsrc = LocalSsrc,
                    Reports = reports
                }, buffer, out written);
            }

            if (status != RtcpPacketStatus.Success)
            {
                return false;
            }

            int compoundLength = written;
            status = RtcpPacketWriter.TryWriteSourceDescription(sourceDescription, buffer[compoundLength..], out written);
            if (status != RtcpPacketStatus.Success)
            {
                return false;
            }

            compoundLength += written;
            if (outboundProtector.Protect(buffer, compoundLength, out length) != PacketProtectionStatus.Success)
            {
                length = 0;
                return false;
            }
        }

        return true;
    }

    private DateTimeOffset Now => anchor + clock.Elapsed;

    private void ApplyLocked(ReadOnlySpan<byte> compound)
    {
        if (RtcpPacketReader.TryReadCompound(compound, out RtcpCompoundPacketEnumerator packets) != RtcpPacketStatus.Success)
        {
            return;
        }

        DateTimeOffset now = Now;
        while (packets.MoveNext())
        {
            RtcpPacketView packet = packets.Current;
            if (packet.PacketType == RtcpPacketType.SenderReport &&
                RtcpPacketReader.TryParseSenderReport(packet.Packet, blocks, out RtcpSenderReport senderReport) == RtcpPacketStatus.Success)
            {
                reporter?.OnSenderReport(senderReport, now);
                ApplyReportBlocks(senderReport.Reports.Span, now);
            }
            else if (packet.PacketType == RtcpPacketType.ReceiverReport &&
                RtcpPacketReader.TryParseReceiverReport(packet.Packet, blocks, out RtcpReceiverReport receiverReport) == RtcpPacketStatus.Success)
            {
                ApplyReportBlocks(receiverReport.Reports.Span, now);
            }
        }
    }

    private void ApplyReportBlocks(ReadOnlySpan<RtcpReceptionReportBlock> reports, DateTimeOffset now)
    {
        foreach (RtcpReceptionReportBlock block in reports)
        {
            if (block.Ssrc != LocalSsrc)
            {
                continue;
            }

            remoteReport = block;
            if (block.LastSenderReport == 0)
            {
                continue;
            }

            // RFC 3550 section 6.4.1: RTT = A - LSR - DLSR, in 1/65536 s of the compact NTP clock.
            uint arrival = (uint)(ToNtp(now) >> 16);
            int units = unchecked((int)(arrival - block.LastSenderReport - block.DelaySinceLastSenderReport));
            if (units >= 0)
            {
                Interlocked.Exchange(ref roundTripTicks, (long)(units * (TimeSpan.TicksPerSecond / 65536.0)));
            }
        }
    }

    private static ulong ToNtp(DateTimeOffset time)
    {
        long ticks = time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        ulong seconds = (ulong)(ticks / TimeSpan.TicksPerSecond + NtpEpochOffsetSeconds);
        ulong fraction = (ulong)((ticks % TimeSpan.TicksPerSecond) * (4_294_967_296.0 / TimeSpan.TicksPerSecond));
        return (seconds << 32) | fraction;
    }
}
