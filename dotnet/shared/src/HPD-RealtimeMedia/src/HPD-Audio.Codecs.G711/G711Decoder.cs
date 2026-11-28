#nullable enable

using System.Diagnostics;
using System.Runtime.InteropServices;
using HPD.Audio.Primitives;
using HPD.Media.Diagnostics;

namespace HPD.Audio.Codecs.G711;

/// <summary>
/// Managed G.711 decoder using an instance-owned scratch buffer. It conceals lost packets with a
/// <see cref="PcmLossConcealer"/> and crossfades the first good frame after a loss.
/// </summary>
public sealed class G711Decoder : IAudioDecoder, IRealtimeAudioDecoder
{
    private readonly byte[] pcmScratch;
    private readonly PcmLossConcealer? concealer;
    private readonly RealtimeMediaTelemetryEmitters telemetry;
    private readonly bool hasTelemetry;
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="G711Decoder"/> class.</summary>
    public G711Decoder(EncodedAudioFormat inputFormat, int maxPayloadBytes = 4096)
        : this(inputFormat, default, hasTelemetry: false, maxPayloadBytes)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="G711Decoder"/> class with cached telemetry emitters.</summary>
    public G711Decoder(EncodedAudioFormat inputFormat, RealtimeMediaTelemetryEmitters telemetry, int maxPayloadBytes = 4096)
        : this(inputFormat, telemetry, hasTelemetry: true, maxPayloadBytes)
    {
    }

    private G711Decoder(
        EncodedAudioFormat inputFormat,
        RealtimeMediaTelemetryEmitters telemetry,
        bool hasTelemetry,
        int maxPayloadBytes)
    {
        if (!G711Codec.IsSupportedEncoding(inputFormat.Encoding))
        {
            throw new ArgumentException("The input format must be PCMU or PCMA.", nameof(inputFormat));
        }

        if (!G711Codec.IsUsableEncodedFormat(inputFormat))
        {
            throw new ArgumentException("The input format must declare a positive sample rate, channel count, and RTP clock rate when present.", nameof(inputFormat));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPayloadBytes);
        InputFormat = inputFormat;
        OutputFormat = new AudioFormat
        {
            SampleRate = inputFormat.SampleRate,
            ChannelCount = inputFormat.ChannelCount,
            SampleFormat = AudioSampleFormat.Pcm16
        };
        this.telemetry = telemetry;
        this.hasTelemetry = hasTelemetry;
        pcmScratch = new byte[checked(maxPayloadBytes * 2)];
        concealer = inputFormat.SampleRate >= 8000 && inputFormat.ChannelCount <= 2
            ? new PcmLossConcealer(inputFormat.SampleRate, inputFormat.ChannelCount)
            : null;
    }

    /// <summary>Gets the decoder input format.</summary>
    public EncodedAudioFormat InputFormat { get; }

    /// <inheritdoc />
    public AudioFormat OutputFormat { get; }

    /// <inheritdoc />
    /// <remarks>Concealment needs a sample rate of 8 kHz or more and one or two channels; other formats report <see cref="AudioDecoderCapabilities.None"/>.</remarks>
    public AudioDecoderCapabilities Capabilities =>
        concealer is null ? AudioDecoderCapabilities.None : AudioDecoderCapabilities.ConcealLoss;

    /// <inheritdoc />
    public AudioCodecStatus Decode(in AudioDecodeInput input, IAudioFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        long started = Stopwatch.GetTimestamp();
        AudioCodecStatus status = DecodeCore(input.Format, input.Mode, input.Duration, input.Payload.Span, out int bytesWritten);
        if (status != AudioCodecStatus.Success || bytesWritten == 0)
        {
            return status;
        }

        var frame = new AudioFrame
        {
            Data = pcmScratch.AsMemory(0, bytesWritten),
            Format = OutputFormat,
            SamplesPerChannel = bytesWritten / 2 / OutputFormat.ChannelCount,
            RecoveryKind = input.Mode == DecodeMode.ConcealLoss
                ? AudioRecoveryKind.PacketLossConcealment
                : AudioRecoveryKind.None
        };

        if (!sink.TryWrite(frame))
        {
            return AudioCodecStatus.SinkBackpressure;
        }

        EmitTiming(started, input.Payload.Length, bytesWritten);
        return AudioCodecStatus.Success;
    }

    /// <inheritdoc />
    public AudioCodecStatus Decode(in AudioDecodeInputView input, IAudioFrameViewSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        long started = Stopwatch.GetTimestamp();
        AudioCodecStatus status = DecodeCore(input.Format, input.Mode, input.Duration, input.Payload, out int bytesWritten);
        if (status != AudioCodecStatus.Success || bytesWritten == 0)
        {
            return status;
        }

        var frame = new AudioFrameView(
            pcmScratch.AsSpan(0, bytesWritten),
            OutputFormat,
            bytesWritten / 2 / OutputFormat.ChannelCount,
            recoveryKind: input.Mode == DecodeMode.ConcealLoss
                ? AudioRecoveryKind.PacketLossConcealment
                : AudioRecoveryKind.None);

        if (!sink.TryWrite(frame))
        {
            return AudioCodecStatus.SinkBackpressure;
        }

        EmitTiming(started, input.Payload.Length, bytesWritten);
        return AudioCodecStatus.Success;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        disposed = true;
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Decodes a primary payload into the scratch buffer and adds it to the concealment history, or
    /// synthesizes <paramref name="duration"/> of concealment for a lost packet.
    /// </summary>
    private AudioCodecStatus DecodeCore(
        in EncodedAudioFormat format,
        DecodeMode mode,
        TimeSpan duration,
        ReadOnlySpan<byte> payload,
        out int bytesWritten)
    {
        bytesWritten = 0;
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
            if (concealer is null)
            {
                return AudioCodecStatus.InvalidInput;
            }

            long samples = (long)Math.Round(duration.TotalSeconds * OutputFormat.SampleRate);
            if (samples <= 0)
            {
                return AudioCodecStatus.InvalidInput;
            }

            long bytes = samples * OutputFormat.ChannelCount * 2;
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

        if (payload.Length % OutputFormat.ChannelCount != 0)
        {
            return AudioCodecStatus.InvalidInput;
        }

        AudioCodecStatus status = G711Codec.Decode(payload, format.Encoding, pcmScratch, out bytesWritten);
        if (status == AudioCodecStatus.Success && bytesWritten != 0)
        {
            concealer?.ApplyGood(MemoryMarshal.Cast<byte, short>(pcmScratch.AsSpan(0, bytesWritten)));
        }

        return status;
    }

    private bool IsInputFormatSupported(EncodedAudioFormat format)
    {
        return G711Codec.IsUsableEncodedFormat(format) &&
            format.Encoding == InputFormat.Encoding &&
            format.SampleRate == InputFormat.SampleRate &&
            format.ChannelCount == InputFormat.ChannelCount &&
            (format.RtpClockRate ?? format.SampleRate) == (InputFormat.RtpClockRate ?? InputFormat.SampleRate);
    }

    private void EmitTiming(long started, int inputBytes, int outputBytes)
    {
        if (!hasTelemetry)
        {
            return;
        }

        long elapsedTicks = Stopwatch.GetTimestamp() - started;
        _ = telemetry.CodecTiming.Emit(new CodecTimingSample
        {
            Operation = CodecOperation.Decode,
            Encoding = (int)InputFormat.Encoding,
            ElapsedNanoseconds = elapsedTicks * 1_000_000_000L / Stopwatch.Frequency,
            InputBytes = inputBytes,
            OutputBytes = outputBytes
        });
    }
}
