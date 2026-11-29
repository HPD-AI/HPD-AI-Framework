#nullable enable

using System.Net;

namespace HPD.Audio.Rtp;

/// <summary>Selects whether and how an <see cref="RtpAudioSession"/> follows the address the peer's media comes from (symmetric RTP).</summary>
public enum RtpLatchingMode
{
    /// <summary>The session sends to the signaled address only and never learns another.</summary>
    Off = 0,

    /// <summary>
    /// The session learns the peer's address from its first valid packets, then locks: packets from any other
    /// address are dropped until the signaled remote changes (Asterisk <c>strictrtp=yes</c>).
    /// </summary>
    Initial = 1,

    /// <summary>
    /// The session learns the peer's address from its first valid packets and follows a later move after the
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
    /// Gets how many consecutive valid packets from a new address switch to it once the session has latched.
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
/// Configures the media timeout of an <see cref="RtpAudioSession"/>: how long it waits for inbound RTP before it
/// raises <see cref="RtpSessionAlert.MediaTimeout"/>.
/// </summary>
/// <remarks>
/// Every authenticated inbound RTP packet counts, audio or not. The clock is suspended while the local direction
/// does not receive (on hold, <c>sendonly</c> or <c>inactive</c>), and restarts when the remote changes.
/// </remarks>
public sealed record RtpInactivityOptions
{
    /// <summary>Gets how long the session waits for the first packet, and after a resume. The default is 30 s (livekit/sip <c>media_port.go:46</c>).</summary>
    public TimeSpan Initial { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets how long the session waits between packets once media has flowed. The default is 15 s (livekit/sip <c>media_port.go:47</c>).</summary>
    public TimeSpan Ongoing { get; init; } = TimeSpan.FromSeconds(15);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Initial, TimeSpan.Zero, "options.Inactivity.Initial");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(Ongoing, TimeSpan.Zero, "options.Inactivity.Ongoing");
    }
}

/// <summary>What an <see cref="RtpAudioSession"/> sends while the application writes no audio.</summary>
public enum RtpIdleFill
{
    /// <summary>Nothing: RTP stops while the application is silent.</summary>
    None = 0,

    /// <summary>Encoded silence every packet time, so PBX RTP timeouts and NAT bindings see continuous RTP.</summary>
    Silence = 1,

    /// <summary>One RFC 3389 comfort-noise packet when idling starts and every second after, when comfort noise is negotiated.</summary>
    ComfortNoise = 2
}

/// <summary>How an RTP session or call sends DTMF.</summary>
public enum RtpDtmfMode
{
    /// <summary>RFC 4733 events when telephone-event is negotiated, else in-band tones on G.711 or L16.</summary>
    Auto = 0,

    /// <summary>RFC 4733 events only.</summary>
    Rfc4733 = 1,

    /// <summary>In-band tones only, on G.711 or L16.</summary>
    InBand = 2,

    /// <summary>No DTMF is sent.</summary>
    Off = 3
}

/// <summary>Configures how an RTP session sends and receives DTMF.</summary>
public sealed record RtpDtmfOptions
{
    /// <summary>Gets how DTMF is sent. The default is <see cref="RtpDtmfMode.Auto"/>.</summary>
    public RtpDtmfMode Mode { get; init; } = RtpDtmfMode.Auto;

    /// <summary>Gets the RFC 4733 volume of sent events, in -dBm0 (0-63). The default is 10 (libre <c>telev.c:51</c>; pjmedia sends -10).</summary>
    public byte Volume { get; init; } = 10;

    /// <summary>Gets the pause between sent digits. The default is 50 ms.</summary>
    public TimeSpan InterDigitGap { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Gets how many end packets close each sent event, one packet time apart (1-5). The default is 3 (libre <c>telev.c:48</c>).</summary>
    public int EndPacketCount { get; init; } = 3;

    /// <summary>
    /// Gets whether outbound audio is suppressed while an event is sent, as pjmedia does (<c>stream.c:1162-1192</c>).
    /// The default is true; false with matching clock rates interleaves audio and events.
    /// </summary>
    public bool SuppressAudioDuringEvents { get; init; } = true;

    /// <summary>
    /// Gets how long a received event may go without a packet before it completes without its end packets, or null
    /// for five remote packet times, at least 250 ms.
    /// </summary>
    public TimeSpan? ReceiveEndTimeout { get; init; }

    internal void Validate()
    {
        if (!Enum.IsDefined(Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(Mode), Mode, "The DTMF mode is not defined.");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(Volume, (byte)63, "options.Dtmf.Volume");
        ArgumentOutOfRangeException.ThrowIfLessThan(InterDigitGap, TimeSpan.Zero, "options.Dtmf.InterDigitGap");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(InterDigitGap, TimeSpan.FromSeconds(5), "options.Dtmf.InterDigitGap");
        ArgumentOutOfRangeException.ThrowIfLessThan(EndPacketCount, 1, "options.Dtmf.EndPacketCount");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(EndPacketCount, 5, "options.Dtmf.EndPacketCount");
        if (ReceiveEndTimeout is { } timeout && (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(1)))
        {
            throw new ArgumentOutOfRangeException("options.Dtmf.ReceiveEndTimeout", timeout, "The receive end timeout must be positive and at most one minute.");
        }
    }
}

/// <summary>Why the remote address an <see cref="RtpAudioSession"/> sends to changed.</summary>
public enum RtpRemoteChangeReason
{
    /// <summary>The session latched onto the address the peer's first valid packets came from.</summary>
    InitialLatch = 0,

    /// <summary>The session followed the peer to a new address after the switch probation.</summary>
    Switch = 1,

    /// <summary>RTP latched before any RTCP was heard, so RTCP follows to the latched address and port + 1.</summary>
    RtcpFollowsRtp = 2,

    /// <summary><see cref="RtpAudioSession.UpdateRemote"/> set a new signaled remote.</summary>
    Signaled = 3
}

/// <summary>A change of the remote address an <see cref="RtpAudioSession"/> sends to, reported through <see cref="RtpAudioSessionOptions.RemoteChanged"/>.</summary>
/// <param name="Old">The previous remote, or null when sending was suspended.</param>
/// <param name="New">The new remote, or null when sending is suspended (a signaled 0.0.0.0 hold).</param>
/// <param name="IsRtcp">True for the separate RTCP path, false for RTP (and multiplexed RTCP).</param>
/// <param name="Reason">Why it changed.</param>
public readonly record struct RtpRemoteChange(IPEndPoint? Old, IPEndPoint? New, bool IsRtcp, RtpRemoteChangeReason Reason);

/// <summary>A condition an <see cref="RtpAudioSession"/> reports through <see cref="RtpAudioSessionOptions.Alert"/>.</summary>
public enum RtpSessionAlert
{
    /// <summary>No inbound RTP arrived for the <see cref="RtpAudioSessionOptions.Inactivity"/> timeout; the peer is presumably gone.</summary>
    MediaTimeout = 0,

    /// <summary>An SRTP master key reached its lifetime; new keys must be exchanged (<see cref="RtpAudioSession.UpdateKeyingAsync"/>).</summary>
    KeyExpired = 1
}
