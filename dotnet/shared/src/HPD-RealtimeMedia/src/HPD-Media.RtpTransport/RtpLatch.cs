#nullable enable

using System.Net;

namespace HPD.Media.RtpTransport;

/// <summary>What <see cref="RtpLatch"/> decided about one inbound packet.</summary>
internal enum RtpLatchVerdict
{
    /// <summary>The packet belongs to the transport's media: process it.</summary>
    Accept,

    /// <summary>The packet came from an address the transport does not take media from: drop it.</summary>
    Drop
}

/// <summary>
/// The symmetric RTP latching state machine of one transport (design T-S5 section 2.5): where RTP and the
/// separate RTCP path send, and whether a packet from a given address is media of the transport.
/// </summary>
/// <remarks>
/// <para>
/// Before media, the transport sends to the signaled address (nothing when it is unspecified, a 0.0.0.0
/// hold). Initial latch, while nothing valid came from the current remote: one authenticated SRTP packet, or
/// <see cref="RtpLatchingOptions.InitialProbationPackets"/> in-sequence plain packets of one SSRC (pjmedia
/// <c>stream_imp_common.c:466-519</c> latches post-authentication; <c>:497-505</c> immediately when nothing
/// good came yet). Once latched, <see cref="RtpLatchingMode.Initial"/> locks (Asterisk <c>strictrtp=yes</c>);
/// <see cref="RtpLatchingMode.Follow"/> switches only after <see cref="RtpLatchingOptions.SwitchProbationPackets"/>
/// consecutive valid packets of the current SSRC from the new address, with the current remote silent for
/// <see cref="RtpLatchingOptions.LiveWindow"/> and <see cref="RtpLatchingOptions.MinSwitchInterval"/> since the
/// last switch (pjmedia probation <c>:483-517</c>, plus SSRC continuity, authentication, and a rate limit).
/// </para>
/// <para>
/// A latch made before anything came from the signaled address is provisional: the first valid packet from the signaled
/// address takes the media back, in every mode. A peer that locks onto the source of our first packets (strict RTP) answers
/// from the signaled address once it has locked, and may have sent from another one until then; it drops what we send there,
/// so staying there would leave the call silent for good.
/// </para>
/// <para>
/// The separate RTCP path latches on its own after <see cref="RtpLatchingOptions.RtcpProbationPackets"/> valid
/// RTCP packets (pjmedia <c>transport_udp.c:855-880</c>); when RTP latches before any RTCP was heard, RTCP is sent
/// to the latched address and port + 1 (<c>transport_udp.c:723-738</c>).
/// </para>
/// <para>
/// Not copied: livekit/sip re-latches on every packet from any source, unvalidated (<c>media_port.go:271-298</c>);
/// SIPSorcery switches once from a private to a public address (<c>MediaStream.cs:1756-1810</c>).
/// </para>
/// <para>Not thread-safe: the transport calls it under its receive lock. It does not allocate except on a latch.</para>
/// </remarks>
internal sealed class RtpLatch
{
    private readonly RtpLatchingMode mode;
    private readonly bool keyed;
    private readonly bool separateRtcp;
    private readonly int initialProbation;
    private readonly int switchProbation;
    private readonly int rtcpProbation;
    private readonly long liveWindowTicks;
    private readonly long minSwitchTicks;

    private IPEndPoint? signaledRtp;
    private bool signaledHeard;
    private IPEndPoint? rtpRemote;
    private bool established;
    private long lastValidFromCurrent;
    private uint currentSsrc;
    private long lastSwitch = long.MinValue;
    private IPEndPoint? candidate;
    private uint candidateSsrc;
    private ushort candidateSequence;
    private int candidateCount;

    private IPEndPoint? signaledRtcp;
    private IPEndPoint? rtcpRemote;
    private bool rtcpHeard;
    private bool rtcpEstablished;
    private long rtcpLastValid;
    private long rtcpLastSwitch = long.MinValue;
    private IPEndPoint? rtcpCandidate;
    private int rtcpCandidateCount;

    public RtpLatch(RtpLatchingOptions? options, bool keyed, bool separateRtcp, long timestampFrequency, IPEndPoint? rtp, IPEndPoint? rtcp)
    {
        options ??= new RtpLatchingOptions { Mode = RtpLatchingMode.Off };
        mode = options.Mode;
        this.keyed = keyed;
        this.separateRtcp = separateRtcp;
        initialProbation = options.InitialProbationPackets;
        switchProbation = options.SwitchProbationPackets;
        rtcpProbation = options.RtcpProbationPackets;
        liveWindowTicks = (long)(options.LiveWindow.TotalSeconds * timestampFrequency);
        minSwitchTicks = (long)(options.MinSwitchInterval.TotalSeconds * timestampFrequency);
        Reset(rtp, rtcp);
    }

    /// <summary>Gets the RTP destination, or null while sending is suspended.</summary>
    public IPEndPoint? RtpRemote => rtpRemote;

