#nullable enable

using HPD.Audio.Primitives;

namespace HPD.Audio.Resampling;

/// <summary>
/// Resamples decoded frame views to one output rate and passes them to another view sink.
/// </summary>
/// <remarks>
/// The first frame fixes the input rate and channel count; a later frame in another format is
/// refused until <see cref="Reset"/>. A frame flagged <see cref="AudioFrameFlags.Discontinuity"/>
/// restarts the filter. Frames at the output rate pass through unchanged. The output view is valid
/// only during the target's <see cref="IAudioFrameViewSink.TryWrite"/>, and the steady state does
/// not allocate. An instance is not thread-safe.
/// </remarks>
public sealed class ResamplingFrameViewSink : IAudioFrameViewSink
{
    private readonly IAudioFrameViewSink target;
    private AudioFormat? inputFormat;
    private AudioResampler? resampler;
    private byte[] output = [];

    /// <summary>Initializes a new instance of the <see cref="ResamplingFrameViewSink"/> class.</summary>
    /// <param name="target">The sink that receives the resampled views.</param>
    /// <param name="outputSampleRate">The output rate: 8000, 16000, 24000, 32000, 44100, or 48000.</param>
    /// <param name="quality">The filter quality.</param>
    public ResamplingFrameViewSink(
        IAudioFrameViewSink target,
        int outputSampleRate,
        AudioResamplerQuality quality = AudioResamplerQuality.Standard)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!AudioResampler.IsSupported(outputSampleRate, outputSampleRate, 1))
        {
            throw new ArgumentOutOfRangeException(nameof(outputSampleRate), outputSampleRate, "The rate must be 8000, 16000, 24000, 32000, 44100, or 48000.");
        }

        this.target = target;
        OutputSampleRate = outputSampleRate;
        Quality = quality;
    }

    /// <summary>Gets the output sample rate.</summary>
    public int OutputSampleRate { get; }

    /// <summary>Gets the filter quality.</summary>
    public AudioResamplerQuality Quality { get; }

    /// <inheritdoc />
    /// <returns>False when the frame's format differs from the stream's, or the target refuses the output.</returns>
    public bool TryWrite(in AudioFrameView frame)
    {
        AudioFormat format = frame.Format;
        if (inputFormat is null)
        {
            if (format.SampleFormat != AudioSampleFormat.Pcm16 ||
                !AudioResampler.IsSupported(format.SampleRate, OutputSampleRate, format.ChannelCount))
            {
                return false;
            }

            inputFormat = format;
            resampler = format.SampleRate == OutputSampleRate
                ? null
                : new AudioResampler(format.SampleRate, OutputSampleRate, format.ChannelCount, Quality);
        }
        else if (!SameFormat(inputFormat.Value, format))
        {
            return false;
        }

        if (resampler is null)
        {
            return target.TryWrite(frame);
        }

        if ((frame.Flags & AudioFrameFlags.Discontinuity) != 0)
        {
            resampler.Reset();
        }

        int maxBytes = resampler.GetMaxOutputLength(frame.Data.Length / 2) * 2;
        if (output.Length < maxBytes)
        {
            output = new byte[maxBytes];
        }

        int bytes = resampler.Process(frame.Data, output);
        if (bytes == 0)
        {
            return true;
        }

        var resampled = new AudioFrameView(
            output.AsSpan(0, bytes),
            format with { SampleRate = OutputSampleRate },
            bytes / 2 / format.ChannelCount,
            frame.SequenceNumber,
            frame.CaptureTime,
            frame.ObservedAt,
            frame.RecoveryKind,
            frame.Flags);
        return target.TryWrite(resampled);
    }

    /// <summary>Discards the filter state and the stream's format; the next frame starts a new stream.</summary>
    public void Reset()
    {
        inputFormat = null;
        resampler = null;
    }

    internal static bool SameFormat(in AudioFormat left, in AudioFormat right) =>
        left.SampleFormat == right.SampleFormat &&
        left.SampleRate == right.SampleRate &&
        left.ChannelCount == right.ChannelCount;
}

