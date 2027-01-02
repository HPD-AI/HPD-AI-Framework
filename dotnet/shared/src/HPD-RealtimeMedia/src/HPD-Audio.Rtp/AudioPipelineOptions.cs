#nullable enable

using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.RtpTransport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Audio.Rtp;

/// <summary>
/// Configures how <see cref="AudioPipeline"/> schedules outbound audio at the source: frames written faster than real time, such
/// as a speech synthesizer's burst, are queued and sent one frame duration apart. This is media timing, which sets the RTP
/// timestamps and the sender report extrapolation, not network scheduling (that is the RTP transport's pacer).
/// </summary>
public sealed record AudioSendScheduling
{
    /// <summary>
    /// Gets how much encoded audio the queue holds. Beyond it <see cref="IAudioFrameSink.TryWrite"/>
    /// returns false and <see cref="IAudioSink.WriteAsync"/> waits for room. The default is 2 s.
    /// </summary>
    public TimeSpan MaxQueuedDuration { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Configures <see cref="AudioPipeline"/>: the audio concerns of one RTP audio stream. What belongs to the transport (the
/// path, keying, SSRCs, RTCP, latching, and the media timeout) is configured on the <see cref="RtpTransport"/>.
/// </summary>
public sealed class AudioPipelineOptions
{
    /// <summary>
    /// Gets the sender the pipeline sends encoded audio on, or null for a pipeline that only receives. The pipeline needs a
    /// codec negotiated for it (<see cref="RtpTransport.Apply"/>): the one of <see cref="MediaMap"/>'s sending payload type.
    /// It does not remove the sender from its transport.
    /// </summary>
    public RtpSender? Sender { get; init; }

    /// <summary>
    /// Gets the receivers the pipeline reads inbound audio from, or none for a pipeline that only sends. One remote SSRC is
    /// played at a time, whichever receiver it arrives on. The pipeline does not remove them from their transport.
    /// </summary>
    public IReadOnlyList<RtpReceiver> Receivers { get; init; } = [];

    /// <summary>Gets the negotiated audio media map of the current media generation.</summary>
    public required RtpAudioMediaMap MediaMap { get; init; }

    /// <summary>Gets the codec factory that creates decoders and encoders for negotiated formats.</summary>
    public required IAudioCodecFactory Codecs { get; init; }

    /// <summary>Gets how the audio sent is encoded: speech at the codec's own rate by default. A codec with a fixed rate ignores it.</summary>
    public AudioEncodingOptions Encoding { get; init; } = new();

    /// <summary>
    /// Gets the payload type to send, in <see cref="RtpAudioMediaMap.SendFormats"/> numbering, or null for the map's
    /// <see cref="RtpAudioMediaMap.PrimarySendPayloadType"/>. It must be the sender's negotiated codec.
    /// </summary>
    public byte? SendPayloadType { get; init; }

    /// <summary>Gets how many decoded frames <see cref="AudioPipeline.InboundAudio"/> buffers before dropping.</summary>
    public int InboundFrameCapacity { get; init; } = 50;

    /// <summary>
    /// Gets a sink that receives decoded inbound frames directly, without a copy or a queue. Frames
    /// are written on the pipeline's media loop (the receive loop, or the playout loop with
    /// <see cref="JitterBuffer"/>) and are valid only during the call, so the sink must be quick and
    /// copy anything it keeps. When set, <see cref="AudioPipeline.InboundAudio"/> is null.
    /// </summary>
    /// <remarks>
    /// <see cref="AudioPipeline.InboundAudio"/> copies each frame into memory the reader
    /// owns, which allocates per frame; this sink is the allocation-free path.
    /// </remarks>
    public IAudioFrameViewSink? InboundAudioSink { get; init; }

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
    /// Gets how outbound audio is scheduled at the source, or null to send each frame as it is written.
    /// </summary>
    /// <remarks>
    /// With scheduling, a frame written on time goes out at once; frames written ahead of time wait in a
    /// queue and go out one frame duration apart. When the queue runs dry for more than 30 ms, the next
    /// frame starts a new talkspurt: its RTP timestamp skips the pause and its marker bit is set
    /// (RFC 3551 section 4.1). <see cref="AudioPipeline.OutboundAudio"/> is an
    /// <see cref="IClearableAudioSink"/> whose <see cref="IClearableAudioSink.ClearAsync"/> drops the queue.
    /// </remarks>
    public AudioSendScheduling? Scheduling { get; init; }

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
    /// multiple of 10 ms), and to what fits the sender's payload budget (<see cref="RtpSender.MaxPayloadSize"/>);
    /// <see cref="AudioPipeline.SendPacketTime"/> reports the result. DTMF events and idle fill use the same slot (20 ms
    /// when no packet time applies).
    /// </remarks>
    public TimeSpan? SendPacketTime { get; init; }

    /// <summary>Gets what is sent while the application writes no audio. The default is <see cref="RtpIdleFill.None"/>.</summary>
    /// <remarks>
    /// <see cref="RtpIdleFill.Silence"/> sends encoded silence every packet time from the start, so PBX RTP timeouts and
    /// NAT bindings see continuous RTP. <see cref="RtpIdleFill.ComfortNoise"/> sends an RFC 3389 packet at the
    /// background level of the recent audio when idling starts and every second after, only when comfort noise is
    /// negotiated (<see cref="RtpAudioMediaMap.SendComfortNoisePayloadType"/>); otherwise it sends nothing. Both work
    /// with and without <see cref="Scheduling"/>.
    /// </remarks>
    public RtpIdleFill IdleFill { get; init; } = RtpIdleFill.None;

    /// <summary>
    /// Gets a callback for each completed received RFC 4733 event (once per key press, at its end or end timeout).
    /// It runs on the pipeline's receive loop or the event receiver's timer, must not block, and must not throw.
    /// </summary>
    public Action<RtpTelephoneEventObservation>? TelephoneEventReceived { get; init; }

    /// <summary>
    /// Gets the timeline of what the call receives, or null for none. It is one object for every audio and video pipeline of one
    /// call. With it, a decoded frame's <see cref="AudioFrame.CaptureTime"/> is when its first sample was captured, as time since
    /// the call connected, null until a sender report of its stream arrived; without it, it is what the decoder gives.
    /// </summary>
    public RtpCaptureTimeline? CaptureTimeline { get; init; }

    /// <summary>
    /// Gets the clock behind the RFC 4733 end timeout. The default is <see cref="TimeProvider.System"/>.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets the factory of the pipeline's logger (category <c>HPD.Audio.Rtp.AudioPipeline</c>, event ids 5200-5399), or
    /// null for <see cref="NullLoggerFactory"/> (no logging). The pipeline logs its start and stop and media map changes;
    /// never a packet.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Checks every option up front.</summary>
    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(Receivers, "options.Receivers");
        ArgumentNullException.ThrowIfNull(MediaMap, "options.MediaMap");
        ArgumentNullException.ThrowIfNull(Codecs, "options.Codecs");
        ArgumentNullException.ThrowIfNull(Encoding, "options.Encoding");
        Encoding.Validate();
        ArgumentNullException.ThrowIfNull(Dtmf, "options.Dtmf");
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(InboundFrameCapacity, "options.InboundFrameCapacity");
        foreach (RtpReceiver receiver in Receivers)
        {
            ArgumentNullException.ThrowIfNull(receiver, "options.Receivers");
            if (receiver.Kind != RtpMediaKind.Audio)
            {
                throw new ArgumentException("An audio pipeline reads audio receivers.", "options.Receivers");
            }
        }

        if (Sender is { Kind: not RtpMediaKind.Audio })
        {
            throw new ArgumentException("An audio pipeline sends on an audio sender.", "options.Sender");
        }

        if (MediaMap.CanSend && Sender is null)
        {
            throw new ArgumentException("The media map sends, so the pipeline needs a sender.", "options.Sender");
        }

        if (MediaMap.CanReceive && Receivers.Count == 0)
        {
            throw new ArgumentException("The media map receives, so the pipeline needs a receiver.", "options.Receivers");
        }

        JitterBuffer?.Validate();
        if (Scheduling is { } scheduling)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(scheduling.MaxQueuedDuration, TimeSpan.Zero, "options.Scheduling.MaxQueuedDuration");
        }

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
    }
}
