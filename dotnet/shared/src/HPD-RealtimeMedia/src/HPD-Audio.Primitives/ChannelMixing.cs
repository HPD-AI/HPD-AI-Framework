#nullable enable

using System.Runtime.InteropServices;

namespace HPD.Audio.Primitives;

/// <summary>
/// Converts interleaved PCM16 samples between mono and stereo: stereo becomes mono by averaging the two channels, and mono
/// becomes stereo by copying the one channel to both.
/// </summary>
public static class AudioChannelMixer
{
    /// <summary>Gets whether audio converts between the two channel counts: each is 1 or 2.</summary>
    /// <param name="inputChannels">The channel count of the input.</param>
    /// <param name="outputChannels">The channel count of the output.</param>
    public static bool IsSupported(int inputChannels, int outputChannels) =>
        inputChannels is 1 or 2 && outputChannels is 1 or 2;

    /// <summary>
    /// Converts <paramref name="samplesPerChannel"/> sample frames of interleaved PCM16 from <paramref name="inputChannels"/>
    /// to <paramref name="outputChannels"/>; equal counts copy the samples unchanged.
    /// </summary>
    /// <param name="input">The input samples, at least <paramref name="samplesPerChannel"/> × <paramref name="inputChannels"/> × 2 bytes.</param>
    /// <param name="inputChannels">The input channel count: 1 or 2.</param>
    /// <param name="output">The output, at least <paramref name="samplesPerChannel"/> × <paramref name="outputChannels"/> × 2 bytes.</param>
    /// <param name="outputChannels">The output channel count: 1 or 2.</param>
    /// <param name="samplesPerChannel">The number of sample frames to convert.</param>
    /// <exception cref="ArgumentOutOfRangeException">A channel count is not 1 or 2, or <paramref name="samplesPerChannel"/> is negative.</exception>
    /// <exception cref="ArgumentException"><paramref name="input"/> or <paramref name="output"/> is too short.</exception>
    public static void Mix(ReadOnlySpan<byte> input, int inputChannels, Span<byte> output, int outputChannels, int samplesPerChannel)
    {
        if (!IsSupported(inputChannels, outputChannels))
        {
            throw new ArgumentOutOfRangeException(inputChannels is 1 or 2 ? nameof(outputChannels) : nameof(inputChannels), "Only mono and stereo convert.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(samplesPerChannel);
        int inputBytes = samplesPerChannel * inputChannels * 2;
        int outputBytes = samplesPerChannel * outputChannels * 2;
        if (input.Length < inputBytes)
        {
            throw new ArgumentException("The input is shorter than the samples to convert.", nameof(input));
        }

        if (output.Length < outputBytes)
        {
            throw new ArgumentException("The output is shorter than the converted samples.", nameof(output));
        }

        ReadOnlySpan<short> from = MemoryMarshal.Cast<byte, short>(input[..inputBytes]);
        Span<short> to = MemoryMarshal.Cast<byte, short>(output[..outputBytes]);
        if (inputChannels == outputChannels)
        {
            from.CopyTo(to);
        }
        else if (inputChannels == 2)
        {
            for (int i = 0; i < samplesPerChannel; i++)
            {
                to[i] = (short)((from[2 * i] + from[(2 * i) + 1]) >> 1);
            }
        }
        else
        {
            for (int i = 0; i < samplesPerChannel; i++)
            {
                short sample = from[i];
                to[2 * i] = sample;
                to[(2 * i) + 1] = sample;
            }
        }
    }
}

/// <summary>
/// An audio sink that takes PCM16 frames in one channel count and writes them to its target in the target's channel count,
/// at the same rate (<see cref="AudioChannelMixer"/>).
/// </summary>
/// <remarks>
/// Output frames share one buffer that the next write overwrites, so the target must copy or encode a frame before its
/// write returns; the steady state does not allocate. One writer at a time. Queue reporting, clearing, flushing, and
/// completion pass through to the target, which the sink does not own: disposing it leaves the target open.
/// </remarks>
public sealed class ChannelMixingAudioSink : IClearableAudioSink
{
    private readonly IAudioSink target;
    private readonly AudioFormat inputFormat;
    private readonly AudioFormat outputFormat;
    private byte[] buffer = [];

    /// <summary>Initializes a new instance of the <see cref="ChannelMixingAudioSink"/> class.</summary>
    /// <param name="target">The sink to write to; its preferred format sets the output channel count.</param>
    /// <param name="inputFormat">The format of every frame written to this sink.</param>
    /// <exception cref="ArgumentException">
    /// The input and the target's preferred format are not both PCM16 at the same rate, each mono or stereo.
    /// </exception>
    public ChannelMixingAudioSink(IAudioSink target, AudioFormat inputFormat)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.PreferredFormat is not { } preferred ||
            preferred.SampleFormat != AudioSampleFormat.Pcm16 ||
            inputFormat.SampleFormat != AudioSampleFormat.Pcm16 ||
            preferred.SampleRate != inputFormat.SampleRate ||
            !AudioChannelMixer.IsSupported(inputFormat.ChannelCount, preferred.ChannelCount))
        {
            throw new ArgumentException("The input and target must be PCM16 at the same rate, each mono or stereo.", nameof(inputFormat));
        }

        this.target = target;
        this.inputFormat = inputFormat;
        outputFormat = preferred;
    }