/// <summary>
/// An audio sink that resamples frames in one input format to its target's preferred rate.
/// </summary>
/// <remarks>
/// <para>
/// The target must declare <see cref="IAudioSink.PreferredFormat"/> with the input's channel count.
/// With <c>outputFrameDuration</c>, output is regrouped into frames of that duration; the remainder
/// waits for the next write, and <see cref="CompleteAsync"/> pads the last frame with silence.
/// Without it, each input frame gives one output frame.
/// </para>
/// <para>
/// With <c>reuseOutputBuffer</c>, output frames share one buffer that the next write overwrites,
/// and the steady state does not allocate; use it only with a target that copies a frame before
/// <see cref="IAudioSink.WriteAsync"/> or <see cref="IAudioFrameSink.TryWrite"/> returns (RTP and
/// call outbound audio do; a <see cref="BoundedAudioFramePipe"/> keeps the frame and does not).
/// </para>
/// <para>
/// One writer at a time; <see cref="ClearAsync"/> may run concurrently with it. The sink does not
/// own the target: disposing it leaves the target open.
/// </para>
/// </remarks>
public sealed class ResamplingAudioSink : IClearableAudioSink
{
    private readonly IAudioSink target;
    private readonly AudioFormat outputFormat;
    private readonly AudioResampler? resampler;
    private readonly bool reuseOutputBuffer;
    private readonly int frameBytes;
    private readonly int bytesPerSampleFrame;
    private readonly object gate = new();
    private byte[] pending = [];
    private int pendingBytes;

    // The capture time of the pending audio: of its first byte, and, from the byte the last written frame began at, of that frame.
    private Timing timing;
    private int generation;
    private bool completed;
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="ResamplingAudioSink"/> class.</summary>
    /// <param name="target">The sink to write to; its preferred format sets the output rate.</param>
    /// <param name="inputFormat">The format of every frame written to this sink.</param>
    /// <param name="quality">The filter quality.</param>
    /// <param name="outputFrameDuration">The duration to regroup output frames to, or null to keep one output frame per input frame.</param>
    /// <param name="reuseOutputBuffer">Whether output frames share one buffer; only for targets that copy on write.</param>
    public ResamplingAudioSink(
        IAudioSink target,
        AudioFormat inputFormat,
        AudioResamplerQuality quality = AudioResamplerQuality.Standard,
        TimeSpan? outputFrameDuration = null,
        bool reuseOutputBuffer = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.PreferredFormat is not { } preferred)
        {
            throw new ArgumentException("The target must declare a preferred format.", nameof(target));
        }

        if (inputFormat.SampleFormat != AudioSampleFormat.Pcm16 ||
            preferred.SampleFormat != AudioSampleFormat.Pcm16 ||
            preferred.ChannelCount != inputFormat.ChannelCount ||
            !AudioResampler.IsSupported(inputFormat.SampleRate, preferred.SampleRate, inputFormat.ChannelCount))
        {
            throw new ArgumentException("The input and target formats must be PCM16 at supported rates with the same channel count.", nameof(inputFormat));
        }

        bytesPerSampleFrame = inputFormat.ChannelCount * 2;
        if (outputFrameDuration is { } duration)
        {
            int samples = (int)Math.Round(duration.TotalSeconds * preferred.SampleRate);
            if (duration <= TimeSpan.Zero || samples <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(outputFrameDuration), duration, "The output frame duration must be at least one sample.");
            }

