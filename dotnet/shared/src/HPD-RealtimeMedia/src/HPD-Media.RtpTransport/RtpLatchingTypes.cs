#nullable enable

using System.Net;

namespace HPD.Media.RtpTransport;

/// <summary>Selects whether and how an <see cref="RtpTransport"/> follows the address the peer's media comes from (symmetric RTP).</summary>
public enum RtpLatchingMode
{
    /// <summary>The transport sends to the signaled address only and never learns another.</summary>
    Off = 0,

    /// <summary>
    /// The transport learns the peer's address from its first valid packets, then locks: packets from any other
    /// address are dropped until the signaled remote changes (Asterisk <c>strictrtp=yes</c>). An address learned before
    /// the signaled one was heard gives way to it once.
    /// </summary>
    Initial = 1,

    /// <summary>
    /// The transport learns the peer's address from its first valid packets and follows a later move after the
    /// switch probation (a NAT rebinding or an SBC failover).
    /// </summary>
    Follow = 2
}

/// <summary>
/// Configures symmetric RTP latching: sending media back to the address the peer's media comes from, which
/// is how media crosses NATs that rewrite the peer's signaled address.
/// </summary>
/// <remarks>
/// <para>
/// A packet is valid for latching when, with SRTP, it passed authentication and replay checks (one is enough:
/// a forger without the key cannot produce one); without SRTP, when it is version 2, parses, carries a negotiated
/// receive payload type, and, while the current remote is live, the same SSRC as the current stream.
/// </para>
/// <para>
/// The signaled address has the first claim: when the transport latched elsewhere before anything came from it, its first
/// valid packet takes the media back. A PBX with strict RTP can send from another address until it has locked onto ours, and
/// after that it drops what does not come the way our first packets did.
/// </para>
/// <para>
/// Plain-RTP latching lets an attacker who can reach the port take over the media ("RTP bleed"). The defenses
/// are SRTP-only latching when keyed, SSRC continuity and probation, the switch rate limit,
/// <see cref="RtpLatchingMode.Initial"/>, and a narrow port range.
/// </para>
/// </remarks>
public sealed record RtpLatchingOptions
{
    /// <summary>Gets the latching mode. The default is <see cref="RtpLatchingMode.Follow"/>.</summary>
    public RtpLatchingMode Mode { get; init; } = RtpLatchingMode.Follow;

    /// <summary>
    /// Gets how many in-sequence plain-RTP packets of one SSRC from a new address latch onto it when nothing valid
    /// came from the current remote. The default is 2 (libre <c>rtp/source.c:47</c> MIN_SEQUENTIAL). One
    /// authenticated SRTP packet always suffices.
    /// </summary>
    public int InitialProbationPackets { get; init; } = 2;

    /// <summary>
    /// Gets how many consecutive valid packets from a new address switch to it once the transport has latched.
    /// The default is 10 (pjmedia <c>config.h:536-537</c> PJMEDIA_RTP_NAT_PROBATION_CNT).
    /// </summary>
    public int SwitchProbationPackets { get; init; } = 10;

    /// <summary>
    /// Gets how many consecutive valid RTCP packets from a new address latch the separate RTCP path onto it.
    /// The default is 3 (pjmedia <c>config.h:558-559</c> PJMEDIA_RTCP_NAT_PROBATION_CNT).
    /// </summary>
    public int RtcpProbationPackets { get; init; } = 3;

    /// <summary>
    /// Gets how recently a valid packet must have come from the current remote for it to count as live. A switch
    /// happens only when the current remote has been silent this long. The default is 1 s.
    /// </summary>
    public TimeSpan LiveWindow { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the shortest time between two switches. The default is 2 s.</summary>
    public TimeSpan MinSwitchInterval { get; init; } = TimeSpan.FromSeconds(2);

    internal void Validate()
    {
        if (!Enum.IsDefined(Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(Mode), Mode, "The latching mode is not defined.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(InitialProbationPackets, 1, "options.Latching.InitialProbationPackets");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(InitialProbationPackets, 1000, "options.Latching.InitialProbationPackets");
        ArgumentOutOfRangeException.ThrowIfLessThan(SwitchProbationPackets, 1, "options.Latching.SwitchProbationPackets");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(SwitchProbationPackets, 1000, "options.Latching.SwitchProbationPackets");
        ArgumentOutOfRangeException.ThrowIfLessThan(RtcpProbationPackets, 1, "options.Latching.RtcpProbationPackets");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(RtcpProbationPackets, 1000, "options.Latching.RtcpProbationPackets");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(LiveWindow, TimeSpan.Zero, "options.Latching.LiveWindow");
        ArgumentOutOfRangeException.ThrowIfLessThan(MinSwitchInterval, TimeSpan.Zero, "options.Latching.MinSwitchInterval");
    }
}

/// <summary>
/// Configures the media timeout of an <see cref="RtpTransport"/>: how long it waits for inbound RTP before it
/// raises <see cref="RtpTransportAlert.MediaTimeout"/>.
/// </summary>
/// <remarks>
/// Every authenticated inbound RTP packet counts, audio or not. The clock is suspended while no receiver receives
/// (on hold, <c>sendonly</c> or <c>inactive</c>), and restarts when the remote changes.
/// </remarks>
public sealed record RtpInactivityOptions
{
    /// <summary>Gets how long the transport waits for the first packet, and after a resume. The default is 30 s (livekit/sip <c>media_port.go:46</c>).</summary>
    public TimeSpan Initial { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets how long the transport waits between packets once media has flowed. The default is 15 s (livekit/sip <c>media_port.go:47</c>).</summary>
    public TimeSpan Ongoing { get; init; } = TimeSpan.FromSeconds(15);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Initial, TimeSpan.Zero, "options.Inactivity.Initial");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Ongoing, TimeSpan.Zero, "options.Inactivity.Ongoing");
    }
}

/// <summary>Why the remote address an <see cref="RtpTransport"/> sends to changed.</summary>
public enum RtpRemoteChangeReason
{
    /// <summary>The transport latched onto the address the peer's first valid packets came from.</summary>
    InitialLatch = 0,

    /// <summary>The transport followed the peer to a new address after the switch probation.</summary>
    Switch = 1,

    /// <summary>
    /// RTP moved before any RTCP was heard, so RTCP follows: to the latched address and port + 1, or back to the signaled address.
    /// </summary>
    RtcpFollowsRtp = 2,

    /// <summary><see cref="RtpTransport.UpdateRemote"/> set a new signaled remote.</summary>
    Signaled = 3,

    /// <summary>
    /// The transport had latched onto another address, and then the first valid packet came from the signaled one: media goes there again.
    /// </summary>
    SignaledRemoteHeard = 4
}

/// <summary>A change of the remote address an <see cref="RtpTransport"/> sends to, reported through <see cref="RtpTransportOptions.RemoteChanged"/>.</summary>
/// <param name="Old">The previous remote, or null when sending was suspended.</param>
/// <param name="New">The new remote, or null when sending is suspended (a signaled 0.0.0.0 hold).</param>
/// <param name="IsRtcp">True for the separate RTCP path, false for RTP (and multiplexed RTCP).</param>
/// <param name="Reason">Why it changed.</param>
public readonly record struct RtpRemoteChange(IPEndPoint? Old, IPEndPoint? New, bool IsRtcp, RtpRemoteChangeReason Reason);
