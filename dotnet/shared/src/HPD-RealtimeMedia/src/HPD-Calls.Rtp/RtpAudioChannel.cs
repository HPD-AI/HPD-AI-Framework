#nullable enable

using HPD.Audio.Primitives;
using HPD.Audio.Resampling;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio;

namespace HPD.Calls.Rtp;

/// <summary>
/// Runs one <see cref="CallAudio"/> over RTP: the pipeline that sends it and the one that receives it (mostly one and the
/// same), the conversion between their formats and the audio's endpoints, and the audio's counters. One call has one channel
/// for each audio it carries. The call kind starts and disposes the pipelines, and drives the audio's directions, opening,
/// pause, and end through <see cref="Route"/>.
/// </summary>
/// <remarks>
/// <para>
/// The audio's endpoints (<see cref="CallAudio.Inbound"/>, <see cref="CallAudio.Outbound"/>) outlive the pipelines beneath
/// them: <see cref="SetPipeline"/> may be called again with a replacement pipeline (new keys, a new codec, a new path), and
/// <see cref="DetachPipeline"/> leaves the endpoints with no pipeline. A pipeline that decodes or encodes at another rate or
/// channel count than the endpoints is converted at the call's edge, so the endpoint format never changes during a call:
/// rates are resampled, stereo becomes mono by averaging the two channels, and mono becomes stereo by copying the one channel
/// to both. The resampler runs on the side with fewer channels.
/// </para>
/// <para>All members may be called from any thread; those that change the pipelines one at a time.</para>
/// </remarks>
public sealed class RtpAudioChannel
{
    private readonly AudioResamplerQuality resamplerQuality;
    private readonly Func<IAudioFrameViewSink, IAudioFrameViewSink>? inboundTap;

    // The pipelines whose counters the statistics read, kept after a detach, and the sums of those replaced: counters never
    // go back during a call.
    private readonly Lock counters = new();
    private Counted sending;
    private Counted receiving;

    private IAudioFrameViewSink? inbound;
    private AudioPipeline? pipeline;
    private AudioPipeline? receivingPipeline;
    private IAudioSink? attached;
    private HeldAudioSink? holding;

    /// <summary>Initializes the channel; it is what the audio's statistics read from now on.</summary>
    /// <param name="route">The audio's route (<see cref="Call.SupportAudio"/>).</param>
    /// <param name="resamplerQuality">The quality of the conversions at the edge.</param>
    /// <param name="inboundTap">
    /// Makes what stands before the audio's sink for decoded frames, which are in the endpoint format there, such as the
    /// voice's detector of phone keys; null for none.
    /// </param>
    public RtpAudioChannel(
        CallAudioRoute route,
        AudioResamplerQuality resamplerQuality = AudioResamplerQuality.Standard,
        Func<IAudioFrameViewSink, IAudioFrameViewSink>? inboundTap = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        Route = route;
        this.resamplerQuality = resamplerQuality;
        this.inboundTap = inboundTap;
        route.SetStatisticsSource(ReadStatistics);
    }

    /// <summary>Gets what drives the channel's audio.</summary>
    public CallAudioRoute Route { get; }

    /// <summary>Gets the running pipeline that sends the audio (<see cref="SetPipeline"/>), or null.</summary>
    public AudioPipeline? Pipeline => Volatile.Read(ref pipeline);

    /// <summary>Gets the pipeline that only receives the audio (<see cref="SetReceivingPipeline"/>), or null.</summary>
    public AudioPipeline? ReceivingPipeline => Volatile.Read(ref receivingPipeline);

    /// <summary>
    /// Gets the sink to pass as <see cref="AudioPipelineOptions.InboundAudioSink"/>: <see cref="CallAudio.Inbound"/>'s sink,
    /// through the tap. It takes nothing while the audio is not received. Null before the audio endpoints exist.
    /// </summary>
    /// <remarks>
    /// The same sink serves every pipeline of the audio, one pipeline at a time, including a replacement pipeline that
    /// decodes at another rate or channel count: frames at a rate other than the endpoint's are resampled to it, mono
    /// and stereo frames are converted to the endpoint's channel count, and a change of the incoming format restarts
    /// the resampler. Frames with more than two channels, or at a rate the resampler does not support, are dropped.
    /// </remarks>
    public IAudioFrameViewSink? InboundSink
    {
        get
        {
            if (inbound is not null)
            {
                return inbound;
            }

            if (Route.InboundSink is not { } inner || Route.Format is not { } format)
            {
                return null;
            }

            IAudioFrameViewSink endpoint = inboundTap is null ? inner : inboundTap(inner);
            return inbound = new EndpointFormatSink(endpoint, format, resamplerQuality);
        }
    }

