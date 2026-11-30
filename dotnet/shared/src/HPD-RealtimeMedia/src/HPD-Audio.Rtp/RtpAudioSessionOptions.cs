#nullable enable

using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Audio.Rtp;

/// <summary>
/// Configures how <see cref="RtpAudioSession"/> paces outbound audio: frames written faster than
/// real time, such as a speech synthesizer's burst, are queued and sent one frame duration apart.
/// </summary>
public sealed record RtpPacingOptions
{
    /// <summary>
    /// Gets how much encoded audio the queue holds. Beyond it <see cref="IAudioFrameSink.TryWrite"/>
    /// returns false and <see cref="IAudioSink.WriteAsync"/> waits for room. The default is 2 s.
    /// </summary>
    public TimeSpan MaxQueuedDuration { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Configures <see cref="RtpAudioSession"/>.
/// </summary>
public sealed class RtpAudioSessionOptions
{
    /// <summary>
    /// Gets the path media travels on. The session owns reading it from start to dispose, and does not dispose it.
    /// With <see cref="Latching"/>, it must be an <see cref="ILatchingDatagramPath"/> that reports every source (such
    /// as a <see cref="UdpDatagramPath"/> with <see cref="UdpDatagramPathOptions.AcceptAnySource"/>).
    /// </summary>
    public required IDatagramPath Path { get; init; }

    /// <summary>
    /// Gets how the session gets its packet protection: <see cref="RtpKeying.None"/> for plain RTP,
    /// <see cref="RtpKeying.ProtectedByPath"/> for an <see cref="IRtpStreamPath"/> whose owner applies SRTP,
    /// <see cref="RtpKeying.Sdes"/> for keys from signaling, or a keying of your own that runs on the session's keying
    /// view of the path.
    /// </summary>
    public required IRtpKeying Keying { get; init; }

    /// <summary>Gets the negotiated audio media map of the current media generation.</summary>
    public required RtpAudioMediaMap MediaMap { get; init; }

    /// <summary>Gets the codec factory that creates decoders and encoders for negotiated formats.</summary>
    public required IAudioCodecFactory Codecs { get; init; }

    /// <summary>
    /// Gets the payload type to send, in <see cref="RtpAudioMediaMap.SendFormats"/> numbering, or null for the map's
    /// <see cref="RtpAudioMediaMap.PrimarySendPayloadType"/>.
    /// </summary>
    public byte? SendPayloadType { get; init; }

    /// <summary>Gets the local RTP SSRC, or null for a random one.</summary>
    public uint? LocalSsrc { get; init; }

    /// <summary>
    /// Gets the CNAME the session's RTCP carries in SDES (RFC 3550 section 6.5.1), or null for the path's
    /// <see cref="IRtpStreamPath.CanonicalName"/> (a WebRTC peer connection's stream names the CNAME of its description's
    /// <c>a=ssrc</c> lines), else a random one per session (RFC 7022). Set it when other signaling names the source, so RTCP
    /// and signaling agree. At most 255 bytes of UTF-8, with no whitespace or control characters.
    /// </summary>
    public string? CanonicalName { get; init; }

    /// <summary>Gets how many decoded frames <see cref="RtpAudioSession.InboundAudio"/> buffers before dropping.</summary>
    public int InboundFrameCapacity { get; init; } = 50;

    /// <summary>
    /// Gets a sink that receives decoded inbound frames directly, without a copy or a queue. Frames
    /// are written on the session's media loop (the receive loop, or the playout loop with
    /// <see cref="JitterBuffer"/>) and are valid only during the call, so the sink must be quick and
    /// copy anything it keeps. When set, <see cref="RtpAudioSession.InboundAudio"/> is null.
    /// </summary>
    /// <remarks>
    /// <see cref="RtpAudioSession.InboundAudio"/> copies each frame into memory the reader
    /// owns, which allocates per frame; this sink is the allocation-free path.
    /// </remarks>
    public IAudioFrameViewSink? InboundAudioSink { get; init; }

    /// <summary>Gets how many RTP/RTCP datagrams that arrive before keying completes are kept and replayed.</summary>
    public int EarlyMediaCapacity { get; init; } = 64;

    /// <summary>
    /// Gets the mean interval between RTCP reports. Each interval is randomized between 0.5 and 1.5
    /// times this value, and the first report comes after half of one (RFC 3550 section 6.3).
    /// </summary>
    public TimeSpan RtcpInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets the jitter buffer for inbound audio, or null to decode each packet as it arrives.
    /// </summary>
    /// <remarks>
    /// With a jitter buffer, packets are checked and buffered on arrival and decoded on a 10 ms
    /// playout loop: reordered packets play in order, a lost packet is recovered from forward error
    /// correction or concealed by the decoder, and a transmission gap plays the decoder's fading
    /// concealment (silence for a decoder without concealment), or comfort noise after an RFC 3389
    /// comfort-noise packet. Telephone-event, comfort-noise, and unknown packets of the stream take
    /// their sequence numbers out of playout without a loss. The first frame after the remote
    /// stream changes or restarts carries <see cref="AudioFrameFlags.Discontinuity"/>.
    /// </remarks>
    public RtpJitterBufferOptions? JitterBuffer { get; init; }

    /// <summary>
    /// Gets how outbound audio is paced, or null to send each frame as it is written.
    /// </summary>
    /// <remarks>
    /// With pacing, a frame written on time goes out at once; frames written ahead of time wait in a
    /// queue and go out one frame duration apart. When the queue runs dry for more than 30 ms, the next
    /// frame starts a new talkspurt: its RTP timestamp skips the pause and its marker bit is set
    /// (RFC 3551 section 4.1). <see cref="RtpAudioSession.OutboundAudio"/> is an
    /// <see cref="IClearableAudioSink"/> whose <see cref="IClearableAudioSink.ClearAsync"/> drops the queue.
    /// </remarks>
    public RtpPacingOptions? Pacing { get; init; }

    /// <summary>
    /// Gets a separate path for RTCP (RFC 3550: the RTP port + 1), or null when RTCP is multiplexed on
    /// <see cref="Path"/> (RFC 5761). The session reads it from start to dispose, sends its reports and the closing
    /// BYE on it, and does not dispose it. With <see cref="Latching"/> it must be an <see cref="ILatchingDatagramPath"/>.
    /// </summary>
    public IDatagramPath? RtcpPath { get; init; }

    /// <summary>Gets symmetric RTP latching, or null to send to the signaled remote only.</summary>
    public RtpLatchingOptions? Latching { get; init; }

    /// <summary>Gets the media timeout, or null for none.</summary>
    public RtpInactivityOptions? Inactivity { get; init; }

    /// <summary>Gets how DTMF is sent and received.</summary>
    public RtpDtmfOptions Dtmf { get; init; } = new();

    /// <summary>
    /// Gets the packet time outbound audio is sent with, a multiple of 10 ms from 10 to 200 ms, or null for the remote
    /// section's <c>a=ptime</c>; when neither is set, each frame goes out as the application writes it.
    /// </summary>
    /// <remarks>
    /// Written PCM is regrouped into packets of exactly this duration before the encoder, whatever frame size the
    /// application writes, so an <c>a=ptime:30</c> trunk gets 30 ms packets (240 bytes of PCMU). The value is clamped
    /// to the remote <c>a=maxptime</c>, to the codec's frame sizes (Opus: 10, 20, 40, or 60 ms; G.711 and L16: any
    /// multiple of 10 ms), and to what fits a 1500-byte datagram; <see cref="RtpAudioSession.SendPacketTime"/> reports
    /// the result. DTMF events and idle fill use the same slot (20 ms when no packet time applies).
    /// </remarks>
    public TimeSpan? SendPacketTime { get; init; }

    /// <summary>Gets what is sent while the application writes no audio. The default is <see cref="RtpIdleFill.None"/>.</summary>
    /// <remarks>
    /// <see cref="RtpIdleFill.Silence"/> sends encoded silence every packet time from the start, so PBX RTP timeouts and
    /// NAT bindings see continuous RTP. <see cref="RtpIdleFill.ComfortNoise"/> sends an RFC 3389 packet at the
    /// background level of the recent audio when idling starts and every second after, only when comfort noise is
    /// negotiated (<see cref="RtpAudioMediaMap.SendComfortNoisePayloadType"/>); otherwise it sends nothing. Both work
    /// with and without <see cref="Pacing"/>.
    /// </remarks>
    public RtpIdleFill IdleFill { get; init; } = RtpIdleFill.None;

    /// <summary>
    /// Gets a callback for changes of the remote address the session sends to: latching, RTCP following RTP, and
    /// <see cref="RtpAudioSession.UpdateRemote"/>. It runs on the session's receive loop (or the caller of
    /// <see cref="RtpAudioSession.UpdateRemote"/>) and must not block.
    /// </summary>
    public Action<RtpRemoteChange>? RemoteChanged { get; init; }

    /// <summary>
    /// Gets a callback for each completed received RFC 4733 event (once per key press, at its end or end timeout).
    /// It runs on the session's receive loop or the event receiver's timer, must not block, and must not throw.
    /// </summary>
    public Action<RtpTelephoneEventObservation>? TelephoneEventReceived { get; init; }

    /// <summary>
    /// Gets a callback for <see cref="RtpSessionAlert"/> conditions: a media timeout, or an SRTP key that reached its
    /// lifetime. Each condition is reported once until it clears (media resumes, or new keys arrive). It runs on a
    /// session thread and must not block.
    /// </summary>
    public Action<RtpSessionAlert>? Alert { get; init; }

    /// <summary>
    /// Gets the clock behind latching windows, the media timeout, and the RFC 4733 end timeout. The default is
    /// <see cref="TimeProvider.System"/>.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets the factory of the session's logger (category <c>HPD.Audio.Rtp.RtpAudioSession</c>, event ids 5200-5399), or
    /// null for <see cref="NullLoggerFactory"/> (no logging). The session logs its start and stop, keying, path and remote
    /// changes, and alerts; never a packet.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Checks every option up front.</summary>
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Path, "options.Path");
        ArgumentNullException.ThrowIfNull(Keying, "options.Keying");
        ArgumentNullException.ThrowIfNull(MediaMap, "options.MediaMap");
        ArgumentNullException.ThrowIfNull(Codecs, "options.Codecs");
        ArgumentNullException.ThrowIfNull(Dtmf, "options.Dtmf");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(InboundFrameCapacity, "options.InboundFrameCapacity");
        ArgumentOutOfRangeException.ThrowIfNegative(EarlyMediaCapacity, "options.EarlyMediaCapacity");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(RtcpInterval, TimeSpan.Zero, "options.RtcpInterval");
        if (CanonicalName is { } canonicalName && !IsValidCanonicalName(canonicalName))
        {
            throw new ArgumentException("The canonical name must be 1 to 255 bytes of UTF-8 with no whitespace or control characters.", "options.CanonicalName");
        }

        JitterBuffer?.Validate();
        if (Pacing is { } pacing)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pacing.MaxQueuedDuration, TimeSpan.Zero, "options.Pacing.MaxQueuedDuration");
        }

        Latching?.Validate();
        Inactivity?.Validate();
        Dtmf.Validate();
        if (SendPacketTime is { } packetTime &&
            (packetTime < TimeSpan.FromMilliseconds(10) || packetTime > TimeSpan.FromMilliseconds(200) ||
             packetTime.Ticks % TimeSpan.FromMilliseconds(10).Ticks != 0))
        {
            throw new ArgumentOutOfRangeException("options.SendPacketTime", packetTime, "The send packet time must be a multiple of 10 ms from 10 to 200 ms.");
        }

        if (!Enum.IsDefined(IdleFill))
        {
            throw new ArgumentOutOfRangeException("options.IdleFill", IdleFill, "The idle fill is not defined.");
        }

        if (ReferenceEquals(Keying, RtpKeying.ProtectedByPath))
        {
            if (Path is not IRtpStreamPath)
            {
                throw new ArgumentException("RtpKeying.ProtectedByPath needs a media path that implements IRtpStreamPath, such as a WebRTC peer connection's stream.", "options.Path");
            }

            if (RtcpPath is not null)
            {
                throw new ArgumentException("A path that protects its own packets carries RTCP too; leave the RTCP path null.", "options.RtcpPath");
            }
        }

        if (ReferenceEquals(RtcpPath, Path))
        {
            throw new ArgumentException("The RTCP path must differ from the media path; leave it null for rtcp-mux.", "options.RtcpPath");
        }

        if (Latching is { Mode: not RtpLatchingMode.Off })
        {
            if (Path is not ILatchingDatagramPath)
            {
                throw new ArgumentException("Latching needs a media path that implements ILatchingDatagramPath, such as UdpDatagramPath.", "options.Path");
            }

            if (RtcpPath is not null and not ILatchingDatagramPath)
            {
                throw new ArgumentException("Latching needs an RTCP path that implements ILatchingDatagramPath, such as UdpDatagramPath.", "options.RtcpPath");
            }
        }
    }

    private static bool IsValidCanonicalName(string value)
    {
        if (value.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(value) > 255)
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return false;
            }
        }

        return true;
    }
}
