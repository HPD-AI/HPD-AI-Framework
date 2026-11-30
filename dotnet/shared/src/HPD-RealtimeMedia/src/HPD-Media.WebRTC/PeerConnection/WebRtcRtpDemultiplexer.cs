#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using Microsoft.Extensions.Logging;

namespace HPD.Media.WebRTC;

/// <summary>Where the demultiplexer delivers one transceiver's packets.</summary>
internal interface IWebRtcStreamTarget
{
    /// <summary>Gets the media identifier.</summary>
    string Mid { get; }

    /// <summary>Gets the SSRC this transceiver sends (and reports) with.</summary>
    uint LocalSsrc { get; }

    /// <summary>Gets a value indicating whether the negotiated direction receives.</summary>
    bool IsReceiving { get; }

    /// <summary>Gets a value indicating whether the negotiated direction sends.</summary>
    bool IsSending { get; }

    /// <summary>Gets a value indicating whether the transceiver receives this payload type.</summary>
    bool ReceivesPayloadType(byte payloadType);

    /// <summary>Delivers one plaintext RTP packet.</summary>
    void DeliverRtp(ReadOnlySpan<byte> packet);

    /// <summary>Delivers a plaintext RTCP compound of the packets about this transceiver.</summary>
    void DeliverRtcp(ReadOnlySpan<byte> compound);

    /// <summary>Handles a generic NACK about the SSRC this transceiver sends.</summary>
    void OnNack(in RtcpNackPacket nack);
}

/// <summary>How a <see cref="WebRtcPeerConnection"/> treats RTP whose SSRC nothing names yet.</summary>
public sealed record WebRtcUnknownSsrcOptions
{
    /// <summary>
    /// Gets how long a packet of an unknown SSRC is held for a description or mapping to name it, before it is dropped
    /// and counted. One second by default: RTP for a reused m-line may arrive before the answer that names its SSRC.
    /// </summary>
    public TimeSpan HoldTime { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets how many packets of unknown SSRCs are held at most, all SSRCs together; the oldest goes first. 64 by default.</summary>
    public int MaxHeldPackets { get; init; } = 64;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(HoldTime, TimeSpan.Zero, "options.UnknownSsrc.HoldTime");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(HoldTime, TimeSpan.FromMinutes(1), "options.UnknownSsrc.HoldTime");
        ArgumentOutOfRangeException.ThrowIfNegative(MaxHeldPackets, "options.UnknownSsrc.MaxHeldPackets");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxHeldPackets, 4096, "options.UnknownSsrc.MaxHeldPackets");
    }
}

/// <summary>
/// Routes the plaintext RTP and RTCP of a bundled transport to its transceivers (RFC 8843 section 9.2). RTP goes by
/// the <c>sdes:mid</c> header extension when it carries one, else by the SSRC table (the remote description's
/// <c>a=ssrc</c>, mappings from signaling, and SSRCs learned from earlier packets), else by payload type when exactly one
/// receiving transceiver could take it. Anything else is held for <see cref="WebRtcUnknownSsrcOptions.HoldTime"/> and
/// replayed in order once something names its SSRC, or dropped and counted.
/// </summary>
/// <remarks>
/// RTCP compounds are split per packet: a sender report goes to the transceiver receiving its sender SSRC, report blocks
/// and NACKs to the transceiver sending the reported SSRC, SDES and BYE by SSRC; each transceiver gets one compound of
/// the packets about it, in order. Thread-safe: one lock covers the tables, held packets, and delivery (delivery only
/// queues).
/// </remarks>
internal sealed class WebRtcRtpDemultiplexer : IDisposable
{
    private const int MaxTouchedTargets = 16;
    private const int MaxRtcpBytes = 1500;
    private const int MaxNackEntries = 64;
    private const int MaxLoggedSsrcs = 64;