            frameBytes = samples * bytesPerSampleFrame;
        }

        this.target = target;
        PreferredFormat = inputFormat;
        outputFormat = preferred;
        this.reuseOutputBuffer = reuseOutputBuffer;
        resampler = inputFormat.SampleRate == preferred.SampleRate
            ? null
            : new AudioResampler(inputFormat.SampleRate, preferred.SampleRate, inputFormat.ChannelCount, quality);
    }

    /// <inheritdoc />
    public AudioFormat? PreferredFormat { get; }

    /// <inheritdoc />
    public AudioSinkState State => disposed ? AudioSinkState.Disposed : target.State;

    /// <summary>Gets the output waiting for a whole frame plus what a clearable target has queued.</summary>
    public TimeSpan QueuedDuration
    {
        get
        {
            int waiting;
            lock (gate)
            {
                waiting = pendingBytes;
            }

            TimeSpan own = TimeSpan.FromSeconds((double)(waiting / bytesPerSampleFrame) / outputFormat.SampleRate);
            return target is IClearableAudioSink clearable ? own + clearable.QueuedDuration : own;
        }
    }

    /// <inheritdoc />
    /// <returns>False when the frame is not in the input format or the target refuses output; the refused audio is dropped.</returns>
    public bool TryWrite(in AudioFrame frame)
    {
        if (disposed || completed || !IsInputFrame(frame))
        {
            return false;
        }

        if (resampler is null && frameBytes == 0)
        {
            return target.TryWrite(frame);
        }

        int ready;
        int stamp;
        Timing times;
        lock (gate)
        {
            ready = Stage(frame);
            stamp = generation;
            times = timing;
        }

        bool accepted = true;
        int chunk = frameBytes == 0 ? ready : frameBytes;
        for (int offset = 0; offset < ready && accepted; offset += chunk)
        {
            accepted = target.TryWrite(CreateFrame(offset, chunk, frame, times));
        }

        Consume(ready, stamp);
        return accepted;
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (completed)
        {
            throw new AudioSinkException(AudioStreamErrorKind.AlreadyCompleted, "The sink has completed.");
        }

        if (!IsInputFrame(frame))
        {
            throw new AudioSinkException(AudioStreamErrorKind.FormatMismatch, "The frame is not in the sink's input format.");
        }

        if (resampler is null && frameBytes == 0)
        {
            await target.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            return;
        }

        int ready;
        int stamp;
        Timing times;
        lock (gate)
        {
            ready = Stage(frame);
            stamp = generation;
            times = timing;
        }

        try
        {
            await EmitAsync(ready, stamp, frame, times, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Consume(ready, stamp);
        }
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken = default) => target.FlushAsync(cancellationToken);

    /// <summary>
    /// Writes the output still in the filter delay, pads a partial frame with silence, then completes the target.
    /// </summary>
    public async ValueTask CompleteAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (completed)
        {
            return;
        }

        completed = true;
        int ready;
        int stamp;
        Timing times;
        lock (gate)
        {
            if (resampler is not null)
            {
                int maxBytes = resampler.GetMaxOutputLength(resampler.InputSampleRate / 50 * resampler.ChannelCount) * 2;
                EnsureCapacity(pendingBytes + maxBytes + frameBytes);
                pendingBytes += 2 * resampler.Flush(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(pending.AsSpan(pendingBytes)));
            }

            if (frameBytes != 0 && pendingBytes % frameBytes != 0)
            {
                int padded = (pendingBytes / frameBytes + 1) * frameBytes;
                EnsureCapacity(padded);
                pending.AsSpan(pendingBytes, padded - pendingBytes).Clear();
                pendingBytes = padded;
            }

            ready = pendingBytes;
            stamp = generation;
            times = timing;
        }

        try
        {
            await EmitAsync(ready, stamp, default, times, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Consume(ready, stamp);
        }

        await target.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Drops the output waiting for a whole frame, restarts the filter, and clears a clearable target.</summary>
    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            pendingBytes = 0;
            timing = default;
            generation++;
            resampler?.Reset();
        }

        return target is IClearableAudioSink clearable ? clearable.ClearAsync(cancellationToken) : ValueTask.CompletedTask;
    }

    /// <summary>Marks the sink disposed; the target stays open.</summary>
    public ValueTask DisposeAsync()
    {
        disposed = true;
        return ValueTask.CompletedTask;
    }

    private bool IsInputFrame(in AudioFrame frame) =>
        ResamplingFrameViewSink.SameFormat(PreferredFormat!.Value, frame.Format) &&
        frame.Data.Length == frame.SamplesPerChannel * bytesPerSampleFrame;

    /// <summary>Appends the frame's output to the pending buffer; returns the bytes ready to emit. Holds <see cref="gate"/>.</summary>
    private int Stage(in AudioFrame frame)
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        timing = new Timing(pendingBytes == 0 ? frame.CaptureTime : timing.First, pendingBytes, frame.CaptureTime);
        if (resampler is null)
        {
            EnsureCapacity(pendingBytes + data.Length);
            data.CopyTo(pending.AsSpan(pendingBytes));
            pendingBytes += data.Length;
        }
        else
        {
            if ((frame.Flags & AudioFrameFlags.Discontinuity) != 0)
            {
                resampler.Reset();
            }

            EnsureCapacity(pendingBytes + (resampler.GetMaxOutputLength(data.Length / 2) * 2));
            pendingBytes += resampler.Process(data, pending.AsSpan(pendingBytes));
        }

        return frameBytes == 0 ? pendingBytes : pendingBytes / frameBytes * frameBytes;
    }

    private async ValueTask EmitAsync(int ready, int stamp, AudioFrame source, Timing times, CancellationToken cancellationToken)
    {
        int chunk = frameBytes == 0 ? ready : frameBytes;
        for (int offset = 0; offset < ready; offset += chunk)
        {
            if (Volatile.Read(ref generation) != stamp)
            {
                return;
            }

            await target.WriteAsync(CreateFrame(offset, chunk, source, times), cancellationToken).ConfigureAwait(false);
        }
    }

    // The capture time of the pending byte at an offset: a regrouped frame's time is that of its first sample.
    private TimeSpan? TimeAt(int offset, in Timing times)
    {
        (TimeSpan? origin, int from) = offset >= times.StagedAt ? (times.Staged, times.StagedAt) : (times.First, 0);
        return origin + TimeSpan.FromTicks((long)((offset - from) / bytesPerSampleFrame) * TimeSpan.TicksPerSecond / outputFormat.SampleRate);
    }

    private AudioFrame CreateFrame(int offset, int length, in AudioFrame source, in Timing times)
    {
        ReadOnlyMemory<byte> data = reuseOutputBuffer
            ? pending.AsMemory(offset, length)
            : pending.AsSpan(offset, length).ToArray();
        bool regrouped = frameBytes != 0;
        return new AudioFrame
        {
            Data = data,
            Format = outputFormat,
            SamplesPerChannel = length / bytesPerSampleFrame,
            SequenceNumber = regrouped ? null : source.SequenceNumber,
            CaptureTime = regrouped ? TimeAt(offset, times) : source.CaptureTime,
            ObservedAt = source.ObservedAt,
            RecoveryKind = source.RecoveryKind,
            Flags = source.Flags
        };
    }

    /// <summary>Removes emitted bytes from the pending buffer unless a clear intervened.</summary>
    private void Consume(int emitted, int stamp)
    {
        lock (gate)
        {
            if (generation != stamp || emitted == 0)
            {
                return;
            }

            int stagedAt = Math.Max(0, timing.StagedAt - emitted);
            TimeSpan? first = TimeAt(emitted, timing);
            timing = new Timing(first, stagedAt, stagedAt == 0 ? first : timing.Staged);
            pending.AsSpan(emitted, pendingBytes - emitted).CopyTo(pending);
            pendingBytes -= emitted;
        }
    }

    private void EnsureCapacity(int bytes)
    {
        if (pending.Length < bytes)
        {
            Array.Resize(ref pending, Math.Max(bytes, pending.Length * 2));
        }
    }

    private readonly record struct Timing(TimeSpan? First, int StagedAt, TimeSpan? Staged);
}