    /// <summary>
    /// Holds what is written to <see cref="CallAudio.Outbound"/> until there is a pipeline to send it, for a call kind that
    /// has one only once something is written, such as a LiveKit track published by its first write. Up to
    /// <paramref name="capacity"/> is held: <see cref="IAudioFrameSink.TryWrite"/> then refuses and
    /// <see cref="IAudioSink.WriteAsync"/> waits. The first <see cref="SetPipeline"/> sends it, and the playback timeline
    /// runs on as one; <see cref="DetachPipeline"/> drops it. What is held counts as queued and not played.
    /// </summary>
    /// <param name="capacity">How much audio is held at most.</param>
    /// <param name="firstWrite">Called once, at the first write, on the writer's thread: it must not block or throw.</param>
    /// <exception cref="InvalidOperationException">The audio has no endpoints yet, or a pipeline.</exception>
    public void HoldOutbound(TimeSpan capacity, Action firstWrite)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(capacity, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(firstWrite);
        if (Route.Format is not { } format || Pipeline is not null)
        {
            throw new InvalidOperationException("Audio is held for an audio with endpoints and no pipeline yet.");
        }

        var sink = new HeldAudioSink(format, capacity, firstWrite);
        Volatile.Write(ref holding, sink);
        Route.AttachOutbound(sink, sink);
    }

    /// <summary>
    /// Sets the running pipeline and sends <see cref="CallAudio.Outbound"/> to it once the outbound path is open
    /// (<see cref="CallAudioRoute.OpenOutbound"/>). Call it again with a replacement pipeline to re-attach the same audio
    /// endpoints to it; they are never recreated. When the pipeline encodes at another rate or channel count than the
    /// endpoints, the outbound audio is converted to it. <see cref="CallAudio.Playback"/> follows the pipeline's sent position
    /// (<see cref="AudioPlaybackAccuracy.Sent"/>); a replacement pipeline continues the timeline from what had been sent.
    /// </summary>
    /// <param name="running">The pipeline; it sends mono or stereo at a rate the resampler supports.</param>
    /// <exception cref="ArgumentException">The pipeline sends a channel count or a rate the call's endpoints cannot be converted to.</exception>
    public void SetPipeline(AudioPipeline running)
    {
        ArgumentNullException.ThrowIfNull(running);
        IAudioSink? target = AdaptOutbound(running.OutboundAudio);
        lock (counters)
        {
            sending.Take(running);
        }

        Volatile.Write(ref pipeline, running);
        attached = running.OutboundAudio;

        // The pipeline's sink tracks playback even when a conversion wraps it.
        var playback = running.OutboundAudio as IAudioPlaybackTracker;

        // A sink that held what was written stays attached and forwards, so that the timeline it began goes on.
        if (target is not null && Interlocked.Exchange(ref holding, null) is { } held)
        {
            held.Release(target, playback);
            return;
        }

        Route.AttachOutbound(target, playback);
    }

    /// <summary>
    /// Calls <see cref="SetPipeline"/> only when the pipeline, or its sending end, is not the one attached: a pipeline makes
    /// its sending end with the first map that sends.
    /// </summary>
    /// <param name="running">The pipeline, as a negotiation left it.</param>
    public void UpdatePipeline(AudioPipeline running)
    {
        ArgumentNullException.ThrowIfNull(running);
        if (!ReferenceEquals(Pipeline, running) || !ReferenceEquals(attached, running.OutboundAudio))
        {
            SetPipeline(running);
        }
    }

    /// <summary>
    /// Leaves the audio endpoints with no sending pipeline, such as when the media is released before a replacement exists:
    /// outbound frames are dropped and <see cref="Pipeline"/> is null until the next <see cref="SetPipeline"/>. The
    /// pipeline is not disposed; its owner disposes it.
    /// </summary>
    /// <returns>The pipeline that was attached, or null.</returns>
    public AudioPipeline? DetachPipeline()
    {
        Interlocked.Exchange(ref holding, null)?.Abandon();
        Route.AttachOutbound(null);
        attached = null;
        return Interlocked.Exchange(ref pipeline, null);
    }

