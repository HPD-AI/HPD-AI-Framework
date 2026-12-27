#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace HPD.Media.RtpTransport;

/// <summary>Where the demultiplexer delivers a routed packet.</summary>
internal interface IRtpDeliverySink
{
    /// <summary>Delivers one authenticated plaintext RTP packet to a receiver; <paramref name="recovered"/> says RTX recovered it (design section 3.6).</summary>
    void Deliver(RtpReceiver target, ReadOnlySpan<byte> packet, in RtpWireView view, in RtpReceivedExtensions extensions, DateTimeOffset arrival, bool recovered);

    /// <summary>Tells a receiver that a packet of its stream was dropped before decoding: only its header reaches the reader.</summary>
    void DeliverSkipped(RtpReceiver target, in RtpWireView view, DateTimeOffset arrival);
}

/// <summary>What <see cref="RtpDemultiplexer.RouteRtp"/> did with a packet.</summary>
internal enum RtpRouteOutcome
{
    /// <summary>Delivered to a receiver.</summary>
    Delivered,

    /// <summary>Held until something names its SSRC.</summary>
    Held,

    /// <summary>Discarded: the media identifier names no section, or the SSRC's section does not take the payload type (RFC 9143 section 9.2).</summary>
    DiscardedNotForDecoding,

    /// <summary>Discarded: the receiver's negotiated direction does not receive.</summary>
    DiscardedNotReceiving
}

/// <summary>
/// Routes the authenticated plaintext RTP of a bundled transport to its receivers, following RFC 9143 section 9.2 in order:
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>A packet whose <c>sdes:mid</c> header extension names no section is discarded.</item>
/// <item>A packet whose media identifier names a section binds its SSRC to it, unless the packet's extended sequence number is not greater than that of the last identifier update for the SSRC (RFC 7941 section 4.2.6).</item>
/// <item>The SSRC table (the remote description's <c>a=ssrc</c>, mappings from signaling, and SSRCs learned from earlier packets): a known SSRC whose payload type its section does not take is discarded.</item>
/// <item>A payload type that exactly one receiving section takes.</item>
/// <item>Otherwise the packet is held for <see cref="RtpUnknownSsrcOptions.HoldTime"/> and replayed in order once something names its SSRC, or dropped and counted.</item>
/// </list>
/// <para>Thread-safe: one lock covers the tables, the held packets, and delivery (delivery only queues).</para>
/// </remarks>
internal sealed class RtpDemultiplexer : IDisposable
{
    private const int MaxLoggedSsrcs = 64;

    private readonly object gate = new();
    private readonly List<RtpReceiver> receivers = [];
    private readonly Dictionary<uint, SsrcRoute> ssrcs = [];
    private readonly Queue<HeldPacket> held = new();
    private readonly HashSet<uint> loggedHeld = [];
    private readonly Dictionary<uint, int> droppedSinceSweep = [];
    private readonly List<(uint Ssrc, long Due)> pendingRemovals = [];
    private readonly RtpUnknownSsrcOptions options;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly Counter<long>? droppedCounter;
    private readonly IRtpDeliverySink sink;
    private readonly long holdTicks;
    private readonly long byeDelayTicks;
    private readonly ITimer? sweeper;
    private RtpHeaderExtensionMap extensionMap = RtpHeaderExtensionMap.Empty;
    private long droppedUnknown;
    private bool disposed;

    public RtpDemultiplexer(RtpUnknownSsrcOptions options, TimeProvider time, ILogger logger, Counter<long>? droppedCounter, IRtpDeliverySink sink)
    {
        this.options = options;
        this.time = time;
        this.logger = logger;
        this.droppedCounter = droppedCounter;
        this.sink = sink;
        holdTicks = (long)(options.HoldTime.TotalSeconds * time.TimestampFrequency);
        byeDelayTicks = (long)(RtpTransportLimits.ByeStragglerDelay.TotalSeconds * time.TimestampFrequency);
        TimeSpan period = TimeSpan.FromMilliseconds(Math.Clamp(Math.Min(options.HoldTime.TotalMilliseconds, RtpTransportLimits.ByeStragglerDelay.TotalMilliseconds) / 4, 10, 250));
        sweeper = time.CreateTimer(static state => ((RtpDemultiplexer)state!).Sweep(), this, period, period);
    }

    /// <summary>Gets the authenticated RTP packets dropped because nothing named their SSRC in time.</summary>
    public long DroppedUnknownPackets => Interlocked.Read(ref droppedUnknown);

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

    /// <summary>Gets the number of SSRC routes.</summary>
    public int RouteCount
    {
        get
        {
            lock (gate)
            {
                return ssrcs.Count;
            }
        }
    }

