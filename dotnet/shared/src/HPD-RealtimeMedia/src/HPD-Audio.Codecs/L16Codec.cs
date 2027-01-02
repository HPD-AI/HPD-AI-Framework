#nullable enable

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HPD.Audio.Primitives;

namespace HPD.Audio.Codecs;

/// <summary>
/// Converts between linear 16-bit PCM payloads (<see cref="AudioEncoding.L16"/>, network byte order,
/// and <see cref="AudioEncoding.L16LittleEndian"/>) and the little-endian PCM16 that frames carry.
/// </summary>
public static class L16Codec
{
    /// <summary>Gets a value indicating whether an encoding is linear 16-bit PCM in either byte order.</summary>
    public static bool IsSupportedEncoding(AudioEncoding encoding) =>
        encoding is AudioEncoding.L16 or AudioEncoding.L16LittleEndian;

    /// <summary>Converts an L16 payload to little-endian PCM16.</summary>
    /// <returns><see cref="AudioCodecStatus.InvalidInput"/> for an odd payload length.</returns>
    public static AudioCodecStatus Decode(ReadOnlySpan<byte> payload, AudioEncoding encoding, Span<byte> pcm16LittleEndian, out int bytesWritten) =>
        Convert(payload, encoding, pcm16LittleEndian, out bytesWritten);

    /// <summary>Converts little-endian PCM16 to an L16 payload.</summary>
    /// <returns><see cref="AudioCodecStatus.InvalidInput"/> for an odd PCM length.</returns>
    public static AudioCodecStatus Encode(ReadOnlySpan<byte> pcm16LittleEndian, AudioEncoding encoding, Span<byte> destination, out int bytesWritten) =>
        Convert(pcm16LittleEndian, encoding, destination, out bytesWritten);

    internal static bool IsUsableEncodedFormat(in EncodedAudioFormat format)
    {
        return IsSupportedEncoding(format.Encoding) &&
            format.SampleRate >= 8000 &&
            format.ChannelCount is 1 or 2 &&
            (format.RtpClockRate is null || format.RtpClockRate == format.SampleRate);
    }

    internal static bool IsUsablePcmFormat(in AudioFormat format)
    {
        return format.SampleFormat == AudioSampleFormat.Pcm16 &&
            format.SampleRate >= 8000 &&
            format.ChannelCount is 1 or 2;
    }

    /// <summary>Gets the media duration of a sample count, rounded to the nearest tick.</summary>
    internal static TimeSpan DurationOf(int samplesPerChannel, int sampleRate) =>
        TimeSpan.FromTicks(((samplesPerChannel * TimeSpan.TicksPerSecond) + (sampleRate / 2)) / sampleRate);

    private static AudioCodecStatus Convert(ReadOnlySpan<byte> source, AudioEncoding encoding, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        if (!IsSupportedEncoding(encoding))
        {
            return AudioCodecStatus.UnsupportedFormat;
        }

        if ((source.Length & 1) != 0)
        {
            return AudioCodecStatus.InvalidInput;
        }

        if (destination.Length < source.Length)
        {
            return AudioCodecStatus.DestinationTooSmall;
        }

        // Frames carry little-endian PCM16; swapping is needed exactly when the payload is big-endian.
        if (encoding == AudioEncoding.L16)
        {
            BinaryPrimitives.ReverseEndianness(
                MemoryMarshal.Cast<byte, short>(source),
                MemoryMarshal.Cast<byte, short>(destination[..source.Length]));
        }
        else
        {
            source.CopyTo(destination);
        }

        bytesWritten = source.Length;
        return AudioCodecStatus.Success;
    }
}

