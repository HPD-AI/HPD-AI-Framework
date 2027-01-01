#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using HPD.Media.Diagnostics;
using HPD.Media.Rtcp;

namespace HPD.Media.RtpTransport;

/// <summary>
/// RTCP for one transport (RFC 3550 section 6): the reception statistics of every remote source, the group estimate that
/// scales the interval, the timer that decides when to report, and the compound packets of reports, SDES, and BYE.
/// </summary>
/// <remarks>
/// <para>
/// One compound covers every sender and receiver of the transport (RFC 8834 section 4.9: one CNAME per transport): a
/// sender report for each sending SSRC with the reception report blocks, receiver report blocks for the remote sources
/// (at most 31 per report, more reports when needed), one SDES with the CNAME of each local SSRC and its media
/// identifier under BUNDLE (RFC 9143 section 15), and, when the transport ends, a BYE for every local SSRC.
/// </para>
/// <para>
/// NTP timestamps and arrival times come from the transport's <see cref="TimeProvider"/>: its monotonic timestamp, anchored
/// to its wall time at construction. They need to be consistent only with themselves: the peer echoes them back as LSR, and
/// the round trip is measured against the same clock.
/// </para>
/// <para>
/// Sequence and loss statistics count every authenticated RTP packet of a remote SSRC, whatever its payload; interarrival
/// jitter (RFC 3550 appendix A.8) is computed from audio packets only, because RFC 4733 events repeat one timestamp for the
/// whole event and comfort noise is sparse. All members are thread-safe.
/// </para>
/// </remarks>
internal sealed class RtpRtcpScheduler : IDisposable
{
    /// <summary>The bytes of lower-layer headers RFC 3550 section 6.2 counts into the average RTCP size: IPv4 and UDP.</summary>
    internal const int LowerLayerOverheadBytes = 28;

    private const long NtpEpochOffsetSeconds = 2_208_988_800L;
    private const byte ByePacketType = 203;
    private const byte CnameItem = 1;
    private const byte MidItem = 15;

    // RFC 8852 sections 3.1 and 3.2.
    private const byte RtpStreamIdItem = 12;
    private const byte RepairedRtpStreamIdItem = 13;

    private readonly object gate = new();
    private readonly RtpTransport transport;
    private readonly TimeProvider time;
    private readonly DateTimeOffset anchor;
    private readonly long started;
    private readonly RtpRtcpAccount account;
    private readonly byte[] cname;
    private readonly RealtimeMediaTelemetryEmitters? telemetry;
    private readonly Dictionary<uint, RemoteSource> remotes = [];
    private readonly RtcpReceptionReportBlock[] blocks = new RtcpReceptionReportBlock[RtpTransportLimits.MaxRemoteSources];
    private readonly RtcpReceptionReportBlock[] scratch = new RtcpReceptionReportBlock[1];

    // What one report builds with, kept between reports (every report is built under the gate), so a report allocates nothing but its
    // packet buffer: the senders that report, the SDES chunks, the items of a CNAME (and of a CNAME with a media identifier).
    private readonly List<RtpSender.SenderReportInfo> senderReports = [];
    private readonly List<RtcpSdesChunk> sdesChunks = [];
    private readonly Dictionary<byte[], RtcpSdesItem[]> sdesItemsWithMid = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(byte[] Rid, byte Type), RtcpSdesItem[]> sdesItemsWithRid = new();
    // What a chunk can carry beyond a CNAME and a media identifier: a stream identifier, once any sender has several encodings.
    private int sdesRidBytes;
    private RtcpSdesChunk[] sdesChunkArray = [];
    private RtcpSdesItem[] sdesItems = [];
    private ITimer? timer;
    private bool disposed;
    private bool sourceLimitLogged;
    private long reportsSent;
    private long previousReport;
    private long secondPreviousReport;
    private bool everSentRtcp;

    // A report a sender asked for between two regular ones: 1 while it waits; and when the last such one went.
    private int reportRequested;
    private long? requestedReportAt;

