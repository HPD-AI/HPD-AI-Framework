#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using HPD.Media.Rtcp;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp;

/// <summary>What <see cref="RtpAudioRtcp.HandleSrtcp"/> did with one inbound RTCP datagram.</summary>
internal enum RtcpReceiveStatus
{
    /// <summary>The packet authenticated and was applied.</summary>
    Accepted,

    /// <summary>The packet failed protection or was too short.</summary>
    Rejected,

    /// <summary>The sender's SRTCP master key reached its lifetime.</summary>
    KeyExpired
}

/// <summary>
/// RTCP for one audio session (RFC 3550 section 6): reception statistics for the remote stream,
/// SRTCP authentication of what the peer reports, protected compound reports to send, the BYE sent
/// on close, and the round-trip time from report blocks about the local stream.
/// </summary>
/// <remarks>
/// <para>
/// NTP timestamps come from a monotonic clock anchored to wall time at construction. They need
/// to be consistent only with themselves: the peer echoes them back as LSR, and the round trip is
/// measured against the same clock.
/// </para>
/// <para>
/// Sequence and loss statistics count every authenticated RTP packet of the remote SSRC, whatever its
/// payload; interarrival jitter (RFC 3550 appendix A.8) is computed from audio packets only, because
/// RFC 4733 events repeat one timestamp for the whole event and comfort noise is sparse.
/// </para>
/// <para>
/// After <see cref="Rekey"/>, outbound reports use the new keys at once; inbound reports try the new keys
/// first and the previous ones until the grace period ends.
/// </para>
/// <para>All members are thread-safe.</para>
/// </remarks>
internal sealed class RtpAudioRtcp
{
    private const int MaxInboundSources = 8;
    private const int MaxReportBlocks = 31;
    private const long NtpEpochOffsetSeconds = 2_208_988_800L;
    private const byte ByePacketType = 203;

    private readonly object gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly DateTimeOffset anchor = DateTimeOffset.UtcNow;
    private readonly TimeProvider timeProvider;
    private readonly RtcpSourceDescription sourceDescription;
    private readonly RtcpReceptionReportBlock[] blocks = new RtcpReceptionReportBlock[MaxReportBlocks];
    private IPacketProtectorFactory protectors;
    private Dictionary<uint, IPacketProtector> inboundProtectors = new();
    private IPacketProtector outboundProtector;
    private Dictionary<uint, IPacketProtector>? previousInboundProtectors;
    private IPacketProtectorFactory? previousProtectors;
    private long previousDeadline;
    private RtcpReceptionReporter? reporter;
    private uint remoteSsrc;
    private bool hasAudioTransit;
    private long audioTransit;
    private int audioClockRate;
    private double audioJitter;
    private long roundTripTicks = -1;
    private RtcpReceptionReportBlock? remoteReport;
    private long authenticatedPackets;
    private long rejectedPackets;

    public RtpAudioRtcp(IPacketProtectorFactory protectors, uint localSsrc, string? canonicalName, TimeProvider timeProvider)
    {
        this.protectors = protectors;
        this.timeProvider = timeProvider;
        LocalSsrc = localSsrc;
        outboundProtector = protectors.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, localSsrc);