/// <summary>
/// Decodes L16 payloads to PCM16 and conceals lost packets with a <see cref="PcmLossConcealer"/>.
/// </summary>
public sealed class L16Decoder : IAudioDecoder, IRealtimeAudioDecoder
{
    private readonly byte[] pcmScratch;
    private readonly PcmLossConcealer concealer;
    private readonly int bytesPerSampleFrame;
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="L16Decoder"/> class.</summary>
    /// <param name="format">The L16 format: 8 kHz or more, one or two channels.</param>
    /// <param name="maxPayloadBytes">The largest payload the decoder accepts.</param>
    public L16Decoder(EncodedAudioFormat format, int maxPayloadBytes = 4096)
    {
        if (!L16Codec.IsUsableEncodedFormat(format))
        {
            throw new ArgumentException("The format must be L16 at 8 kHz or more with one or two channels, and an RTP clock rate equal to the sample rate when present.", nameof(format));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);
        InputFormat = format;
        OutputFormat = new AudioFormat
        {
            SampleRate = format.SampleRate,
            ChannelCount = format.ChannelCount,
            SampleFormat = AudioSampleFormat.Pcm16
        };
        bytesPerSampleFrame = format.ChannelCount * 2;

        // Room for the largest payload and for 20 ms of concealment.
        int concealmentBytes = format.SampleRate / 50 * bytesPerSampleFrame;
        pcmScratch = new byte[Math.Max(maxPayloadBytes, concealmentBytes)];
        concealer = new PcmLossConcealer(format.SampleRate, format.ChannelCount);
    }

    /// <summary>Gets the decoder input format.</summary>
    public EncodedAudioFormat InputFormat { get; }

    /// <inheritdoc />
    public AudioFormat OutputFormat { get; }

    /// <inheritdoc />
    public AudioDecoderCapabilities Capabilities => AudioDecoderCapabilities.ConcealLoss;

    /// <inheritdoc />
    public AudioCodecStatus Decode(in AudioDecodeInput input, IAudioFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        AudioCodecStatus status = DecodeCore(input.Format, input.Mode, input.Duration, input.Payload.Span, out int bytesWritten, out bool direct);
        if (status != AudioCodecStatus.Success || bytesWritten == 0)
        {
            return status;
        }

        var frame = new AudioFrame
        {
            Data = direct ? input.Payload : pcmScratch.AsMemory(0, bytesWritten),
            Format = OutputFormat,
            SamplesPerChannel = bytesWritten / bytesPerSampleFrame,
            RecoveryKind = input.Mode == DecodeMode.ConcealLoss ? AudioRecoveryKind.PacketLossConcealment : AudioRecoveryKind.None
        };

        return sink.TryWrite(frame) ? AudioCodecStatus.Success : AudioCodecStatus.SinkBackpressure;
    }

    /// <inheritdoc />
    public AudioCodecStatus Decode(in AudioDecodeInputView input, IAudioFrameViewSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        AudioCodecStatus status = DecodeCore(input.Format, input.Mode, input.Duration, input.Payload, out int bytesWritten, out bool direct);
        if (status != AudioCodecStatus.Success || bytesWritten == 0)
        {
            return status;
        }

        var frame = new AudioFrameView(
            direct ? input.Payload : pcmScratch.AsSpan(0, bytesWritten),
            OutputFormat,
            bytesWritten / bytesPerSampleFrame,
            recoveryKind: input.Mode == DecodeMode.ConcealLoss ? AudioRecoveryKind.PacketLossConcealment : AudioRecoveryKind.None);

        return sink.TryWrite(frame) ? AudioCodecStatus.Success : AudioCodecStatus.SinkBackpressure;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        disposed = true;
        return ValueTask.CompletedTask;
    }

    private AudioCodecStatus DecodeCore(
        in EncodedAudioFormat format,
        DecodeMode mode,
        TimeSpan duration,
        ReadOnlySpan<byte> payload,
        out int bytesWritten,
        out bool direct)
    {
        bytesWritten = 0;
        direct = false;
        if (disposed)
        {
            return AudioCodecStatus.Disposed;
        }

        if (!IsInputFormatSupported(format))
        {
            return AudioCodecStatus.UnsupportedFormat;
        }

        if (mode == DecodeMode.ConcealLoss)
        {
            long samples = (long)Math.Round(duration.TotalSeconds * OutputFormat.SampleRate);
            if (samples <= 0)
            {
                return AudioCodecStatus.InvalidInput;
            }

            long bytes = samples * bytesPerSampleFrame;
            if (bytes > pcmScratch.Length)
            {
                return AudioCodecStatus.DestinationTooSmall;
            }

            concealer.Conceal(MemoryMarshal.Cast<byte, short>(pcmScratch.AsSpan(0, (int)bytes)));
            bytesWritten = (int)bytes;
            return AudioCodecStatus.Success;
        }

        if (mode != DecodeMode.Primary)
        {
            return AudioCodecStatus.InvalidInput;
        }

        if (payload.Length % bytesPerSampleFrame != 0)
        {
            return AudioCodecStatus.InvalidInput;
        }

        if (payload.IsEmpty)
        {
            return AudioCodecStatus.Success;
        }

        // A little-endian payload is already frame data; it needs no copy unless a recovery crossfade must change it.
        if (format.Encoding == AudioEncoding.L16LittleEndian && !concealer.IsConcealing)
        {
            concealer.AppendHistory(MemoryMarshal.Cast<byte, short>(payload));
            bytesWritten = payload.Length;
            direct = true;
            return AudioCodecStatus.Success;
        }

        AudioCodecStatus status = L16Codec.Decode(payload, format.Encoding, pcmScratch, out bytesWritten);
        if (status != AudioCodecStatus.Success)
        {
            return status;
        }

        concealer.ApplyGood(MemoryMarshal.Cast<byte, short>(pcmScratch.AsSpan(0, bytesWritten)));
        return AudioCodecStatus.Success;
    }