/// <summary>
/// An audio source that resamples another source's frames to one output rate.
/// </summary>
/// <remarks>
/// A frame in a format other than the source's declared <see cref="IAudioSource.Format"/> fails the
/// read with <see cref="AudioStreamErrorKind.FormatMismatch"/>. A frame flagged
/// <see cref="AudioFrameFlags.Discontinuity"/> restarts the filter. When the source completes, the
/// output still in the filter delay arrives as one last frame. Each output frame owns new memory.
/// One reader at a time. The adapter does not own the source: disposing it leaves the source open.
/// </remarks>
public sealed class ResamplingAudioSource : IAudioSource
{
    private readonly IAudioSource source;
    private readonly AudioFormat inputFormat;
    private readonly AudioResampler? resampler;
    private bool flushed;
    private bool disposed;

    // The capture time that follows the last input frame: the time of the filter's tail.
    private TimeSpan? nextCaptureTime;

    /// <summary>Initializes a new instance of the <see cref="ResamplingAudioSource"/> class.</summary>
    /// <param name="source">The source to read; its declared format is the input format.</param>
    /// <param name="outputSampleRate">The output rate: 8000, 16000, 24000, 32000, 44100, or 48000.</param>
    /// <param name="quality">The filter quality.</param>
    public ResamplingAudioSource(
        IAudioSource source,
        int outputSampleRate,
        AudioResamplerQuality quality = AudioResamplerQuality.Standard)
    {
        ArgumentNullException.ThrowIfNull(source);
        AudioFormat format = source.Format;
        if (format.SampleFormat != AudioSampleFormat.Pcm16 ||
            !AudioResampler.IsSupported(format.SampleRate, outputSampleRate, format.ChannelCount))
        {
            throw new ArgumentException("The source must produce PCM16 at a supported rate with one or two channels, and the output rate must be supported.", nameof(source));
        }

        this.source = source;
        inputFormat = format;
        Format = format with { SampleRate = outputSampleRate };
        resampler = format.SampleRate == outputSampleRate
            ? null
            : new AudioResampler(format.SampleRate, outputSampleRate, format.ChannelCount, quality);
    }