    /// <summary>
    /// Sets the pipeline that only receives the audio, for a call kind that sends it on another, or null once none does. Its
    /// owner gives it <see cref="InboundSink"/> and disposes it; what it counted stays in the audio's statistics.
    /// </summary>
    /// <param name="running">The pipeline, or null.</param>
    /// <returns>The one that was set, or null.</returns>
    public AudioPipeline? SetReceivingPipeline(AudioPipeline? running)
    {
        if (running is not null)
        {
            lock (counters)
            {
                receiving.Take(running);
            }
        }

        return Interlocked.Exchange(ref receivingPipeline, running);
    }

    private AudioStatistics ReadStatistics()
    {
        lock (counters)
        {
            return new AudioStatistics
            {
                ReceivedPackets = sending.Received + receiving.Received,
                DroppedPackets = sending.Dropped + receiving.Dropped,
                LostPackets = sending.Lost + receiving.Lost
            };
        }
    }

    /// <summary>
    /// Puts the conversions between the outbound endpoint and a pipeline sink in another format: channel mixing on the
    /// side with fewer channels, so the resampler runs on the smaller channel count (stereo is mixed to mono before
    /// resampling; mono is resampled before it is copied to stereo).
    /// </summary>
    private IAudioSink? AdaptOutbound(IClearableAudioSink? sink)
    {
        if (sink is null || Route.Format is not { } endpoint || sink.PreferredFormat is not { } wanted ||
            (wanted.SampleRate == endpoint.SampleRate && wanted.ChannelCount == endpoint.ChannelCount))
        {
            return sink;
        }

        if (!AudioChannelMixer.IsSupported(endpoint.ChannelCount, wanted.ChannelCount))
        {
            throw new ArgumentException($"The pipeline sends {wanted.ChannelCount} channel(s) but the call's audio has {endpoint.ChannelCount}; only mono and stereo convert.", nameof(sink));
        }

        int channels = Math.Min(endpoint.ChannelCount, wanted.ChannelCount);
        if (wanted.SampleRate != endpoint.SampleRate && !AudioResampler.IsSupported(endpoint.SampleRate, wanted.SampleRate, channels))
        {
            throw new ArgumentException($"The call's audio at {endpoint.SampleRate} Hz cannot be resampled to the pipeline's {wanted.SampleRate} Hz.", nameof(sink));
        }

        // RTP encodes each frame before the write returns, so the converters' reused output buffers are safe.
        if (wanted.SampleRate == endpoint.SampleRate)
        {
            return new ChannelMixingAudioSink(sink, endpoint);
        }

        if (endpoint.ChannelCount > wanted.ChannelCount)
        {
            var resampling = new ResamplingAudioSink(sink, endpoint with { ChannelCount = wanted.ChannelCount }, resamplerQuality, outputFrameDuration: null, reuseOutputBuffer: true);
            return new ChannelMixingAudioSink(resampling, endpoint);
        }

        if (endpoint.ChannelCount < wanted.ChannelCount)
        {
            var mixing = new ChannelMixingAudioSink(sink, wanted with { ChannelCount = endpoint.ChannelCount });
            return new ResamplingAudioSink(mixing, endpoint, resamplerQuality, outputFrameDuration: null, reuseOutputBuffer: true);
        }

        return new ResamplingAudioSink(sink, endpoint, resamplerQuality, outputFrameDuration: null, reuseOutputBuffer: true);
    }

    /// <summary>
    /// Delivers decoded frames to the endpoint in its format: frames in the endpoint's format pass through; stereo
    /// frames for a mono endpoint are mixed down before resampling, mono frames for a stereo endpoint are resampled
    /// before they are copied to both channels; a change of the incoming format restarts the resampler. One session
    /// writes at a time; after the first frames of a format it allocates nothing.
    /// </summary>
    private sealed class EndpointFormatSink : IAudioFrameViewSink
    {
        private readonly IAudioFrameViewSink endpoint;
        private readonly AudioFormat format;
        private readonly ChannelMixingViewSink channels;
        private readonly ResamplingFrameViewSink resampler;
        private AudioFormat? resampling;
        private byte[] mixed = [];