    public RtpRtcpScheduler(
        RtpTransport transport,
        RtpRtcpOptions options,
        TimeProvider time,
        Func<double> random,
        string canonicalName,
        RealtimeMediaTelemetryEmitters? telemetry)
    {
        this.transport = transport;
        this.time = time;
        this.telemetry = telemetry;
        anchor = time.GetUtcNow();
        started = time.GetTimestamp();
        cname = Encoding.UTF8.GetBytes(canonicalName);
        sdesItems = [new RtcpSdesItem { Type = CnameItem, Utf8Value = cname }];
        account = new RtpRtcpAccount(new RtpRtcpTiming(options, time.TimestampFrequency, random, 100 + LowerLayerOverheadBytes));
    }

    /// <summary>Gets the number of remote sources tracked.</summary>
    public int RemoteSourceCount
    {
        get
        {
            lock (gate)
            {
                return remotes.Count;
            }
        }
    }

    /// <summary>Gets the compound reports sent.</summary>
    public long ReportsSent => Interlocked.Read(ref reportsSent);

    /// <summary>Gets a value indicating whether an RTP or RTCP packet was ever sent: a BYE is sent only then (RFC 3550 section 6.3.7).</summary>
    public bool EverSent => Volatile.Read(ref everSentRtcp) || transport.AnyRtpSent;

    /// <summary>Gets the wall-clock time, anchored to the <see cref="TimeProvider"/> at construction.</summary>
    public DateTimeOffset Now => anchor + time.GetElapsedTime(started);

    /// <summary>Gets the wall-clock time of a <see cref="TimeProvider.GetTimestamp"/> value, on the same anchor.</summary>
    /// <param name="timestamp">The timestamp.</param>
    public DateTimeOffset WallClockAt(long timestamp) => anchor + time.GetElapsedTime(started, timestamp);

    /// <summary>Gets the next time a report is due, for tests.</summary>
    internal long NextDue => account.NextDue;

    /// <summary>Gets the one RTCP account the scheduler and the receive-feedback component charge.</summary>
    internal RtpRtcpAccount Account => account;