    /// <summary>Gets the separate RTCP path's destination, or null while sending is suspended.</summary>
    public IPEndPoint? RtcpRemote => rtcpRemote;

    /// <summary>Gets how many times latching changed the RTP or RTCP destination.</summary>
    public long RemoteSwitches { get; private set; }

    /// <summary>Gets how many packets arrived from an address other than the current remote.</summary>
    public long PacketsFromUnexpectedSource { get; private set; }

    /// <summary>Gets a value indicating whether latching is on.</summary>
    public bool Enabled => mode != RtpLatchingMode.Off;

    /// <summary>
    /// Returns an address with an unspecified IP (0.0.0.0 or ::) or port 0 as null: such a remote signals a hold,
    /// and media is never sent there (livekit/sip <c>media_port.go:290-296</c>).
    /// </summary>
    public static IPEndPoint? Normalize(IPEndPoint? remote) =>
        remote is null || remote.Port == 0 || remote.Address.Equals(IPAddress.Any) || remote.Address.Equals(IPAddress.IPv6Any)
            ? null
            : remote;

    /// <summary>Starts over with new signaled remotes: probation restarts and a new SSRC is accepted.</summary>
    public void Reset(IPEndPoint? rtp, IPEndPoint? rtcp)
    {
        rtpRemote = signaledRtp = Normalize(rtp);
        signaledHeard = false;
        established = false;
        lastValidFromCurrent = 0;
        currentSsrc = 0;
        ClearCandidate();
        rtcpRemote = signaledRtcp = Normalize(rtcp);
        rtcpHeard = false;
        rtcpEstablished = false;
        rtcpLastValid = 0;
        rtcpCandidate = null;
        rtcpCandidateCount = 0;
    }

    /// <summary>Observes one RTP packet.</summary>
    /// <param name="source">Where it came from, or null when the path does not say.</param>
    /// <param name="valid">With SRTP, whether it authenticated; without, whether it is version 2, parses, and carries a negotiated receive payload type.</param>
    /// <param name="ssrc">Its SSRC.</param>
    /// <param name="sequenceNumber">Its sequence number.</param>
    /// <param name="now">The arrival time in <see cref="TimeProvider"/> timestamp ticks.</param>
    /// <param name="change">A change of the RTP destination this packet caused, if any.</param>
    /// <param name="rtcpChange">A change of the RTCP destination this packet caused (RTCP follows RTP), if any.</param>
    public RtpLatchVerdict OnRtp(
        IPEndPoint? source,
        bool valid,
        uint ssrc,
        ushort sequenceNumber,
        long now,
        out RtpRemoteChange? change,
        out RtpRemoteChange? rtcpChange)
    {
        change = null;
        rtcpChange = null;
        if (mode == RtpLatchingMode.Off || source is null)
        {
            return RtpLatchVerdict.Accept;
        }

        if (rtpRemote is null)
        {
            // A remote that signaled 0.0.0.0 is never latched onto; its media is still received.
            return RtpLatchVerdict.Accept;
        }

        if (Same(source, rtpRemote))
        {
            if (valid)
            {
                signaledHeard |= Same(source, signaledRtp);
                established = true;
                lastValidFromCurrent = now;
                currentSsrc = ssrc;
            }

            return RtpLatchVerdict.Accept;
        }

        PacketsFromUnexpectedSource++;
        if (!valid)
        {
            if (Same(source, candidate))
            {
                ClearCandidate();
            }

            return RtpLatchVerdict.Drop;
        }

        if (!signaledHeard && Same(source, signaledRtp))
        {
            signaledHeard = true;
            MoveTo(source, ssrc, now, RtpRemoteChangeReason.SignaledRemoteHeard, signaledRtcp, out change, out rtcpChange);
            return RtpLatchVerdict.Accept;
        }

        if (established && mode == RtpLatchingMode.Initial)
        {
            return RtpLatchVerdict.Drop;
        }

        CountCandidate(source, ssrc, sequenceNumber);
        if (!established)
        {
            if (candidateCount >= (keyed ? 1 : initialProbation))
            {
                Latch(source, ssrc, now, RtpRemoteChangeReason.InitialLatch, out change, out rtcpChange);
            }

            // Before the first latch the transport takes media from wherever it comes.
            return RtpLatchVerdict.Accept;
        }

        if (ssrc != currentSsrc)
        {
            // Another stream from another address while latched: not the transport's media.
            return RtpLatchVerdict.Drop;
        }

        bool live = now - lastValidFromCurrent <= liveWindowTicks;
        if (!live &&
            candidateCount >= switchProbation &&
            (lastSwitch == long.MinValue || now - lastSwitch >= minSwitchTicks))
        {
            Latch(source, ssrc, now, RtpRemoteChangeReason.Switch, out change, out rtcpChange);
        }

        // The same stream from a new address (a NAT rebinding in progress) is played while probation runs.
        return RtpLatchVerdict.Accept;
    }

