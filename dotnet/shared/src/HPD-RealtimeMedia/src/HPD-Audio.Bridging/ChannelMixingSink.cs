#nullable enable

using System.Runtime.InteropServices;
using HPD.Audio.Primitives;

namespace HPD.Audio.Bridging;

/// <summary>
/// Converts PCM16 frames between mono and stereo and writes them to a target in the target's channel
/// count: stereo becomes mono by averaging the two channels, and mono becomes stereo by copying the
/// one channel to both.
/// </summary>
/// <remarks>
/// Output frames share one buffer that the next write overwrites, so the target must copy a frame
/// before its write returns; the steady state does not allocate. One writer at a time. Queue
/// reporting, clearing, flushing, and completion pass through to the target, which the sink does not own.
/// </remarks>
internal sealed class ChannelMixingSink : IClearableAudioSink
{
    private readonly IAudioSink target;
    private readonly AudioFormat inputFormat;
    private readonly AudioFormat outputFormat;
    private byte[] buffer = [];

    /// <summary>Initializes a sink that takes frames in <paramref name="inputFormat"/> and writes them in the target's channel count.</summary>
    public ChannelMixingSink(IAudioSink target, AudioFormat inputFormat)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.PreferredFormat is not { } preferred ||
            preferred.SampleFormat != AudioSampleFormat.Pcm16 ||
            inputFormat.SampleFormat != AudioSampleFormat.Pcm16 ||
            preferred.SampleRate != inputFormat.SampleRate ||
            !IsSupportedPair(inputFormat.ChannelCount, preferred.ChannelCount))
        {
            throw new ArgumentException("The input and target must be PCM16 at the same rate, each mono or stereo.", nameof(inputFormat));
        }

        this.target = target;
        this.inputFormat = inputFormat;
        outputFormat = preferred;
    }

    public AudioFormat? PreferredFormat => inputFormat;

    public AudioSinkState State => target.State;

    public TimeSpan QueuedDuration => target is IClearableAudioSink clearable ? clearable.QueuedDuration : TimeSpan.Zero;

    /// <summary>Gets whether a channel conversion between the two counts is supported.</summary>
    public static bool IsSupportedPair(int inputChannels, int outputChannels) =>
        inputChannels is 1 or 2 && outputChannels is 1 or 2;

    public bool TryWrite(in AudioFrame frame) =>
        IsInputFrame(frame) && target.TryWrite(Mix(frame));

    public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
    {
        if (!IsInputFrame(frame))
        {
            throw new AudioSinkException(AudioStreamErrorKind.FormatMismatch, "The frame is not in the sink's input format.");
        }

        return target.WriteAsync(Mix(frame), cancellationToken);
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default) => target.FlushAsync(cancellationToken);

    public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => target.CompleteAsync(cancellationToken);

    public ValueTask ClearAsync(CancellationToken cancellationToken = default) =>
        target is IClearableAudioSink clearable ? clearable.ClearAsync(cancellationToken) : ValueTask.CompletedTask;

    /// <summary>Leaves the target open.</summary>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Converts the frame's channels into the shared buffer.</summary>
    internal AudioFrame Mix(in AudioFrame frame)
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

        ReadOnlySpan<short> input = MemoryMarshal.Cast<byte, short>(frame.Data.Span);
        Span<short> output = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, bytes));
        if (inputFormat.ChannelCount == 2)
        {
            for (int i = 0; i < samples; i++)
            {
                output[i] = (short)((input[2 * i] + input[(2 * i) + 1]) >> 1);
            }
        }
        else
        {
            for (int i = 0; i < samples; i++)
            {
                short sample = input[i];
                output[2 * i] = sample;
                output[(2 * i) + 1] = sample;
            }
        }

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