    public void AddReceiver(RtpReceiver receiver)
    {
        lock (gate)
        {
            receivers.Add(receiver);
        }
    }

    /// <summary>Removes a receiver and every SSRC routed to it.</summary>
    public void RemoveReceiver(RtpReceiver receiver)
    {
        lock (gate)
        {
            receivers.Remove(receiver);
            List<uint>? stale = null;
            foreach ((uint ssrc, SsrcRoute route) in ssrcs)
            {
                if (ReferenceEquals(route.Receiver, receiver))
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

    /// <summary>
    /// Sets the extension map, which says how the remote side writes <c>sdes:mid</c>; held packets are read with it when they
    /// are replayed. Held packets that can now be routed are delivered.
    /// </summary>
    public void SetExtensionMap(RtpHeaderExtensionMap map)
    {
        lock (gate)
        {
            extensionMap = map;
            ReplayLocked();
        }
    }

    /// <summary>
    /// Replaces the SSRCs the remote description names (<c>a=ssrc</c> per section), then replays held packets that can now
    /// be routed. A later description or mapping wins over an earlier one for the same SSRC.
    /// </summary>
    public void SetDescriptionSsrcs(IReadOnlyList<(uint Ssrc, RtpReceiver Receiver)> named)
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

            foreach ((uint ssrc, RtpReceiver receiver) in named)
            {
                ssrcs[ssrc] = new SsrcRoute(receiver, SsrcSource.Description);
            }

            ReplayLocked();
        }
    }

    /// <summary>Routes a remote SSRC to a receiver, as signaling says (LiveKit's <c>mid_to_track_id</c>), and replays its held packets.</summary>
    public void MapSsrc(uint ssrc, RtpReceiver receiver)
    {
        lock (gate)
        {
            ssrcs[ssrc] = new SsrcRoute(receiver, SsrcSource.Signaled);
            ReplayLocked();
        }
    }

    /// <summary>Gets the receiver a remote SSRC is routed to, or null.</summary>
    public RtpReceiver? FindRemote(uint ssrc)
    {
        lock (gate)
        {
            return ssrcs.TryGetValue(ssrc, out SsrcRoute? route) ? route.Receiver : null;
        }
    }

    /// <summary>Gets the SSRCs routed to a receiver.</summary>
    public uint[] GetSsrcs(RtpReceiver receiver)
    {
        lock (gate)
        {
            List<uint> result = [];
            foreach ((uint ssrc, SsrcRoute route) in ssrcs)
            {
                if (ReferenceEquals(route.Receiver, receiver))
                {
                    result.Add(ssrc);
                }
            }

            result.Sort();
            return [.. result];
        }
    }

    /// <summary>Copies the SSRCs routed to a receiver into <paramref name="destination"/> without allocating.</summary>
    /// <returns>The number of SSRCs the receiver has, which may exceed the room: only the first <c>destination.Length</c> were copied.</returns>
    public int CopySsrcs(RtpReceiver receiver, Span<uint> destination)
    {
        int count = 0;
        lock (gate)
        {
            foreach ((uint ssrc, SsrcRoute route) in ssrcs)
            {
                if (ReferenceEquals(route.Receiver, receiver))
                {
                    if (count < destination.Length)
                    {
                        destination[count] = ssrc;
                    }

                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>Re-examines held packets after a negotiation changed directions or payload types.</summary>
    public void Refresh()
    {
        lock (gate)
        {
            ReplayLocked();
        }
    }

    /// <summary>
    /// Binds an SSRC to the section an RTCP SDES <c>MID</c> item names (RFC 9143 section 9.2), unless a packet's header
    /// extension already did: the identifier an RTP packet carries is at least as current as the one an SDES item reports.
    /// </summary>
    public void OnSdesMid(uint ssrc, ReadOnlySpan<byte> mid)
    {
        lock (gate)
        {
            if (disposed || FindByMidLocked(mid) is not { } receiver)
            {
                return;
            }

            if (ssrcs.TryGetValue(ssrc, out SsrcRoute? route) && (route.Source is SsrcSource.MidExtension or SsrcSource.Signaled || ReferenceEquals(route.Receiver, receiver)))
            {
                return;
            }

            ssrcs[ssrc] = new SsrcRoute(receiver, SsrcSource.SdesMid);
            ReplayLocked();
        }
    }

    /// <summary>
    /// Notes that an SSRC said goodbye (RFC 3550 section 6.3.4): its learned route is removed after the straggler delay
    /// (RFC 9143 section 9.2, RFC 3550 section 6.2.1).
    /// </summary>
    public void OnBye(uint ssrc)
    {
        lock (gate)
        {
            if (disposed || !ssrcs.TryGetValue(ssrc, out SsrcRoute? route) || route.Source is SsrcSource.Description or SsrcSource.Signaled)
            {
                return;
            }

            pendingRemovals.RemoveAll(entry => entry.Ssrc == ssrc);
            pendingRemovals.Add((ssrc, time.GetTimestamp() + byeDelayTicks));
        }
    }

    /// <summary>Routes one authenticated plaintext RTP packet, or holds it.</summary>
    /// <param name="packet">The packet.</param>
    /// <param name="view">Its layout.</param>
    /// <param name="extensions">What its extension block held.</param>
    /// <param name="arrival">When it arrived.</param>
    /// <param name="recovered">Whether RTX recovered it: the receiver marks the packet (<see cref="RtpIncomingPacket.IsRecovered"/>).</param>
    /// <param name="routedTo">The receiver the SSRC belongs to when the packet was delivered or skipped for its payload type, else null.</param>
    public RtpRouteOutcome RouteRtp(ReadOnlySpan<byte> packet, in RtpWireView view, in RtpReceivedExtensions extensions, DateTimeOffset arrival, bool recovered, out RtpReceiver? routedTo)
    {
        routedTo = null;
        lock (gate)
        {
            if (disposed)
            {
                return RtpRouteOutcome.DiscardedNotForDecoding;
            }

            RouteVerdict verdict = TryRouteLocked(packet, view, extensions.Mid, out RtpReceiver? target);
            if (verdict == RouteVerdict.Held)
            {
                HoldLocked(packet, view, arrival, recovered);
                return RtpRouteOutcome.Held;
            }

            routedTo = target;

            if (verdict == RouteVerdict.Discard)
            {
                if (target is not null)
                {
                    // The payload type is not the section's: the data is dropped, and its reader hears the sequence number was skipped.
                    sink.DeliverSkipped(target, view, arrival);
                }

                return RtpRouteOutcome.DiscardedNotForDecoding;
            }

            if (target is null)
            {
                return RtpRouteOutcome.DiscardedNotReceiving;
            }

            sink.Deliver(target, packet, view, extensions, arrival, recovered);
            return RtpRouteOutcome.Delivered;
        }
    }

    /// <summary>Drops held packets older than the hold time, counts them, logs one line per SSRC, and removes routes of SSRCs that said goodbye.</summary>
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
            for (int i = pendingRemovals.Count - 1; i >= 0; i--)
            {
                if (now >= pendingRemovals[i].Due)
                {
                    if (ssrcs.TryGetValue(pendingRemovals[i].Ssrc, out SsrcRoute? route) && route.Source is not (SsrcSource.Description or SsrcSource.Signaled))
                    {
                        ssrcs.Remove(pendingRemovals[i].Ssrc);
                    }

                    pendingRemovals.RemoveAt(i);
                }
            }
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

    /// <summary>Gets the extended sequence number nearest to <paramref name="highest"/> for a 16-bit sequence number (RFC 3550 appendix A.1).</summary>
    internal static long Extend(long highest, ushort sequenceNumber)
    {
        long candidate = (highest & ~0xFFFFL) | sequenceNumber;
        if (candidate - highest > 0x8000)
        {
            candidate -= 0x10000;
        }
        else if (highest - candidate > 0x8000)
        {
            candidate += 0x10000;
        }

        return candidate;
    }

    private RouteVerdict TryRouteLocked(ReadOnlySpan<byte> packet, in RtpWireView view, ReadOnlySpan<byte> mid, out RtpReceiver? target)
    {
        target = null;
        uint ssrc = view.Ssrc;

        // 1 and 2. The MID header extension names the section (RFC 9143 section 9.2).
        if (!mid.IsEmpty)
        {
            if (FindByMidLocked(mid) is not { } named)
            {
                return RouteVerdict.Discard;
            }

            if (!ssrcs.TryGetValue(ssrc, out SsrcRoute? existing))
            {
                var created = new SsrcRoute(named, SsrcSource.MidExtension);
                created.MidUpdateExtended = created.Observe(view.SequenceNumber);
                ssrcs[ssrc] = created;
            }
            else
            {
                long extended = existing.Observe(view.SequenceNumber);
                if (extended > existing.MidUpdateExtended)
                {
                    // RFC 9143 section 9.2 and RFC 7941 section 4.2.6: only a packet newer than the last change updates the mapping.
                    existing.MidUpdateExtended = extended;
                    if (!ReferenceEquals(existing.Receiver, named))
                    {
                        existing.Receiver = named;
                        existing.Source = SsrcSource.MidExtension;
                    }
                }
            }
        }

        // 3. The SSRC table.
        if (ssrcs.TryGetValue(ssrc, out SsrcRoute? route))
        {
            route.Observe(view.SequenceNumber);
            if (!route.Receiver.ReceivesPayloadType(view.PayloadType))
            {
                // RFC 9143 section 9.2: the stream is not decoded, and the payload data is discarded. The owner hears of the skip.
                target = route.Receiver;
                return RouteVerdict.Discard;
            }

            target = route.Receiver.CanReceive ? route.Receiver : null;
            return RouteVerdict.Routed;
        }

        // 4. The payload type, when exactly one receiving section takes it.
        RtpReceiver? only = null;
        foreach (RtpReceiver candidate in receivers)
        {
            if (candidate.CanReceive && candidate.ReceivesPayloadType(view.PayloadType))
            {
                if (only is not null)
                {
                    return RouteVerdict.Held;
                }

                only = candidate;
            }
        }

        if (only is not null)
        {
            var learned = new SsrcRoute(only, SsrcSource.Learned);
            learned.Observe(view.SequenceNumber);
            ssrcs[ssrc] = learned;
            target = only;
            return RouteVerdict.Routed;
        }

        // 5. Held.
        return RouteVerdict.Held;
    }

    private void HoldLocked(ReadOnlySpan<byte> packet, in RtpWireView view, DateTimeOffset arrival, bool recovered)
    {
        uint ssrc = view.Ssrc;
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
        held.Enqueue(new HeldPacket(buffer, packet.Length, ssrc, now, arrival, recovered));
        if (loggedHeld.Count < MaxLoggedSsrcs && loggedHeld.Add(ssrc))
        {
            RtpTransportLog.UnknownSsrcHeld(logger, ssrc, view.PayloadType);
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
            RtpTransportLog.UnknownSsrcDropped(logger, ssrc, count);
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
            if (!RtpWire.TryParse(data, out RtpWireView view))
            {
                ArrayPool<byte>.Shared.Return(packet.Buffer);
                continue;
            }

            RtpReceivedExtensions extensions = RtpHeaderExtensionReader.Read(extensionMap, data, view);
            RouteVerdict verdict = TryRouteLocked(data, view, extensions.Mid, out RtpReceiver? target);
            if (verdict == RouteVerdict.Held)
            {
                held.Enqueue(packet);
                continue;
            }

            if (verdict == RouteVerdict.Routed && target is not null)
            {
                sink.Deliver(target, data, view, extensions, packet.Arrival, packet.Recovered);
                string mid = target.Mid ?? string.Empty;
                if (lastMid is not null && (packet.Ssrc != lastSsrc || !string.Equals(lastMid, mid, StringComparison.Ordinal)))
                {
                    RtpTransportLog.HeldReplayed(logger, lastSsrc, lastMid, replayed);
                    replayed = 0;
                }

                lastSsrc = packet.Ssrc;
                lastMid = mid;
                replayed++;
            }

            loggedHeld.Remove(packet.Ssrc);
            ArrayPool<byte>.Shared.Return(packet.Buffer);
        }

        if (lastMid is not null && replayed > 0)
        {
            RtpTransportLog.HeldReplayed(logger, lastSsrc, lastMid, replayed);
        }
    }

    private RtpReceiver? FindByMidLocked(ReadOnlySpan<byte> mid)
    {
        foreach (RtpReceiver receiver in receivers)
        {
            byte[] bytes = receiver.MidBytes;
            if (bytes.Length > 0 && mid.SequenceEqual(bytes))
            {
                return receiver;
            }
        }

        return null;
    }

    private enum RouteVerdict
    {
        Routed,
        Held,
        Discard
    }

    private enum SsrcSource
    {
        Description,
        Signaled,
        Learned,
        MidExtension,
        SdesMid
    }

    private sealed class SsrcRoute(RtpReceiver receiver, SsrcSource source)
    {
        public RtpReceiver Receiver { get; set; } = receiver;

        public SsrcSource Source { get; set; } = source;

        /// <summary>Gets the highest extended sequence number seen for the SSRC.</summary>
        public long HighestExtended { get; private set; }

        /// <summary>Counts a packet's sequence number and returns its extended value, nearest to the highest seen (RFC 3550 appendix A.1).</summary>
        public long Observe(ushort sequenceNumber)
        {
            if (!seen)
            {
                seen = true;
                HighestExtended = sequenceNumber;
                return HighestExtended;
            }

            long extended = Extend(HighestExtended, sequenceNumber);
            if (extended > HighestExtended)
            {
                HighestExtended = extended;
            }

            return extended;
        }

        private bool seen;

        /// <summary>Gets or sets the extended sequence number of the packet that last updated the media identifier binding.</summary>
        public long MidUpdateExtended { get; set; } = long.MinValue;
    }

    private readonly record struct HeldPacket(byte[] Buffer, int Length, uint Ssrc, long At, DateTimeOffset Arrival, bool Recovered);
}