    /// <inheritdoc />
    public AudioFormat Format { get; }

    /// <inheritdoc />
    public bool CanChangeFormat => false;

    /// <inheritdoc />
    public AudioSourceState State => disposed ? AudioSourceState.Disposed : source.State;

    /// <inheritdoc />
    public bool TryRead(out AudioFrame frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        while (source.TryRead(out AudioFrame input))
        {
            if (TryConvert(input, out frame))
            {
                return true;
            }
        }

        frame = default;
        return false;
    }

    /// <inheritdoc />
    public async ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        while (true)
        {
            AudioReadResult result = await source.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!result.HasFrame)
            {
                if (!flushed && resampler is not null)
                {
                    flushed = true;
                    short[] tail = new short[resampler.GetMaxOutputLength(resampler.InputSampleRate / 50 * resampler.ChannelCount)];
                    int samples = resampler.Flush(tail);
                    if (samples > 0)
                    {
                        byte[] bytes = new byte[samples * 2];
                        System.Runtime.InteropServices.MemoryMarshal.AsBytes(tail.AsSpan(0, samples)).CopyTo(bytes);
                        return new AudioReadResult
                        {
                            HasFrame = true,
                            Frame = new AudioFrame { Data = bytes, Format = Format, SamplesPerChannel = samples / Format.ChannelCount, CaptureTime = nextCaptureTime }
                        };
                    }
                }

                return result;
            }

            if (TryConvert(result.Frame, out AudioFrame frame))
            {
                return new AudioReadResult { HasFrame = true, Frame = frame };
            }
        }
    }

    /// <summary>Marks the adapter disposed; the source stays open.</summary>
    public ValueTask DisposeAsync()
    {
        disposed = true;
        return ValueTask.CompletedTask;
    }

    private bool TryConvert(in AudioFrame input, out AudioFrame frame)
    {
        if (!ResamplingFrameViewSink.SameFormat(inputFormat, input.Format))
        {
            throw new AudioSourceException(AudioStreamErrorKind.FormatMismatch, "The source produced a frame in a format other than its declared format.");
        }

        if (resampler is null)
        {
            frame = input;
            return true;
        }

        if ((input.Flags & AudioFrameFlags.Discontinuity) != 0)
        {
            resampler.Reset();
        }

        nextCaptureTime = input.CaptureTime + input.Duration;
        byte[] output = new byte[resampler.GetMaxOutputLength(input.Data.Length / 2) * 2];
        int bytes = resampler.Process(input.Data.Span, output);
        if (bytes == 0)
        {
            frame = default;
            return false;
        }

        frame = new AudioFrame
        {
            Data = output.AsMemory(0, bytes),
            Format = Format,
            SamplesPerChannel = bytes / 2 / Format.ChannelCount,
            SequenceNumber = input.SequenceNumber,
            CaptureTime = input.CaptureTime,
            ObservedAt = input.ObservedAt,
            RecoveryKind = input.RecoveryKind,
            Flags = input.Flags
        };
        return true;
    }
}