        public EndpointFormatSink(IAudioFrameViewSink endpoint, AudioFormat format, AudioResamplerQuality quality)
        {
            this.endpoint = endpoint;
            this.format = format;
            channels = new ChannelMixingViewSink(endpoint, format.ChannelCount);
            resampler = new ResamplingFrameViewSink(channels, format.SampleRate, quality);
        }

        public bool TryWrite(in AudioFrameView frame)
        {
            AudioFormat actual = frame.Format;
            if (actual.SampleFormat != format.SampleFormat || !AudioChannelMixer.IsSupported(actual.ChannelCount, format.ChannelCount) ||
                frame.SamplesPerChannel < 0 || frame.Data.Length < frame.SamplesPerChannel * actual.ChannelCount * 2)
            {
                return false;
            }

            if (actual.SampleRate == format.SampleRate && actual.ChannelCount == format.ChannelCount)
            {
                resampling = null;
                return endpoint.TryWrite(frame);
            }

            if (actual.ChannelCount > format.ChannelCount)
            {
                // Stereo to a mono endpoint: mix down first, so the resampler runs on one channel.
                int bytes = frame.SamplesPerChannel * 2;
                if (mixed.Length < bytes)
                {
                    mixed = new byte[bytes];
                }

                AudioChannelMixer.Mix(frame.Data, actual.ChannelCount, mixed.AsSpan(0, bytes), format.ChannelCount, frame.SamplesPerChannel);
                var mono = new AudioFrameView(
                    mixed.AsSpan(0, bytes),
                    actual with { ChannelCount = format.ChannelCount },
                    frame.SamplesPerChannel,
                    frame.SequenceNumber,
                    frame.CaptureTime,
                    frame.ObservedAt,
                    frame.RecoveryKind,
                    frame.Flags);
                return WriteAtRate(mono);
            }

            // Mono to a stereo endpoint, or the endpoint's channel count at another rate: resample, then copy channels.
            return WriteAtRate(frame);
        }

        /// <summary>Writes a frame with the resampler's channel count, resampling it when its rate is not the endpoint's.</summary>
        private bool WriteAtRate(in AudioFrameView frame)
        {
            AudioFormat actual = frame.Format;
            if (actual.SampleRate == format.SampleRate)
            {
                resampling = null;
                return channels.TryWrite(frame);
            }

            if (resampling is not { } previous || previous.SampleRate != actual.SampleRate || previous.ChannelCount != actual.ChannelCount)
            {
                // A new pipeline or codec in another format: start a new stream in the resampler.
                resampler.Reset();
                resampling = actual;
            }

            return resampler.TryWrite(frame);
        }
    }

    /// <summary>Converts frame views between mono and stereo into one reused buffer, valid only during the target's write.</summary>
    private sealed class ChannelMixingViewSink(IAudioFrameViewSink target, int outputChannels) : IAudioFrameViewSink
    {
        private byte[] buffer = [];

        public bool TryWrite(in AudioFrameView frame)
        {
            int inputChannels = frame.Format.ChannelCount;
            if (inputChannels == outputChannels)
            {
                return target.TryWrite(frame);
            }

            int samples = frame.SamplesPerChannel;
            int bytes = samples * outputChannels * 2;
            if (buffer.Length < bytes)
            {
                buffer = new byte[bytes];
            }

            AudioChannelMixer.Mix(frame.Data, inputChannels, buffer.AsSpan(0, bytes), outputChannels, samples);
            return target.TryWrite(new AudioFrameView(
                buffer.AsSpan(0, bytes),
                frame.Format with { ChannelCount = outputChannels },
                samples,
                frame.SequenceNumber,
                frame.CaptureTime,
                frame.ObservedAt,
                frame.RecoveryKind,
                frame.Flags));
        }
    }

    // One pipeline whose counters count, and what those before it counted.
    private struct Counted
    {
        private AudioPipeline? pipeline;
        private long received;
        private long dropped;
        private long lost;

        public readonly long Received => received + (pipeline?.ReceivedRtpPackets ?? 0);

        public readonly long Dropped => dropped + (pipeline?.DroppedRtpPackets ?? 0);

        public readonly long Lost => lost + (pipeline?.LostRtpPackets ?? 0);

        public void Take(AudioPipeline next)
        {
            if (pipeline is { } previous && !ReferenceEquals(previous, next))
            {
                received += previous.ReceivedRtpPackets;
                dropped += previous.DroppedRtpPackets;
                lost += previous.LostRtpPackets;
            }

            pipeline = next;
        }
    }
}
