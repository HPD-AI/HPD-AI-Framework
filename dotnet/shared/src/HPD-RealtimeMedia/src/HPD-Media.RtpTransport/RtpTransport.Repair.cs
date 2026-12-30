#nullable enable

using System.Buffers.Binary;
using HPD.Media.Rtcp;
using HPD.Media.Rtp.Repair;
using Microsoft.Extensions.Logging;

namespace HPD.Media.RtpTransport;

public sealed partial class RtpTransport
{
    /// <summary>The most RTX SSRCs the receive path learns an association for (the transport's source limit).</summary>
    private const int MaxLearnedRtx = RtpTransportLimits.MaxRemoteSources;

    /// <summary>The most CNAMEs the receive path keeps, for associating RTX streams by CNAME (RFC 4588 section 5.3).</summary>
    private const int MaxKnownCnames = 128;

    private readonly Dictionary<uint, (uint MediaSsrc, RtpReceiver Receiver)> learnedRtx = [];
    private readonly Dictionary<uint, byte[]> cnames = [];
    private RtpRetransmissionBudget? retransmissionBudget;
    private long rtxReceived;
    private long paddingReceived;
    private long rtxDropped;
    private int rtxDroppedLogged;
    private uint collidingRtxSsrc;
    private RtpCoalescedWorkItem? rtxCollisionSignal;