    /// <summary>Starts the report timer (RFC 3550 section 6.3.2).</summary>
    public void Start()
    {
        lock (gate)
        {
            long now = time.GetTimestamp();
            account.Start(now);
            timer = time.CreateTimer(static state => ((RtpRtcpScheduler)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ArmLocked(now);
        }
    }

    /// <summary>Observes an authenticated inbound RTP packet.</summary>
    /// <param name="ssrc">The packet's SSRC.</param>
    /// <param name="sequenceNumber">The packet's sequence number.</param>
    /// <param name="rtpTimestamp">The packet's RTP timestamp.</param>
    /// <param name="clockRate">The RTP clock rate of the packet's payload type, or 0 when it is unknown.</param>
    /// <param name="updateJitter">True for audio packets, whose timestamps advance with the media; false for events, comfort noise, and unknown payloads.</param>
    public void OnRtpReceived(uint ssrc, ushort sequenceNumber, uint rtpTimestamp, int clockRate, bool updateJitter)
    {
        double elapsed = time.GetElapsedTime(started).TotalSeconds;
        long now = time.GetTimestamp();
        lock (gate)
        {
            RemoteSource? source = GetOrAddLocked(ssrc, now);
            if (source is null)
            {
                return;
            }

            source.LastHeard = now;
            source.LastRtp = now;
            source.HasSent = true;
            updateJitter &= clockRate > 0;
            if (updateJitter && clockRate != source.ClockRate)
            {
                // A codec switch to another clock: the transit of the new clock is not comparable.
                if (source.ClockRate != 0)
                {
                    source.Reporter.ResetJitter();
                }

                source.ClockRate = clockRate;
            }

            // The reporter validates the sequence (RFC 3550 appendix A.1) and keeps the jitter (appendix A.8) from audio
            // packets only, never across a sequence restart. A payload type no receiver knows still counts for loss.
            uint arrival = updateJitter ? (uint)(long)(elapsed * clockRate) : 0;
            source.Reporter.OnRtpPacket(ssrc, sequenceNumber, rtpTimestamp, arrival, updateJitter);
        }
    }

    /// <summary>
    /// Notes that RTX recovered a packet of a remote SSRC (RFC 4588 section 4): the source is alive. The packet does not count in its reception report
    /// (libwebrtc <c>rtp_video_stream_receiver2.cc</c>), so the sender sees the loss that retransmission answers (RFC 4588 section 7); the RTX stream has
    /// a report block of its own.
    /// </summary>
    /// <param name="ssrc">The media SSRC.</param>
    public void OnRecoveredPacket(uint ssrc)
    {
        long now = time.GetTimestamp();
        lock (gate)
        {
            if (GetOrAddLocked(ssrc, now) is { } source)
            {
                source.LastHeard = now;
            }
        }
    }

    /// <summary>Observes an authenticated inbound compound RTCP packet of <paramref name="size"/> bytes (RFC 3550 section 6.3.3).</summary>
    public void OnRtcpReceived(int size) => account.OnReceived(size + LowerLayerOverheadBytes);

    /// <summary>Notes that a remote SSRC sent RTCP, which keeps its member entry alive.</summary>
    public void OnRemoteHeard(uint ssrc)
    {
        long now = time.GetTimestamp();
        lock (gate)
        {
            if (GetOrAddLocked(ssrc, now) is { } source)
            {
                source.LastHeard = now;
            }
        }
    }

    /// <summary>Observes a remote sender report: it gives the reporter the LSR and DLSR the next reception report block carries.</summary>
    public void OnSenderReport(in RtcpSenderReport report)
    {
        DateTimeOffset now = Now;
        long ticks = time.GetTimestamp();
        lock (gate)
        {
            if (GetOrAddLocked(report.SenderSsrc, ticks) is { } source)
            {
                source.LastHeard = ticks;
                source.Reporter.OnSenderReport(report, now);
            }
        }
    }

    /// <summary>RFC 3550 section 6.3.4: a BYE removes the member and, when the group shrank, moves the next report earlier.</summary>
    public void OnBye(uint ssrc)
    {
        lock (gate)
        {
            if (disposed || !remotes.Remove(ssrc, out RemoteSource? removed))
            {
                return;
            }

            RetireLocked(ssrc, removed);

            RecountLocked(time.GetTimestamp());
            ArmLocked(time.GetTimestamp());
        }
    }

    /// <summary>Forgets every remote source's statistics, as for a new remote.</summary>
    public void ResetReception()
    {
        lock (gate)
        {
            foreach ((uint ssrc, RemoteSource source) in remotes)
            {
                RetireLocked(ssrc, source);
            }

            remotes.Clear();
            RecountLocked(time.GetTimestamp());
        }
    }

    /// <summary>
    /// Converts a wall-clock time to a 64-bit NTP timestamp (RFC 3550 section 4: seconds since 1900 in the high word).
    /// </summary>
    public static ulong ToNtp(DateTimeOffset time)
    {
        long ticks = time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        ulong seconds = (ulong)((ticks / TimeSpan.TicksPerSecond) + NtpEpochOffsetSeconds);
        ulong fraction = (ulong)((ticks % TimeSpan.TicksPerSecond) * (4_294_967_296.0 / TimeSpan.TicksPerSecond));
        return (seconds << 32) | fraction;
    }

    /// <summary>
    /// Builds the periodic compound report, protects nothing (the egress loop does), and hands each compound to the
    /// transport. Public for the timer and for tests that drive it directly.
    /// </summary>
    /// <returns>The plaintext bytes of the compounds.</returns>
    public int SendReport() => BuildAndQueue(bye: false);

    /// <summary>Builds and queues the closing compound: the report, then BYE for every local SSRC (RFC 3550 section 6.6).</summary>
    /// <returns>The number of SSRCs the BYE names, or 0 when no BYE is due.</returns>
    public int SendBye()
    {
        RtpSender[] senders = transport.SenderSnapshot();
        uint reporter = transport.ReporterSsrc;
        lock (gate)
        {
            if (disposed || !EverSent)
            {
                // RFC 3550 section 6.3.7: a participant that never sent an RTP or RTCP packet MUST NOT send a BYE.
                return 0;
            }

            if (remotes.Count + 1 > 50)
            {
                // RFC 3550 section 6.3.7: with more than 50 members the BYE is subject to a back-off the transport's 250 ms bound
                // cannot wait for, and a participant MAY leave the group without sending a BYE at all.
                return 0;
            }

            BuildAndQueueLocked(bye: true, senders, reporter, final: true);
            return senders.Length == 0 ? 1 : senders.Length;
        }
    }

    /// <summary>
    /// Queues a BYE for SSRCs that ended while the transport goes on (a sender removed or moved to a new SSRC). The caller
    /// calls it only for SSRCs that sent RTP, which is what RFC 3550 section 6.3.7 asks of a BYE.
    /// </summary>
    public void SendByeFor(uint[] ssrcs)
    {
        RtpSender[] senders = transport.SenderSnapshot();
        uint reporter = transport.ReporterSsrc;
        lock (gate)
        {
            if (disposed || ssrcs.Length == 0)
            {
                return;
            }

            BuildAndQueueLocked(bye: true, senders, reporter, byeSsrcs: ssrcs, includeAllLocalInBye: false);
        }
    }

    public void Dispose()
    {
        ITimer? disposing;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            disposing = timer;
            timer = null;
        }

        disposing?.Dispose();
    }

    /// <summary>
    /// The RTT of RFC 3550 section 6.4.1: A - LSR - DLSR, in 1/65536 s of the compact NTP clock; null without an LSR. At least
    /// 1 ms: DLSR is measured on the peer's clock, so on a path shorter than that clock's granularity the difference comes out
    /// zero or negative. libwebrtc clamps it the same way (<c>CompactNtpRttToTimeDelta</c>).
    /// </summary>
    public TimeSpan? RoundTripTime(in RtcpReceptionReportBlock block)
    {
        if (block.LastSenderReport == 0)
        {
            return null;
        }

        uint arrival = (uint)(ToNtp(Now) >> 16);
        int units = unchecked((int)(arrival - block.LastSenderReport - block.DelaySinceLastSenderReport));
        return TimeSpan.FromTicks(Math.Max((long)(units * (TimeSpan.TicksPerSecond / 65536.0)), TimeSpan.TicksPerMillisecond));
    }

    /// <summary>
    /// Asks for a report now rather than at the next regular time, as a sender's timeline has moved against the clock: until the peer has a
    /// new sender report, it places the sender's media by the old one. At most four such reports go out a second; the regular ones keep their times.
    /// Takes no lock, as a sender's clock, which is asked under this one's, calls it from inside its own.
    /// </summary>
    public void RequestReport()
    {
        if (Interlocked.Exchange(ref reportRequested, 1) != 0)
        {
            return;
        }

        try
        {
            Volatile.Read(ref timer)?.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // The transport ends.
        }
    }

    private void OnTimer()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            long now = time.GetTimestamp();
            RecountLocked(now);
            if (account.OnTimerExpired(now))
            {
                // It says what a requested one would. Before it is built: a timeline that moves from here on asks again.
                Volatile.Write(ref reportRequested, 0);
                account.OnSent(BuildAndQueueLocked(bye: false, transport.SenderSnapshot(), transport.ReporterSsrc) + LowerLayerOverheadBytes);
                secondPreviousReport = previousReport;
                previousReport = now;
            }
            else if (Volatile.Read(ref reportRequested) != 0 && now >= RequestedDueLocked())
            {
                Volatile.Write(ref reportRequested, 0);
                requestedReportAt = now;
                account.OnEarlyContinued(BuildAndQueueLocked(bye: false, transport.SenderSnapshot(), transport.ReporterSsrc) + LowerLayerOverheadBytes);
            }

            ArmLocked(now);
        }
    }

    private void ArmLocked(long now)
    {
        if (disposed || timer is null)
        {
            return;
        }

        ChangeTimer(account.NextDue);
        if (Volatile.Read(ref reportRequested) != 0)
        {
            // After the timer is set: a request made before is seen here, and one made later sets the timer itself.
            ChangeTimer(Math.Min(account.NextDue, RequestedDueLocked()));
        }

        void ChangeTimer(long due) =>
            timer.Change(TimeSpan.FromSeconds(Math.Max(0, due - now) / (double)time.TimestampFrequency), Timeout.InfiniteTimeSpan);
    }

    private long RequestedDueLocked() => requestedReportAt is { } last ? last + (time.TimestampFrequency / 4) : started;

    private int BuildAndQueue(bool bye)
    {
        RtpSender[] senders = transport.SenderSnapshot();
        uint reporter = transport.ReporterSsrc;
        lock (gate)
        {
            return disposed ? 0 : BuildAndQueueLocked(bye, senders, reporter);
        }
    }

    /// <summary>Recounts the group (RFC 3550 sections 6.3.3 and 6.3.5): times out silent members and senders, then updates the timing.</summary>
    private void RecountLocked(long now)
    {
        TimeSpan basis = account.TimeoutBasis();
        long timeout = (long)(RtpRtcpTiming.TimeoutMultiplier * basis.TotalSeconds * time.TimestampFrequency);
        long senderTimeout = (long)(2 * basis.TotalSeconds * time.TimestampFrequency);
        List<uint>? stale = null;
        int remoteSenders = 0;
        foreach ((uint ssrc, RemoteSource source) in remotes)
        {
            if (now - source.LastHeard > timeout)
            {
                (stale ??= []).Add(ssrc);
                continue;
            }

            if (source.HasSent && now - source.LastRtp > senderTimeout)
            {
                source.HasSent = false;
            }

            if (source.HasSent)
            {
                remoteSenders++;
            }
        }

        if (stale is not null)
        {
            foreach (uint ssrc in stale)
            {
                if (remotes.Remove(ssrc, out RemoteSource? removed))
                {
                    RetireLocked(ssrc, removed);
                }
            }
        }

        long weSentSince = secondPreviousReport == 0 && previousReport == 0 ? long.MinValue : secondPreviousReport;
        bool weSent = transport.AnySenderSentSince(weSentSince);
        account.SetGroup(1 + remotes.Count, remoteSenders + (weSent ? 1 : 0), weSent, now);
    }

    /// <summary>
    /// Gets the packets lost from the given remote SSRCs so far (RFC 3550 appendix A.3: expected less received), as the
    /// sources the scheduler tracks now show.
    /// </summary>
    public long LostPackets(IReadOnlyList<uint> ssrcs)
    {
        long lost = 0;
        lock (gate)
        {
            foreach (uint ssrc in ssrcs)
            {
                if (remotes.TryGetValue(ssrc, out RemoteSource? source))
                {
                    lost += source.Reporter.PacketsLost;
                }
            }
        }

        return lost;
    }

    /// <summary>A source that ends (a BYE, a timeout, or a new remote) leaves its lost-packet count with the receiver it fed.</summary>
    private void RetireLocked(uint ssrc, RemoteSource source)
    {
        long lost = source.Reporter.PacketsLost;
        if (lost > 0 && transport.FindReceiver(ssrc) is { } receiver)
        {
            receiver.AddRetiredLostPackets(lost);
        }
    }

    private RemoteSource? GetOrAddLocked(uint ssrc, long now)
    {
        if (disposed)
        {
            return null;
        }

        if (remotes.TryGetValue(ssrc, out RemoteSource? source))
        {
            return source;
        }

        if (remotes.Count >= RtpTransportLimits.MaxRemoteSources)
        {
            if (!sourceLimitLogged)
            {
                sourceLimitLogged = true;
                transport.OnSourceLimitReached();
            }

            return null;
        }

        source = new RemoteSource(telemetry is { } emitters ? new RtcpReceptionReporter(emitters) : new RtcpReceptionReporter()) { LastHeard = now };
        remotes[ssrc] = source;
        return source;
    }

    /// <summary>Builds the compound report(s) and queues them; returns the plaintext bytes.</summary>
    private int BuildAndQueueLocked(bool bye, RtpSender[] senders, uint reporterSsrc, uint[]? byeSsrcs = null, bool includeAllLocalInBye = true, bool final = false)
    {
        // One instant for the report: the NTP time of the sender reports and the RTP timestamps the senders give for it.
        long nowTicks = time.GetTimestamp();
        DateTimeOffset wall = WallClockAt(nowTicks);
        bool reducedSize = transport.ReducedSizeRtcp;

        // Reception report blocks of every valid remote source (RFC 3550 appendix A.3).
        int blockCount = 0;
        bool remoteSends = false;
        foreach ((uint ssrc, RemoteSource source) in remotes)
        {
            remoteSends |= source.HasSent;
            if (source.Reporter.TryCreateReceiverReport(reporterSsrc, ssrc, wall, scratch, out RtcpReceiverReport _))
            {
                blocks[blockCount++] = scratch[0];
            }
        }

        // The sending SSRCs report as senders (RFC 3550 section 6.4: an SR when data was sent since the second previous report).
        long sentSince = secondPreviousReport == 0 && previousReport == 0 ? long.MinValue : secondPreviousReport;
        senderReports.Clear();
        int localStreams = 0;
        sdesRidBytes = 0;
        foreach (RtpSender sender in senders)
        {
            if (sender.EncodingCount > 1)
            {
                sdesRidBytes = 2 + 16;
            }

            foreach (RtpSendStream stream in sender.Streams)
            {
                localStreams++;
                if (stream.TryGetSenderReport(nowTicks, sentSince, out RtpSender.SenderReportInfo info))
                {
                    senderReports.Add(info);
                }

                // RFC 4588 section 6.1: the RTX stream reports as an independent sender of the same session.
                if (stream.TryGetRtxSenderReport(nowTicks, sentSince, out RtpSender.SenderReportInfo rtxInfo))
                {
                    senderReports.Add(rtxInfo);
                }
            }
        }

        // RFC 3611 (design section 3.8): a receive-only leg sends an RRTR block, so the peer's DLRR gives it the round trip, and answers a
        // peer's RRTR with a DLRR block. A leg that sends reports gets its round trip from the peer's reception reports instead.
        bool receiverReferenceTime = !bye && senderReports.Count == 0 && remoteSends && transport.ReceivingMedia;
        int extendedReportBytes = bye ? 0 : transport.ReceiveFeedback.ExtendedReportLength(receiverReferenceTime);
        int total = 0;
        int nextBlock = 0;
        int senderIndex = 0;
        bool firstCompound = true;
        int budget = transport.RtcpBudget;
        while (true)
        {
            int blockAtStart = nextBlock;
            int senderAtStart = senderIndex;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(transport.MaxPacketSize + 64);
            Span<byte> span = buffer.AsSpan(0, Math.Min(buffer.Length, budget));
            int written = 0;
            bool wroteReport = false;
            bool lastCompound;

            // Sender reports first, each with as many blocks as fit.
            while (senderIndex < senderReports.Count)
            {
                RtpSender.SenderReportInfo info = senderReports[senderIndex];
                int room = ReportBlockRoom(span.Length - written - 28 - SdesReserve(localStreams) - extendedReportBytes);
                if (wroteReport && room < 0)
                {
                    break;
                }

                int take = Math.Max(0, Math.Min(Math.Min(RtpTransportLimits.MaxReportBlocksPerReport, blockCount - nextBlock), room));
                if (RtcpPacketWriter.TryWriteSenderReport(
                        new RtcpSenderReport
                        {
                            SenderSsrc = info.Ssrc,
                            NtpTimestamp = ToNtp(wall),
                            RtpTimestamp = info.RtpTimestamp,
                            SenderPacketCount = info.PacketCount,
                            SenderOctetCount = info.OctetCount,
                            Reports = blocks.AsMemory(nextBlock, take)
                        },
                        span[written..],
                        out int srBytes) != RtcpPacketStatus.Success)
                {
                    break;
                }

                written += srBytes;
                nextBlock += take;
                senderIndex++;
                wroteReport = true;
            }

            // Receiver reports for the blocks left, or one empty one when nothing else leads the compound.
            while (!wroteReport || nextBlock < blockCount)
            {
                int room = ReportBlockRoom(span.Length - written - 8 - SdesReserve(localStreams) - extendedReportBytes);
                int take = Math.Max(0, Math.Min(Math.Min(RtpTransportLimits.MaxReportBlocksPerReport, blockCount - nextBlock), room));
                if (take == 0 && nextBlock < blockCount)
                {
                    break;
                }

                if (RtcpPacketWriter.TryWriteReceiverReport(
                        new RtcpReceiverReport { ReporterSsrc = reporterSsrc, Reports = blocks.AsMemory(nextBlock, take) },
                        span[written..],
                        out int rrBytes) != RtcpPacketStatus.Success)
                {
                    break;
                }

                written += rrBytes;
                nextBlock += take;
                wroteReport = true;
                if (take == 0)
                {
                    break;
                }
            }

            lastCompound = nextBlock >= blockCount && senderIndex >= senderReports.Count;
            if (!lastCompound && nextBlock == blockAtStart && senderIndex == senderAtStart)
            {
                // Nothing fits the packet size (a very long CNAME in a small packet): leave out the rest rather than loop.
                nextBlock = blockCount;
                senderIndex = senderReports.Count;
                lastCompound = true;
            }

            // RFC 3550 section 6.1: every compound carries the CNAME. A BYE leaves it out with reduced-size RTCP.
            bool writeSdes = !(bye && reducedSize && lastCompound);
            if (writeSdes)
            {
                written += WriteSdes(span[written..], firstCompound ? senders : [], reporterSsrc);
            }

            if (!bye && firstCompound && extendedReportBytes > 0)
            {
                written += transport.ReceiveFeedback.TryWriteExtendedReport(span[written..], reporterSsrc, ToNtp(wall), nowTicks, receiverReferenceTime);
            }

            if (bye && lastCompound)
            {
                written += WriteBye(span[written..], senders, reporterSsrc, byeSsrcs, includeAllLocalInBye);
            }

            total += written;
            transport.EnqueueRtcp(buffer, written, final && bye);
            account.OnCompoundQueued();
            Volatile.Write(ref everSentRtcp, true);
            Interlocked.Increment(ref reportsSent);
            firstCompound = false;
            if (lastCompound)
            {
                senderReports.Clear();
                return total;
            }
        }
    }

    private static int ReportBlockRoom(int bytes) => bytes < 0 ? -1 : bytes / 24;

    private int SdesReserve(int localSsrcs) => 8 + (Math.Min((localSsrcs * 2) + 1, 31) * (4 + 2 + cname.Length + 2 + 16 + 4 + sdesRidBytes));

    /// <summary>Writes the SDES packet(s): the CNAME of each local SSRC and, under BUNDLE, its media identifier.</summary>
    private int WriteSdes(Span<byte> destination, RtpSender[] senders, uint reporterSsrc)
    {
        int written = 0;
        sdesChunks.Clear();
        bool reporterListed = false;
        foreach (RtpSender sender in senders)
        {
            byte[]? mid = sender.MidBytesForRtcp;
            foreach (RtpSendStream stream in sender.Streams)
            {
                uint ssrc = stream.Ssrc;
                reporterListed |= ssrc == reporterSsrc;
                byte[]? rid;
                lock (sender.Gate)
                {
                    rid = stream.WritesRid ? stream.RidBytes : null;
                }

                RtcpSdesItem[] items = rid is null
                    ? mid is { Length: > 0 and <= 255 } ? ItemsWithMid(mid) : sdesItems
                    : ItemsWithRid(mid, rid, RtpStreamIdItem);
                sdesChunks.Add(new RtcpSdesChunk { Ssrc = ssrc, Items = items });

                // RFC 4588 section 5.2: the RTX stream has the CNAME of its media stream (and, under BUNDLE, its media identifier); RFC 8852
                // section 3.2: it names the rid of the stream it repairs.
                if (stream.RtxSsrc is not 0 and uint rtxSsrc)
                {
                    sdesChunks.Add(new RtcpSdesChunk { Ssrc = rtxSsrc, Items = rid is null ? items : ItemsWithRid(mid, rid, RepairedRtpStreamIdItem) });
                }
            }
        }

        if (!reporterListed)
        {
            sdesChunks.Insert(0, new RtcpSdesChunk { Ssrc = reporterSsrc, Items = sdesItems });
        }

        if (sdesChunkArray.Length < sdesChunks.Count)
        {
            sdesChunkArray = new RtcpSdesChunk[sdesChunks.Count];
        }

        sdesChunks.CopyTo(sdesChunkArray);
        for (int start = 0; start < sdesChunks.Count; start += 31)
        {
            int count = Math.Min(31, sdesChunks.Count - start);
            if (RtcpPacketWriter.TryWriteSourceDescription(
                    new RtcpSourceDescription { Chunks = sdesChunkArray.AsMemory(start, count) },
                    destination[written..],
                    out int bytes) != RtcpPacketStatus.Success)
            {
                break;
            }

            written += bytes;
        }

        sdesChunks.Clear();
        Array.Clear(sdesChunkArray);
        return written;
    }

    /// <summary>The items of a stream of a simulcast sender: the CNAME, its media identifier, and its rid or the rid it repairs.</summary>
    private RtcpSdesItem[] ItemsWithRid(byte[]? mid, byte[] rid, byte type)
    {
        if (!sdesItemsWithRid.TryGetValue((rid, type), out RtcpSdesItem[]? items) || (mid is not null && !mid.AsSpan().SequenceEqual(items[1].Utf8Value.Span)))
        {
            if (sdesItemsWithRid.Count >= 384)
            {
                sdesItemsWithRid.Clear();
            }

            var stream = new RtcpSdesItem { Type = type, Utf8Value = rid };
            var name = new RtcpSdesItem { Type = CnameItem, Utf8Value = cname };
            items = mid is { Length: > 0 and <= 255 } ? [name, new RtcpSdesItem { Type = MidItem, Utf8Value = mid }, stream] : [name, stream];
            sdesItemsWithRid[(rid, type)] = items;
        }

        return items;
    }

    /// <summary>The CNAME and media identifier items of a sender, made once for each media identifier it has had.</summary>
    private RtcpSdesItem[] ItemsWithMid(byte[] mid)
    {
        if (!sdesItemsWithMid.TryGetValue(mid, out RtcpSdesItem[]? items))
        {
            if (sdesItemsWithMid.Count >= 32)
            {
                sdesItemsWithMid.Clear();
            }

            items = [new RtcpSdesItem { Type = CnameItem, Utf8Value = cname }, new RtcpSdesItem { Type = MidItem, Utf8Value = mid }];
            sdesItemsWithMid[mid] = items;
        }

        return items;
    }

    /// <summary>Writes BYE packets (RFC 3550 section 6.6) naming the SSRCs that end, at most 31 per packet.</summary>
    private static int WriteBye(Span<byte> destination, RtpSender[] senders, uint reporterSsrc, uint[]? only, bool includeAllLocal)
    {
        var ssrcs = new List<uint>();
        if (only is not null)
        {
            ssrcs.AddRange(only);
        }

        if (includeAllLocal)
        {
            foreach (RtpSender sender in senders)
            {
                foreach (RtpSendStream stream in sender.Streams)
                {
                    ssrcs.Add(stream.Ssrc);

                    // RFC 4588 section 6.1: BYE packets are sent for both streams.
                    if (stream.RtxSsrc != 0)
                    {
                        ssrcs.Add(stream.RtxSsrc);
                    }
                }
            }

            if (ssrcs.Count == 0)
            {
                ssrcs.Add(reporterSsrc);
            }
        }

        int written = 0;
        for (int start = 0; start < ssrcs.Count; start += 31)
        {
            int count = Math.Min(31, ssrcs.Count - start);
            int length = 4 + (count * 4);
            if (destination.Length - written < length)
            {
                break;
            }

            Span<byte> packet = destination[written..];
            packet[0] = (byte)(0x80 | count);
            packet[1] = ByePacketType;
            BinaryPrimitives.WriteUInt16BigEndian(packet[2..], (ushort)count);
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(packet[(4 + (i * 4))..], ssrcs[start + i]);
            }

            written += length;
        }

        return written;
    }

    private sealed class RemoteSource(RtcpReceptionReporter reporter)
    {
        public RtcpReceptionReporter Reporter { get; } = reporter;

        public int ClockRate { get; set; }

        public long LastHeard { get; set; }

        public long LastRtp { get; set; }

        public bool HasSent { get; set; }
    }
}