    private bool IsInputFormatSupported(in EncodedAudioFormat format)
    {
        return format.Encoding == InputFormat.Encoding &&
            format.SampleRate == InputFormat.SampleRate &&
            format.ChannelCount == InputFormat.ChannelCount &&
            (format.RtpClockRate ?? format.SampleRate) == (InputFormat.RtpClockRate ?? InputFormat.SampleRate);
    }
}

/// <summary>
/// Encodes PCM16 frames to L16 payloads, splitting a frame larger than the payload limit into
/// several access units, each with its own duration.
/// </summary>
public sealed class L16Encoder : IAudioEncoder, IRealtimeAudioEncoder
{
    private readonly byte[] encodedScratch;
    private readonly int bytesPerSampleFrame;
    private readonly int maxSampleFramesPerUnit;
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="L16Encoder"/> class.</summary>
    /// <param name="input">The PCM16 input format.</param>
    /// <param name="output">The L16 output format, with the input's sample rate and channel count.</param>
    /// <param name="maxPayloadBytes">
    /// The largest payload per access unit. The 1200-byte default leaves room for the RTP header, an
    /// SRTP tag, and TURN overhead in a 1500-byte datagram.
    /// </param>
    public L16Encoder(AudioFormat input, EncodedAudioFormat output, int maxPayloadBytes = 1200)
    {
        if (!L16Codec.IsUsablePcmFormat(input))
        {
            throw new ArgumentException("The input format must be PCM16 at 8 kHz or more with one or two channels.", nameof(input));
        }

        if (!L16Codec.IsUsableEncodedFormat(output) ||
            output.SampleRate != input.SampleRate ||
            output.ChannelCount != input.ChannelCount)
        {
            throw new ArgumentException("The output format must be L16 with the input's sample rate and channel count.", nameof(output));
        }

        bytesPerSampleFrame = input.ChannelCount * 2;
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPayloadBytes, bytesPerSampleFrame);
        InputFormat = input;
        OutputFormat = output;
        maxSampleFramesPerUnit = maxPayloadBytes / bytesPerSampleFrame;
        encodedScratch = new byte[maxSampleFramesPerUnit * bytesPerSampleFrame];
    }

    /// <inheritdoc />
    public AudioFormat InputFormat { get; }

    /// <inheritdoc />
    public EncodedAudioFormat OutputFormat { get; }

    /// <inheritdoc />
    public AudioCodecStatus Encode(in AudioFrame frame, IEncodedAudioFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        AudioCodecStatus status = Validate(frame.Format, frame.SamplesPerChannel, frame.Data.Length);
        if (status != AudioCodecStatus.Success)
        {
            return status;
        }

        bool littleEndian = OutputFormat.Encoding == AudioEncoding.L16LittleEndian;
        int units = UnitCount(frame.SamplesPerChannel);
        int offset = 0;
        for (int unit = 0; unit < units; unit++)
        {
            int samples = UnitSamples(frame.SamplesPerChannel, units, unit);
            int bytes = samples * bytesPerSampleFrame;
            ReadOnlyMemory<byte> data = frame.Data.Slice(offset, bytes);
            if (!littleEndian)
            {
                _ = L16Codec.Encode(data.Span, OutputFormat.Encoding, encodedScratch, out _);
                data = encodedScratch.AsMemory(0, bytes);
            }

            var encoded = new EncodedAudioFrame
            {
                Format = OutputFormat,
                Data = data,
                Duration = L16Codec.DurationOf(samples, OutputFormat.SampleRate)
            };

            if (!sink.TryWrite(encoded))
            {
                return AudioCodecStatus.SinkBackpressure;
            }

            offset += bytes;
        }

        return AudioCodecStatus.Success;
    }

    /// <inheritdoc />
    public AudioCodecStatus Encode(in AudioFrameView frame, IEncodedAudioFrameViewSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        AudioCodecStatus status = Validate(frame.Format, frame.SamplesPerChannel, frame.Data.Length);
        if (status != AudioCodecStatus.Success)
        {
            return status;
        }

        bool littleEndian = OutputFormat.Encoding == AudioEncoding.L16LittleEndian;
        int units = UnitCount(frame.SamplesPerChannel);
        int offset = 0;
        for (int unit = 0; unit < units; unit++)
        {
            int samples = UnitSamples(frame.SamplesPerChannel, units, unit);
            int bytes = samples * bytesPerSampleFrame;
            ReadOnlySpan<byte> data = frame.Data.Slice(offset, bytes);
            if (!littleEndian)
            {
                _ = L16Codec.Encode(data, OutputFormat.Encoding, encodedScratch, out _);
                data = encodedScratch.AsSpan(0, bytes);
            }

            if (!sink.TryWrite(new EncodedAudioFrameView(OutputFormat, data, L16Codec.DurationOf(samples, OutputFormat.SampleRate))))
            {
                return AudioCodecStatus.SinkBackpressure;
            }

            offset += bytes;
        }

        return AudioCodecStatus.Success;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        disposed = true;
        return ValueTask.CompletedTask;
    }

    private int UnitCount(int samplesPerChannel) =>
        (samplesPerChannel + maxSampleFramesPerUnit - 1) / maxSampleFramesPerUnit;

    /// <summary>Splits the frame into equal units; the first <c>samples % units</c> units take one extra sample.</summary>
    private static int UnitSamples(int samplesPerChannel, int units, int unit) =>
        (samplesPerChannel / units) + (unit < samplesPerChannel % units ? 1 : 0);

    private AudioCodecStatus Validate(in AudioFormat format, int samplesPerChannel, int byteLength)
    {
        if (disposed)
        {
            return AudioCodecStatus.Disposed;
        }

        if (format.SampleFormat != InputFormat.SampleFormat ||
            format.SampleRate != InputFormat.SampleRate ||
            format.ChannelCount != InputFormat.ChannelCount)
        {
            return AudioCodecStatus.UnsupportedFormat;
        }

        if (samplesPerChannel <= 0 || (long)samplesPerChannel * bytesPerSampleFrame != byteLength)
        {
            return AudioCodecStatus.InvalidInput;
        }

        return AudioCodecStatus.Success;
    }
}