    /// <inheritdoc />
    public AudioFormat? PreferredFormat => inputFormat;

    /// <inheritdoc />
    public AudioSinkState State => target.State;

    /// <inheritdoc />
    public TimeSpan QueuedDuration => target is IClearableAudioSink clearable ? clearable.QueuedDuration : TimeSpan.Zero;

    /// <inheritdoc />
    public bool TryWrite(in AudioFrame frame) =>
        IsInputFrame(frame) && target.TryWrite(Mix(frame));

    /// <inheritdoc />
    public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default) =>
        IsInputFrame(frame)
            ? target.WriteAsync(Mix(frame), cancellationToken)
            : throw new AudioSinkException(AudioStreamErrorKind.FormatMismatch, "The frame is not in the sink's input format.");

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken = default) => target.FlushAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => target.CompleteAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask ClearAsync(CancellationToken cancellationToken = default) =>
        target is IClearableAudioSink clearable ? clearable.ClearAsync(cancellationToken) : ValueTask.CompletedTask;

    /// <summary>Leaves the target open.</summary>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private AudioFrame Mix(in AudioFrame frame)
    {
        if (inputFormat.ChannelCount == outputFormat.ChannelCount)
        {
            return frame;
        }

        int samples = frame.SamplesPerChannel;
        int bytes = samples * outputFormat.ChannelCount * 2;
        if (buffer.Length < bytes)
        {
            buffer = new byte[bytes];
        }

        AudioChannelMixer.Mix(frame.Data.Span, inputFormat.ChannelCount, buffer.AsSpan(0, bytes), outputFormat.ChannelCount, samples);
        return new AudioFrame
        {
            Data = buffer.AsMemory(0, bytes),
            Format = outputFormat,
            SamplesPerChannel = samples,
            SequenceNumber = frame.SequenceNumber,
            CaptureTime = frame.CaptureTime,
            ObservedAt = frame.ObservedAt,
            RecoveryKind = frame.RecoveryKind,
            Flags = frame.Flags
        };
    }

    private bool IsInputFrame(in AudioFrame frame) =>
        frame.Format.SampleFormat == inputFormat.SampleFormat &&
        frame.Format.SampleRate == inputFormat.SampleRate &&
        frame.Format.ChannelCount == inputFormat.ChannelCount &&
        frame.Data.Length == frame.SamplesPerChannel * inputFormat.ChannelCount * 2;
}