    private readonly object gate = new();
    private readonly List<IWebRtcStreamTarget> targets = [];
    private readonly Dictionary<uint, SsrcRoute> ssrcs = [];
    private readonly HashSet<int> midExtensionIds = [];
    private readonly Queue<HeldPacket> held = new();
    private readonly HashSet<uint> loggedHeld = [];
    private readonly Dictionary<uint, int> droppedSinceSweep = [];
    private readonly WebRtcUnknownSsrcOptions options;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly Counter<long>? droppedCounter;
    private readonly long holdTicks;
    private readonly ITimer? sweeper;
    private readonly IWebRtcStreamTarget?[] touched = new IWebRtcStreamTarget?[MaxTouchedTargets];
    private readonly byte[][] assembled = new byte[MaxTouchedTargets][];
    private readonly int[] assembledLength = new int[MaxTouchedTargets];
    private readonly long[] lastAppended = new long[MaxTouchedTargets];
    private readonly RtcpNackEntry[] nackEntries = new RtcpNackEntry[MaxNackEntries];
    private long droppedUnknown;
    private long routedRtp;
    private long packetSerial;
    private bool disposed;

    public WebRtcRtpDemultiplexer(WebRtcUnknownSsrcOptions options, TimeProvider time, ILogger logger, Counter<long>? droppedCounter)
    {
        this.options = options;
        this.time = time;
        this.logger = logger;
        this.droppedCounter = droppedCounter;
        holdTicks = (long)(options.HoldTime.TotalSeconds * time.TimestampFrequency);
        for (int i = 0; i < assembled.Length; i++)
        {
            assembled[i] = new byte[MaxRtcpBytes];
        }

        if (options.MaxHeldPackets > 0)
        {
            TimeSpan period = TimeSpan.FromMilliseconds(Math.Clamp(options.HoldTime.TotalMilliseconds / 4, 10, 250));
            sweeper = time.CreateTimer(static state => ((WebRtcRtpDemultiplexer)state!).Sweep(), this, period, period);
        }
    }

    /// <summary>Gets the authenticated RTP packets dropped because nothing named their SSRC in time.</summary>
    public long DroppedUnknownPackets => Interlocked.Read(ref droppedUnknown);

    /// <summary>Gets the RTP packets routed to a transceiver.</summary>
    public long RoutedRtpPackets => Interlocked.Read(ref routedRtp);

    /// <summary>Gets the packets held now.</summary>
    public int HeldPackets
    {
        get
        {
            lock (gate)
            {
                return held.Count;
            }
        }
    }

    public void AddTarget(IWebRtcStreamTarget target)
    {
        lock (gate)
        {
            targets.Add(target);
        }
    }

    /// <summary>Removes a transceiver and every SSRC routed to it.</summary>
    public void RemoveTarget(IWebRtcStreamTarget target)
    {
        lock (gate)
        {
            targets.Remove(target);
            List<uint>? stale = null;
            foreach ((uint ssrc, SsrcRoute route) in ssrcs)
            {
                if (ReferenceEquals(route.Target, target))
                {
                    (stale ??= []).Add(ssrc);
                }
            }

            if (stale is not null)
            {
                foreach (uint ssrc in stale)
                {
                    ssrcs.Remove(ssrc);
                }
            }
        }
    }

    /// <summary>Sets the identifiers the remote side may send <c>sdes:mid</c> with.</summary>
    public void SetMidExtensionIds(IEnumerable<int> ids)
    {
        lock (gate)
        {
            midExtensionIds.Clear();
            foreach (int id in ids)
            {
                if (id > 0)
                {
                    midExtensionIds.Add(id);
                }
            }

            ReplayLocked();
        }
    }

    /// <summary>
    /// Replaces the SSRCs the remote description names (<c>a=ssrc</c> per m-line), then replays held packets that can now
    /// be routed. A later description or mapping wins over an earlier one for the same SSRC.
    /// </summary>
    public void SetDescriptionSsrcs(IReadOnlyList<(uint Ssrc, IWebRtcStreamTarget Target)> named)
    {
        lock (gate)
        {
            List<uint>? stale = null;
            foreach ((uint ssrc, SsrcRoute route) in ssrcs)
            {
                if (route.Source == SsrcSource.Description)
                {
                    (stale ??= []).Add(ssrc);
                }
            }

            if (stale is not null)
            {
                foreach (uint ssrc in stale)
                {
                    ssrcs.Remove(ssrc);
                }
            }

            foreach ((uint ssrc, IWebRtcStreamTarget target) in named)
            {
                ssrcs[ssrc] = new SsrcRoute(target, SsrcSource.Description);
            }

            ReplayLocked();
        }
    }