        // The CNAME signaling named, or (RFC 7022) a random, per-session one that reveals nothing about the host.
        byte[] cname = Encoding.UTF8.GetBytes(canonicalName ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)));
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
    /// <param name="ssrc">The packet's SSRC.</param>
    /// <param name="sequenceNumber">The packet's sequence number.</param>
    /// <param name="rtpTimestamp">The packet's RTP timestamp.</param>
    /// <param name="clockRate">The RTP clock rate of the packet's payload type.</param>
    /// <param name="updateJitter">True for audio packets, whose timestamps advance with the media; false for events, comfort noise, and unknown payloads.</param>
    public void OnRtpReceived(uint ssrc, ushort sequenceNumber, uint rtpTimestamp, int clockRate, bool updateJitter)
    {
        double elapsed = clock.Elapsed.TotalSeconds;
        uint arrival = (uint)(long)(elapsed * clockRate);
        lock (gate)
        {
            if (reporter is null || ssrc != remoteSsrc)
            {
                // A new remote stream starts its statistics afresh.
                reporter = new RtcpReceptionReporter();
                remoteSsrc = ssrc;
                hasAudioTransit = false;
                audioJitter = 0;
            }

            reporter.OnRtpPacket(ssrc, sequenceNumber, rtpTimestamp, arrival);
            if (!updateJitter)
            {
                return;
            }

            if (clockRate != audioClockRate)
            {
                // A codec switch to another clock: the transit of the new clock is not comparable.
                hasAudioTransit = false;
                audioJitter = 0;
                audioClockRate = clockRate;
            }

            // RFC 3550 appendix A.8.
            long transit = (long)arrival - rtpTimestamp;
            if (hasAudioTransit)
            {
                long delta = Math.Abs(transit - audioTransit);
                audioJitter += (delta - audioJitter) / 16.0;
            }

            audioTransit = transit;
            hasAudioTransit = true;
        }
    }

    /// <summary>Forgets the remote stream's statistics, as for a new remote.</summary>
    public void ResetReception()
    {
        lock (gate)
        {
            reporter = null;
            hasAudioTransit = false;
            audioJitter = 0;
        }
    }

    /// <summary>
    /// Switches to new keys: outbound reports use them from the next one; inbound reports try them first and the
    /// previous keys until <paramref name="grace"/> has passed.
    /// </summary>
    public void Rekey(IPacketProtectorFactory next, TimeSpan grace)
    {
        lock (gate)
        {
            previousProtectors = protectors;
            previousInboundProtectors = inboundProtectors;
            previousDeadline = timeProvider.GetTimestamp() + (long)(grace.TotalSeconds * timeProvider.TimestampFrequency);
            protectors = next;
            inboundProtectors = new Dictionary<uint, IPacketProtector>();
            outboundProtector = next.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Outbound, LocalSsrc);
        }
    }

    /// <summary>Authenticates and applies one inbound SRTCP compound packet in place.</summary>
    public RtcpReceiveStatus HandleSrtcp(byte[] datagram, int length)
    {
        if (length < 8)
        {
            Interlocked.Increment(ref rejectedPackets);
            return RtcpReceiveStatus.Rejected;
        }

        uint senderSsrc = BinaryPrimitives.ReadUInt32BigEndian(datagram.AsSpan(4, 4));
        lock (gate)
        {
            bool inGrace = previousProtectors is not null && timeProvider.GetTimestamp() < previousDeadline;
            if (!inGrace)
            {
                previousProtectors = null;
                previousInboundProtectors = null;
            }

            byte[]? copy = null;
            if (inGrace)
            {
                // A failed attempt may leave the buffer altered; the previous keys need the original.
                copy = datagram.AsSpan(0, length).ToArray();
            }

            PacketProtectionStatus status = TryUnprotect(protectors, inboundProtectors, senderSsrc, datagram, length, out int clearLength);
            if (status != PacketProtectionStatus.Success && inGrace)
            {
                copy!.CopyTo(datagram, 0);
                PacketProtectionStatus previous = TryUnprotect(previousProtectors!, previousInboundProtectors!, senderSsrc, datagram, length, out clearLength);
                if (previous == PacketProtectionStatus.Success)
                {
                    status = previous;
                }
            }

            if (status != PacketProtectionStatus.Success)
            {
                Interlocked.Increment(ref rejectedPackets);
                return status == PacketProtectionStatus.KeyExpired ? RtcpReceiveStatus.KeyExpired : RtcpReceiveStatus.Rejected;
            }

            Interlocked.Increment(ref authenticatedPackets);
            ApplyLocked(datagram.AsSpan(0, clearLength));
        }

        return RtcpReceiveStatus.Accepted;
    }

    /// <summary>
    /// Builds a protected compound report: SR when the session has sent (with a reception block
    /// when it receives), otherwise RR, followed by SDES CNAME (RFC 3550 section 6.1).
    /// </summary>
    /// <param name="sender">The sender statistics, or null before anything was sent.</param>
    /// <param name="sinceLastSent">The time since the last RTP packet was sent.</param>
    /// <param name="buffer">Where the protected report is written; it needs room for SRTCP expansion.</param>
    /// <param name="length">The protected report length.</param>
    /// <param name="keyExpired">True when the report was not built because the SRTCP key reached its lifetime.</param>
    public bool TryBuildReport(RtpSenderStatistics? sender, TimeSpan sinceLastSent, Span<byte> buffer, out int length, out bool keyExpired) =>
        TryBuildCompound(sender, sinceLastSent, bye: false, buffer, out length, out keyExpired);

    /// <summary>
    /// Builds the protected compound packet a session sends when it leaves (RFC 3550 section 6.6): the report and
    /// SDES CNAME, then BYE for the local SSRC.
    /// </summary>
    public bool TryBuildBye(RtpSenderStatistics? sender, TimeSpan sinceLastSent, Span<byte> buffer, out int length) =>
        TryBuildCompound(sender, sinceLastSent, bye: true, buffer, out length, out _);

    private static PacketProtectionStatus TryUnprotect(
        IPacketProtectorFactory factory,
        Dictionary<uint, IPacketProtector> table,
        uint senderSsrc,
        byte[] datagram,
        int length,
        out int clearLength)
    {
        if (table.TryGetValue(senderSsrc, out IPacketProtector? protector))
        {
            return protector.Unprotect(datagram, length, out clearLength);
        }

        // Keep a protector only once a packet from that SSRC authenticates, so forged SSRCs cannot
        // fill the table.
        if (table.Count >= MaxInboundSources)
        {
            clearLength = 0;
            return PacketProtectionStatus.AuthenticationFailed;
        }

        protector = factory.Create(PacketProtectionPurpose.Rtcp, PacketDirection.Inbound, senderSsrc);
        PacketProtectionStatus status = protector.Unprotect(datagram, length, out clearLength);
        if (status == PacketProtectionStatus.Success)
        {
            table[senderSsrc] = protector;
        }

        return status;
    }

    private bool TryBuildCompound(RtpSenderStatistics? sender, TimeSpan sinceLastSent, bool bye, Span<byte> buffer, out int length, out bool keyExpired)
    {
        length = 0;
        keyExpired = false;
        lock (gate)
        {
            DateTimeOffset now = Now;
            ReadOnlyMemory<RtcpReceptionReportBlock> reports = ReadOnlyMemory<RtcpReceptionReportBlock>.Empty;
            if (reporter is not null &&
                reporter.TryCreateReceiverReport(LocalSsrc, remoteSsrc, now, blocks, out RtcpReceiverReport receiverReport))
            {
                // The reporter's jitter counts every packet; the audio-only value replaces it.
                blocks[0] = new RtcpReceptionReportBlock
                {
                    Ssrc = blocks[0].Ssrc,
                    FractionLost = blocks[0].FractionLost,
                    CumulativePacketsLost = blocks[0].CumulativePacketsLost,
                    ExtendedHighestSequenceNumberReceived = blocks[0].ExtendedHighestSequenceNumberReceived,
                    InterarrivalJitter = (uint)audioJitter,
                    LastSenderReport = blocks[0].LastSenderReport,
                    DelaySinceLastSenderReport = blocks[0].DelaySinceLastSenderReport
                };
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
            if (bye)
            {
                // RFC 3550 section 6.6: V=2, P=0, SC=1, PT=203, length 1 (one 32-bit word after the header).
                Span<byte> packet = buffer[compoundLength..];
                if (packet.Length < 8)
                {
                    return false;
                }

                packet[0] = 0x81;
                packet[1] = ByePacketType;
                BinaryPrimitives.WriteUInt16BigEndian(packet[2..], 1);
                BinaryPrimitives.WriteUInt32BigEndian(packet[4..], LocalSsrc);
                compoundLength += 8;
            }

            PacketProtectionStatus protection = outboundProtector.Protect(buffer, compoundLength, out length);
            if (protection != PacketProtectionStatus.Success)
            {
                keyExpired = protection == PacketProtectionStatus.KeyExpired;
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