/// <summary>
/// Creates L16 codecs in either byte order without reflection-based activation.
/// </summary>
public sealed class L16CodecFactory : IAudioCodecFactory
{
    private const int MinDecoderPayloadBytes = 4096;
    private readonly int maxPayloadBytes;

    /// <summary>Initializes a new instance of the <see cref="L16CodecFactory"/> class.</summary>
    /// <param name="maxPayloadBytes">The largest payload per access unit the encoders produce.</param>
    public L16CodecFactory(int maxPayloadBytes = 1200)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPayloadBytes, 4);
        this.maxPayloadBytes = maxPayloadBytes;
    }

    /// <inheritdoc />
    public bool TryCreateDecoder(in EncodedAudioFormat format, out IAudioDecoder decoder)
    {
        if (L16Codec.IsUsableEncodedFormat(format))
        {
            decoder = new L16Decoder(format, Math.Max(MinDecoderPayloadBytes, maxPayloadBytes));
            return true;
        }

        decoder = null!;
        return false;
    }

    /// <inheritdoc />
    public bool TryCreateEncoder(in AudioFormat inputFormat, in EncodedAudioFormat outputFormat, AudioEncodingOptions encoding, out IAudioEncoder encoder)
    {
        if (L16Codec.IsUsablePcmFormat(inputFormat) &&
            L16Codec.IsUsableEncodedFormat(outputFormat) &&
            outputFormat.SampleRate == inputFormat.SampleRate &&
            outputFormat.ChannelCount == inputFormat.ChannelCount)
        {
            encoder = new L16Encoder(inputFormat, outputFormat, maxPayloadBytes);
            return true;
        }

        encoder = null!;
        return false;
    }
}