    /// <summary>Routes a remote SSRC to a transceiver, as signaling says (LiveKit's <c>mid_to_track_id</c>), and replays its held packets.</summary>
    public void MapSsrc(uint ssrc, IWebRtcStreamTarget target)
    {
        lock (gate)
        {
            ssrcs[ssrc] = new SsrcRoute(target, SsrcSource.Signaled);
            ReplayLocked();
        }
    }

    /// <summary>Gets the transceiver a remote SSRC is routed to, or null.</summary>
    public IWebRtcStreamTarget? FindRemote(uint ssrc)
    {
        lock (gate)
        {
            return ssrcs.TryGetValue(ssrc, out SsrcRoute route) ? route.Target : null;
        }
    }

    /// <summary>Re-examines held packets after a negotiation changed directions or payload types.</summary>
    public void Refresh()
    {
        lock (gate)
        {
            ReplayLocked();
        }
    }

    /// <summary>Routes one authenticated plaintext RTP packet, or holds it.</summary>
    public void RouteRtp(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 12)
        {
            return;
        }

        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            if (TryRouteLocked(packet, out IWebRtcStreamTarget? target))
            {
                if (target is not null)
                {
                    routedRtp++;
                    target.DeliverRtp(packet);
                }

                return;
            }

            HoldLocked(packet);
        }
    }

    /// <summary>Splits one plaintext RTCP compound and delivers each transceiver the packets about it.</summary>
    public void RouteRtcp(ReadOnlySpan<byte> compound)
    {
        if (RtcpPacketReader.TryReadCompound(compound, out RtcpCompoundPacketEnumerator packets) != RtcpPacketStatus.Success)
        {
            return;
        }

        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            int touchedCount = 0;
            while (packets.MoveNext())
            {
                ReadOnlySpan<byte> packet = packets.Current.Packet;
                packetSerial++;
                switch (packet[1])
                {
                    case 200:
                        // A sender report: its sender to the receiver of that SSRC, its blocks to the senders they report on.
                        if (packet.Length >= 28)
                        {
                            Add(ref touchedCount, FindRemoteLocked(BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4))), packet);
                            AddReportBlocks(ref touchedCount, packet, 28);
                        }

                        break;
                    case 201:
                        if (packet.Length >= 8)
                        {
                            AddReportBlocks(ref touchedCount, packet, 8);
                        }

                        break;
                    case 202:
                        var chunks = new RtcpSdesChunkEnumerator(packet);
                        while (chunks.MoveNext())
                        {
                            Add(ref touchedCount, FindRemoteLocked(chunks.Current.Ssrc), packet);
                        }

                        break;
                    case 203:
                        int count = packet[0] & 0x1F;
                        for (int i = 0; i < count && 8 + (i * 4) <= packet.Length; i++)
                        {
                            Add(ref touchedCount, FindRemoteLocked(BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4 + (i * 4), 4))), packet);
                        }

                        break;
                    case 205:
                        if ((packet[0] & 0x1F) == 1 && packet.Length >= 12 &&
                            FindLocalLocked(BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4))) is { IsSending: true } sender &&
                            RtcpFeedbackPacketReader.TryParseGenericNack(packet, nackEntries, out RtcpNackPacket nack) == RtcpPacketStatus.Success)
                        {
                            sender.OnNack(nack);
                        }

                        break;
                    case 206:
                        if (packet.Length >= 12)
                        {
                            Add(ref touchedCount, FindLocalLocked(BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4))), packet);
                        }

                        break;
                }
            }

            for (int i = 0; i < touchedCount; i++)
            {
                touched[i]!.DeliverRtcp(assembled[i].AsSpan(0, assembledLength[i]));
                touched[i] = null;
            }
        }
    }

    /// <summary>Drops held packets older than the hold time, counts them, and logs one line per SSRC.</summary>
    public void Sweep()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            long now = time.GetTimestamp();
            while (held.TryPeek(out HeldPacket oldest) && now - oldest.At >= holdTicks)
            {
                DropHeadLocked();
            }

            ReportDropsLocked();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            while (held.TryDequeue(out HeldPacket packet))
            {
                ArrayPool<byte>.Shared.Return(packet.Buffer);
            }
        }

        sweeper?.Dispose();
    }

    private bool TryRouteLocked(ReadOnlySpan<byte> packet, out IWebRtcStreamTarget? target)
    {
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4));

        // 1. The MID header extension names the m-line (RFC 8843 section 9.2); the SSRC is learned with it.
        foreach (int id in midExtensionIds)
        {
            if (RtpHeaderExtensionCodec.TryFind(packet, id, out ReadOnlySpan<byte> mid) && FindByMidLocked(mid) is { } named)
            {
                if (!ssrcs.TryGetValue(ssrc, out SsrcRoute existing) || !ReferenceEquals(existing.Target, named))
                {
                    ssrcs[ssrc] = new SsrcRoute(named, SsrcSource.Learned);
                }

                target = named.IsReceiving ? named : null;
                return true;
            }
        }

        // 2. The SSRC table: the remote description, signaling, and SSRCs learned before.
        if (ssrcs.TryGetValue(ssrc, out SsrcRoute route))
        {
            target = route.Target.IsReceiving ? route.Target : null;
            return true;
        }

        // 3. The payload type, when exactly one receiving transceiver takes it.
        byte payloadType = (byte)(packet[1] & 0x7F);
        IWebRtcStreamTarget? only = null;
        foreach (IWebRtcStreamTarget candidate in targets)
        {
            if (candidate.IsReceiving && candidate.ReceivesPayloadType(payloadType))
            {
                if (only is not null)
                {
                    target = null;
                    return false;
                }

                only = candidate;
            }
        }

        if (only is not null)
        {
            ssrcs[ssrc] = new SsrcRoute(only, SsrcSource.Learned);
            target = only;
            return true;
        }

        target = null;
        return false;
    }

    private void HoldLocked(ReadOnlySpan<byte> packet)
    {
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4));
        if (options.MaxHeldPackets == 0 || holdTicks == 0)
        {
            CountDropLocked(ssrc);
            return;
        }

        long now = time.GetTimestamp();
        while (held.TryPeek(out HeldPacket oldest) && now - oldest.At >= holdTicks)
        {
            DropHeadLocked();
        }

        if (held.Count >= options.MaxHeldPackets)
        {
            DropHeadLocked();
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(packet.Length);
        packet.CopyTo(buffer);
        held.Enqueue(new HeldPacket(buffer, packet.Length, ssrc, now));
        if (loggedHeld.Count < MaxLoggedSsrcs && loggedHeld.Add(ssrc))
        {
            WebRtcPeerConnectionLog.UnknownSsrcHeld(logger, ssrc, (byte)(packet[1] & 0x7F));
        }
    }

    private void DropHeadLocked()
    {
        HeldPacket dropped = held.Dequeue();
        ArrayPool<byte>.Shared.Return(dropped.Buffer);
        CountDropLocked(dropped.Ssrc);
    }

    private void CountDropLocked(uint ssrc)
    {
        droppedUnknown++;
        droppedCounter?.Add(1);
        if (droppedSinceSweep.Count < MaxLoggedSsrcs || droppedSinceSweep.ContainsKey(ssrc))
        {
            droppedSinceSweep[ssrc] = droppedSinceSweep.GetValueOrDefault(ssrc) + 1;
        }
    }

    private void ReportDropsLocked()
    {
        if (droppedSinceSweep.Count == 0)
        {
            return;
        }

        foreach ((uint ssrc, int count) in droppedSinceSweep)
        {
            WebRtcPeerConnectionLog.UnknownSsrcDropped(logger, ssrc, count);
        }

        droppedSinceSweep.Clear();
    }

    /// <summary>Delivers, in arrival order, every held packet that can now be routed; the rest stay held.</summary>
    private void ReplayLocked()
    {
        int count = held.Count;
        if (count == 0)
        {
            return;
        }

        uint lastSsrc = 0;
        string? lastMid = null;
        int replayed = 0;
        for (int i = 0; i < count; i++)
        {
            HeldPacket packet = held.Dequeue();
            ReadOnlySpan<byte> data = packet.Buffer.AsSpan(0, packet.Length);
            if (!TryRouteLocked(data, out IWebRtcStreamTarget? target))
            {
                held.Enqueue(packet);
                continue;
            }

            if (target is not null)
            {
                routedRtp++;
                target.DeliverRtp(data);
                if (lastMid is not null && (packet.Ssrc != lastSsrc || !string.Equals(lastMid, target.Mid, StringComparison.Ordinal)))
                {
                    WebRtcPeerConnectionLog.HeldReplayed(logger, lastSsrc, lastMid, replayed);
                    replayed = 0;
                }

                lastSsrc = packet.Ssrc;
                lastMid = target.Mid;
                replayed++;
            }

            loggedHeld.Remove(packet.Ssrc);
            ArrayPool<byte>.Shared.Return(packet.Buffer);
        }

        if (lastMid is not null && replayed > 0)
        {
            WebRtcPeerConnectionLog.HeldReplayed(logger, lastSsrc, lastMid, replayed);
        }
    }

    private void AddReportBlocks(ref int touchedCount, ReadOnlySpan<byte> packet, int firstBlock)
    {
        int blocks = packet[0] & 0x1F;
        for (int i = 0; i < blocks && firstBlock + ((i + 1) * 24) <= packet.Length; i++)
        {
            uint reported = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(firstBlock + (i * 24), 4));
            if (FindLocalLocked(reported) is { IsSending: true } sender)
            {
                Add(ref touchedCount, sender, packet);
            }
        }
    }

    /// <summary>Appends one RTCP packet to a transceiver's compound, once even when the packet names the transceiver twice.</summary>
    private void Add(ref int touchedCount, IWebRtcStreamTarget? target, ReadOnlySpan<byte> packet)
    {
        if (target is null)
        {
            return;
        }

        int index = -1;
        for (int i = 0; i < touchedCount; i++)
        {
            if (ReferenceEquals(touched[i], target))
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            if (touchedCount == MaxTouchedTargets)
            {
                return;
            }

            index = touchedCount++;
            touched[index] = target;
            assembledLength[index] = 0;
            lastAppended[index] = 0;
        }

        if (lastAppended[index] == packetSerial || assembledLength[index] + packet.Length > MaxRtcpBytes)
        {
            return;
        }

        packet.CopyTo(assembled[index].AsSpan(assembledLength[index]));
        assembledLength[index] += packet.Length;
        lastAppended[index] = packetSerial;
    }

    private IWebRtcStreamTarget? FindRemoteLocked(uint ssrc) =>
        ssrcs.TryGetValue(ssrc, out SsrcRoute route) && route.Target.IsReceiving ? route.Target : null;

    private IWebRtcStreamTarget? FindLocalLocked(uint ssrc)
    {
        foreach (IWebRtcStreamTarget target in targets)
        {
            if (target.LocalSsrc == ssrc)
            {
                return target;
            }
        }

        return null;
    }

    private IWebRtcStreamTarget? FindByMidLocked(ReadOnlySpan<byte> mid)
    {
        foreach (IWebRtcStreamTarget target in targets)
        {
            if (mid.Length == target.Mid.Length && AsciiEquals(mid, target.Mid))
            {
                return target;
            }
        }

        return null;
    }

    private static bool AsciiEquals(ReadOnlySpan<byte> bytes, string text)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != text[i])
            {
                return false;
            }
        }

        return true;
    }

    private enum SsrcSource
    {
        Description,
        Signaled,
        Learned
    }

    private readonly record struct SsrcRoute(IWebRtcStreamTarget Target, SsrcSource Source);

    private readonly record struct HeldPacket(byte[] Buffer, int Length, uint Ssrc, long At);
}