    /// <summary>Whether <paramref name="ssrc"/> is the RTX SSRC of one of our senders.</summary>
    internal bool IsOurRtxSsrc(uint ssrc)
    {
        foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
        {
            foreach (RtpSendStream stream in sender.Streams)
            {
                if (stream.RtxSsrc == ssrc && ssrc != 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private RtpCoalescedWorkItem RtxCollisionSignal => Volatile.Read(ref rtxCollisionSignal) ?? InitializeCollisionSignal();

    private RtpCoalescedWorkItem InitializeCollisionSignal()
    {
        Interlocked.CompareExchange(ref rtxCollisionSignal, new RtpCoalescedWorkItem(ResolveRtxCollision), null);
        return rtxCollisionSignal!;
    }

    private void ResolveRtxCollision(int unused)
    {
        uint ssrc = Interlocked.Exchange(ref collidingRtxSsrc, 0);
        if (ssrc == 0 || Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        foreach (RtpSender sender in Volatile.Read(ref senderSnapshot))
        {
            foreach (RtpSendStream stream in sender.Streams)
            {
                if (stream.RtxSsrc == ssrc)
                {
                    ReplaceRtxSsrc(stream);
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Reserves the SSRC of the RTX stream (RFC 4588 section 4) of each encoding of a sender before RTX is negotiated, so the description that
    /// negotiates it can already name them (<see cref="RtpEncodingParameters.RtxSsrc"/>; <c>a=ssrc-group:FID</c>, RFC 5576 section 4.2). They are
    /// drawn here, unique among every SSRC of the transport, and take part in the collision rules from now on, as the RTX SSRCs of an applied sender
    /// do (<see cref="RtpTransport.Apply"/> keeps them when it negotiates RTX for the sender, and drops them when it does not). An encoding that has
    /// one keeps it.
    /// </summary>
    /// <param name="sender">A sender of this transport.</param>
    /// <exception cref="ArgumentException">The sender does not belong to this transport.</exception>
    public void ReserveRtxSsrc(RtpSender sender)
    {
        ArgumentNullException.ThrowIfNull(sender);
        lock (gate)
        {
            if (!senders.Contains(sender))
            {
                throw new ArgumentException("The sender does not belong to this transport.", nameof(sender));
            }

            foreach (RtpSendStream stream in sender.Streams)
            {
                if (stream.RtxSsrc == 0)
                {
                    sender.ReserveRtx(stream, NewSsrcLocked());
                }
            }
        }
    }

    /// <summary>
    /// Moves an encoding's RTX stream to a new SSRC, as an SSRC collision of the RTX stream asks (RFC 4588 section 4, SSRC multiplexing): the colliding
    /// stream ends with a BYE and takes a new SSRC; the media stream is untouched and no BYE is sent for it. The signaling that names the SSRC
    /// (<c>a=ssrc-group:FID</c>) is the caller's to update.
    /// </summary>
    /// <param name="stream">The encoding's stream.</param>
    /// <returns>The new RTX SSRC, or 0 when the encoding has no RTX stream.</returns>
    internal uint ReplaceRtxSsrc(RtpSendStream stream)
    {
        uint old;
        uint next;
        bool sent;
        lock (gate)
        {
            if (!senders.Contains(stream.Sender) || stream.RtxSsrc == 0)
            {
                return 0;
            }

            old = stream.RtxSsrc;
            sent = stream.RtxHasQueuedOrSent;
            next = NewSsrcLocked();
            stream.SwitchRtxSsrc(next);
            if (sent && Volatile.Read(ref closing) == 0)
            {
                scheduler.SendByeFor([old]);
            }
        }

        RtpTransportLog.RtxSsrcCollision(logger, old, next);
        return next;
    }

    /// <summary>
    /// Takes <paramref name="bytes"/> from the retransmission budget: <c>target x 500 ms</c> over a sliding 500 ms window. The lock behind it is a leaf.
    /// </summary>
    /// <param name="bytes">The size of the resend.</param>
    /// <param name="now">The time, in timestamp ticks.</param>
    /// <returns>False when the window has no room: the request counts as skipped.</returns>
    internal bool TryUseRetransmissionBudget(int bytes, long now)
    {
        RtpRetransmissionBudget budget = Volatile.Read(ref retransmissionBudget) ?? InitializeBudget();
        return budget.TryUse(bytes, now, RetransmissionTargetBitrate);
    }

    internal void ResetRetransmissionBudget() => Volatile.Read(ref retransmissionBudget)?.Reset();

    private RtpRetransmissionBudget InitializeBudget()
    {
        Interlocked.CompareExchange(ref retransmissionBudget, new RtpRetransmissionBudget(time.TimestampFrequency), null);
        return retransmissionBudget!;
    }

    /// <summary>Gets a value indicating whether the peer shows it hears our RTCP: a round trip measured from our sender reports or our RRTR (RFC 5506 section 4.2.1).</summary>
    internal bool PeerHearsOurRtcp
    {
        get
        {
            long now = time.GetTimestamp();
            return Fresh(Volatile.Read(ref sampleSr), Volatile.Read(ref sampleSrAt), now, out _) ||
                Fresh(Volatile.Read(ref sampleXr), Volatile.Read(ref sampleXrAt), now, out _);
        }
    }

    /// <summary>Logs a callback of the transport's user that threw, once per call; the transport carries on.</summary>
    internal void OnCallbackFailed(string callback, Exception exception) => RtpTransportLog.CallbackFailed(logger, callback, exception.GetType().Name);

    // Key frame requests ----------------------------------------------------------------------------------------

    // A key frame is asked of media streams only. An RTX stream routes to the same receiver but has no key frames of its own (RFC 4588 section 4), and
    // an indication that names it would take the one early packet that the media stream's indication needs.
    private uint[] MediaSsrcsOf(RtpReceiver receiver)
    {
        uint[] all = demultiplexer.GetSsrcs(receiver);
        lock (receiveGate)
        {
            all = Array.FindAll(all, ssrc => !IsRtxSsrcLocked(ssrc));
        }

        return all.Length <= RtpReceiveFeedback.MaximumKeyFrameTargets ? all : all[..RtpReceiveFeedback.MaximumKeyFrameTargets];
    }

    internal bool RequestPictureLoss(RtpReceiver receiver)
    {
        if (Volatile.Read(ref disposed) != 0 || !receiver.CanReceive || !receiver.RequestsPictureLoss)
        {
            return false;
        }

        uint[] ssrcs = MediaSsrcsOf(receiver);
        return ssrcs.Length > 0 && receiveFeedback.RequestPictureLoss(receiver, ssrcs);
    }

    internal bool RequestFullIntra(RtpReceiver receiver)
    {
        if (Volatile.Read(ref disposed) != 0 || !receiver.CanReceive || !receiver.RequestsFullIntra)
        {
            return false;
        }

        uint[] ssrcs = MediaSsrcsOf(receiver);
        return ssrcs.Length > 0 && receiveFeedback.RequestFullIntra(receiver, ssrcs);
    }

    internal void StopRepairBefore(RtpReceiver receiver, uint ssrc, ushort sequenceNumber)
    {
        if (Volatile.Read(ref disposed) == 0)
        {
            receiveFeedback.StopRepairBefore(receiver, ssrc, sequenceNumber);
        }
    }

    internal void KeyFrameReceived(RtpReceiver receiver)
    {
        if (Volatile.Read(ref disposed) == 0)
        {
            receiveFeedback.KeyFrameReceived(receiver);
        }
    }

    // RTX receive -----------------------------------------------------------------------------------------------

    /// <summary>Whether <paramref name="ssrc"/> is an RTX SSRC: the description paired it, or the receive path learned its association.</summary>
    private bool IsRtxSsrcLocked(uint ssrc) => Volatile.Read(ref rtxMap).IsRtxSsrc(ssrc) || (learnedRtx.Count > 0 && learnedRtx.ContainsKey(ssrc));

    /// <summary>
    /// The SSRC of the RTX stream of a media SSRC when the description or the receive path knows it, else 0. Reads state of the receive path: the caller
    /// is on it, under the receive gate.
    /// </summary>
    internal uint RtxSsrcOfLocked(uint mediaSsrc)
    {
        uint signaled = Volatile.Read(ref rtxMap).RtxSsrcOf(mediaSsrc);
        if (signaled != 0 || learnedRtx.Count == 0)
        {
            return signaled;
        }

        foreach ((uint rtx, (uint media, RtpReceiver _)) in learnedRtx)
        {
            if (media == mediaSsrc)
            {
                return rtx;
            }
        }

        return 0;
    }

    /// <summary>
    /// Handles one authenticated packet of an RTX stream (RFC 4588, design section 3.6) before the demultiplexer: padding is recorded and not
    /// delivered, a packet whose original is known is restored in place and routed as a recovered packet, anything else is dropped and counted.
    /// </summary>
    private void HandleRtxLocked(Span<byte> datagram, int clearLength, in RtpWireView view, bool payloadKnown, in RtpPayloadInfo info, long now)
    {
        Interlocked.Increment(ref rtxReceived);
        metrics.RtxReceived.Add(1);
        if (view.PayloadLength == 0)
        {
            // RFC 4588 section 4: padding on the RTX stream. It has no OSN and no original; it counted for feedback and the report block already.
            Interlocked.Increment(ref paddingReceived);
            return;
        }

        if (view.PayloadLength == 1 || !payloadKnown || !info.IsRtx)
        {
            // One byte cannot hold the OSN; a packet of an RTX SSRC with no RTX payload type has no apt to restore.
            DropRtx();
            return;
        }

        ushort osn = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(view.PayloadOffset, 2));
        if (!TryAssociateRtxLocked(view.Ssrc, view.PayloadType, osn, out uint mediaSsrc, out RtpReceiver? owner))
        {
            DropRtx();
            return;
        }

        var mapping = new RtpRtxRepairMapping
        {
            MediaSsrc = mediaSsrc,
            RtxSsrc = view.Ssrc,
            MediaPayloadType = info.AssociatedPayloadType,
            RtxPayloadType = view.PayloadType
        };
        if (RtpRtxRepairer.TryRepairInPlace(datagram[..clearLength], mapping, out int offset, out int length, out ushort restoredSequence) != RtpRepairStatus.Success)
        {
            DropRtx();
            return;
        }

        if (receiveFeedback.OnRecoveredPacket(mediaSsrc, restoredSequence, now))
        {
            // The original arrived, or an earlier RTX of it: the recovered packet is a duplicate and is dropped without concealment (design section 3.6).
            owner?.CountRecoveredDuplicate();
            DropRtx();
            return;
        }

        Span<byte> media = datagram.Slice(offset, length);
        if (!RtpWire.TryParse(media, out RtpWireView restored))
        {
            DropRtx();
            return;
        }

        scheduler.OnRecoveredPacket(mediaSsrc);
        RtpReceivedExtensions extensions = RtpHeaderExtensionReader.Read(ExtensionMap, media, restored);
        RtpRouteOutcome outcome = demultiplexer.RouteRtp(media, restored, extensions, time.GetUtcNow(), recovered: true, out _);
        if (outcome is RtpRouteOutcome.DiscardedNotForDecoding or RtpRouteOutcome.DiscardedNotReceiving)
        {
            Interlocked.Increment(ref droppedRtp);
        }
    }

    private void DropRtx()
    {
        Interlocked.Increment(ref rtxDropped);
        if (Interlocked.Exchange(ref rtxDroppedLogged, 1) == 0)
        {
            RtpTransportLog.RtxPacketDropped(logger);
        }
    }

    /// <summary>
    /// Finds the media SSRC an RTX packet repairs (design section 3.6), in the order of RFC 4588 section 5.3 and RFC 9143 section 9.2: the pair the
    /// description signaled (<c>a=ssrc-group:FID</c>), an association learned before, the RTX payload type of exactly one section that has exactly one
    /// media source left without an RTX stream, and last the same CNAME plus an outstanding request for the OSN. Learns what it finds.
    /// </summary>
    private bool TryAssociateRtxLocked(uint rtxSsrc, byte rtxPayloadType, ushort osn, out uint mediaSsrc, out RtpReceiver? owner)
    {
        RtpRtxMap map = Volatile.Read(ref rtxMap);
        if (map.TryGetSource(rtxSsrc, out mediaSsrc, out RtpReceiver? signaled))
        {
            owner = signaled;
            return true;
        }

        if (learnedRtx.TryGetValue(rtxSsrc, out (uint MediaSsrc, RtpReceiver Receiver) learned))
        {
            mediaSsrc = learned.MediaSsrc;
            owner = learned.Receiver;
            return true;
        }

        mediaSsrc = 0;
        owner = null;
        if (!map.TryGetPayloadType(rtxPayloadType, out RtpReceiver? section, out _) || section is null)
        {
            return false;
        }

        // 2. An RTX payload type of one section, and one media source of the section without an RTX stream: that source (RFC 9143 section 9.2).
        uint candidate = 0;
        int candidates = 0;
        Span<uint> routed = stackalloc uint[16];
        int routedCount = demultiplexer.CopySsrcs(section, routed);
        if (routedCount > routed.Length)
        {
            // More media sources than the search holds: no one source is "the" source of the section.
            candidates = 2;
        }
        else
        {
            foreach (uint ssrc in routed[..routedCount])
            {
                if (!IsRtxSsrcLocked(ssrc) && RtxSsrcOfLocked(ssrc) == 0)
                {
                    candidate = ssrc;
                    candidates++;
                }
            }
        }

        if (candidates == 1)
        {
            return LearnRtxLocked(rtxSsrc, candidate, section, out mediaSsrc, out owner);
        }

        // 3. The same CNAME, and an outstanding request for the OSN that only one stream of that CNAME has (RFC 4588 section 5.3).
        if (!cnames.TryGetValue(rtxSsrc, out byte[]? cname))
        {
            return false;
        }

        Span<uint> matches = stackalloc uint[8];
        int found = receiveFeedback.FindOutstanding(osn, section, matches);
        uint chosen = 0;
        int same = 0;
        for (int i = 0; i < found; i++)
        {
            if (cnames.TryGetValue(matches[i], out byte[]? other) && other.AsSpan().SequenceEqual(cname))
            {
                chosen = matches[i];
                same++;
            }
        }

        return same == 1 && LearnRtxLocked(rtxSsrc, chosen, section, out mediaSsrc, out owner);
    }

    private bool LearnRtxLocked(uint rtxSsrc, uint mediaSsrc, RtpReceiver receiver, out uint media, out RtpReceiver? owner)
    {
        media = mediaSsrc;
        owner = receiver;
        if (learnedRtx.Count >= MaxLearnedRtx)
        {
            return false;
        }

        learnedRtx[rtxSsrc] = (mediaSsrc, receiver);
        receiveFeedback.SetRtxAssociation(mediaSsrc, rtxSsrc);
        RtpTransportLog.RtxAssociated(logger, rtxSsrc, mediaSsrc);
        return true;
    }

    /// <summary>Keeps the CNAME an SDES item reports for an SSRC (RFC 3550 section 6.5.1), for the CNAME association of RTX streams.</summary>
    private void NoteCnameLocked(uint ssrc, ReadOnlySpan<byte> cname)
    {
        if (cname.IsEmpty || (cnames.Count >= MaxKnownCnames && !cnames.ContainsKey(ssrc)))
        {
            return;
        }

        if (cnames.TryGetValue(ssrc, out byte[]? known) && known.AsSpan().SequenceEqual(cname))
        {
            return;
        }

        cnames[ssrc] = cname.ToArray();
    }

    /// <summary>An SSRC said goodbye (RFC 4588 section 5.3: stop requesting for it, and associate again if it returns): its CNAME and associations go.</summary>
    private void ForgetRtxLocked(uint ssrc)
    {
        cnames.Remove(ssrc);
        receiveFeedback.OnBye(ssrc);
        if (learnedRtx.Count == 0)
        {
            return;
        }

        List<uint>? gone = null;
        foreach ((uint rtx, (uint media, RtpReceiver _)) in learnedRtx)
        {
            if (rtx == ssrc || media == ssrc)
            {
                (gone ??= []).Add(rtx);
            }
        }

        if (gone is not null)
        {
            foreach (uint rtx in gone)
            {
                learnedRtx.Remove(rtx);
            }
        }
    }

    private void ResetRtxLocked()
    {
        learnedRtx.Clear();
        cnames.Clear();
    }

    private void StopRepairSignals() => Volatile.Read(ref rtxCollisionSignal)?.Stop();
}