    /// <summary>Observes one packet on the separate RTCP path.</summary>
    /// <param name="source">Where it came from, or null when the path does not say.</param>
    /// <param name="valid">Whether it authenticated and parsed.</param>
    /// <param name="now">The arrival time in <see cref="TimeProvider"/> timestamp ticks.</param>
    /// <param name="change">A change of the RTCP destination this packet caused, if any.</param>
    public void OnRtcp(IPEndPoint? source, bool valid, long now, out RtpRemoteChange? change)
    {
        change = null;
        if (mode == RtpLatchingMode.Off || !separateRtcp || source is null || rtcpRemote is null)
        {
            return;
        }

        if (Same(source, rtcpRemote))
        {
            if (valid)
            {
                rtcpHeard = true;
                rtcpEstablished = true;
                rtcpLastValid = now;
            }

            return;
        }

        PacketsFromUnexpectedSource++;
        if (!valid)
        {
            if (Same(source, rtcpCandidate))
            {
                rtcpCandidate = null;
                rtcpCandidateCount = 0;
            }

            return;
        }

        if (rtcpEstablished && mode == RtpLatchingMode.Initial)
        {
            return;
        }

        if (Same(source, rtcpCandidate))
        {
            rtcpCandidateCount++;
        }
        else
        {
            rtcpCandidate = source;
            rtcpCandidateCount = 1;
        }

        if (rtcpCandidateCount < rtcpProbation)
        {
            return;
        }

        bool live = rtcpEstablished && now - rtcpLastValid <= liveWindowTicks;
        if (rtcpEstablished &&
            (live || (rtcpLastSwitch != long.MinValue && now - rtcpLastSwitch < minSwitchTicks)))
        {
            return;
        }

        change = new RtpRemoteChange(rtcpRemote, source, IsRtcp: true, rtcpEstablished ? RtpRemoteChangeReason.Switch : RtpRemoteChangeReason.InitialLatch);
        rtcpRemote = source;
        rtcpHeard = true;
        rtcpEstablished = true;
        rtcpLastValid = now;
        rtcpLastSwitch = now;
        rtcpCandidate = null;
        rtcpCandidateCount = 0;
        RemoteSwitches++;
    }

    private void Latch(IPEndPoint source, uint ssrc, long now, RtpRemoteChangeReason reason, out RtpRemoteChange? change, out RtpRemoteChange? rtcpChange) =>
        MoveTo(
            source,
            ssrc,
            now,
            reason,
            separateRtcp && source.Port < IPEndPoint.MaxPort ? new IPEndPoint(source.Address, source.Port + 1) : null,
            out change,
            out rtcpChange);

    // RTCP goes along while none was heard: to port + 1 of a learned address, or back to the signaled one.
    private void MoveTo(
        IPEndPoint source,
        uint ssrc,
        long now,
        RtpRemoteChangeReason reason,
        IPEndPoint? rtcp,
        out RtpRemoteChange? change,
        out RtpRemoteChange? rtcpChange)
    {
        change = new RtpRemoteChange(rtpRemote, source, IsRtcp: false, reason);
        rtcpChange = null;
        rtpRemote = source;
        established = true;
        lastValidFromCurrent = now;
        currentSsrc = ssrc;
        lastSwitch = now;
        ClearCandidate();
        RemoteSwitches++;

        if (separateRtcp && !rtcpHeard && rtcpRemote is not null && rtcp is not null && !Same(rtcp, rtcpRemote))
        {
            rtcpChange = new RtpRemoteChange(rtcpRemote, rtcp, IsRtcp: true, RtpRemoteChangeReason.RtcpFollowsRtp);
            rtcpRemote = rtcp;
        }
    }

    /// <summary>
    /// Compares two endpoints; an IPv4 address and its IPv4-mapped IPv6 form (as a dual-mode socket reports
    /// sources) are the same. Allocates only when the address families differ.
    /// </summary>
    internal static bool Same(IPEndPoint left, IPEndPoint? right) =>
        right is not null &&
        left.Port == right.Port &&
        (left.AddressFamily == right.AddressFamily
            ? left.Address.Equals(right.Address)
            : left.Address.MapToIPv6().Equals(right.Address.MapToIPv6()));

    private void CountCandidate(IPEndPoint source, uint ssrc, ushort sequenceNumber)
    {
        if (!Same(source, candidate) || ssrc != candidateSsrc || candidateCount == 0)
        {
            candidate = source;
            candidateSsrc = ssrc;
            candidateSequence = sequenceNumber;
            candidateCount = 1;
            return;
        }

        short step = (short)(sequenceNumber - candidateSequence);
        if (step <= 0)
        {
            // A duplicate or reordered packet neither advances nor breaks the run.
            return;
        }

        // SRTP packets passed authentication and replay checks, so any newer one counts; plain packets must be in
        // sequence (libre rtp/source.c MIN_SEQUENTIAL).
        candidateCount = keyed || step == 1 ? candidateCount + 1 : 1;
        candidateSequence = sequenceNumber;
    }

    private void ClearCandidate()
    {
        candidate = null;
        candidateSsrc = 0;
        candidateSequence = 0;
        candidateCount = 0;
    }
}
