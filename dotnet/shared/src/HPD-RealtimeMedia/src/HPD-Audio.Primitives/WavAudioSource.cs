#nullable enable

using System.Buffers;
using System.Buffers.Binary;

namespace HPD.Audio.Primitives;

/// <summary>
/// An audio source that streams a RIFF/WAVE file holding 16-bit PCM, in 20 ms frames in the file's own
/// sample rate and channel count.
/// </summary>
/// <remarks>
/// <para>
/// The source accepts 16-bit PCM (format tag 1) and <c>WAVE_FORMAT_EXTENSIBLE</c> (0xFFFE) with the PCM
/// subformat, at any sample rate and channel count. Any other encoding, such as 8-bit, 24-bit or 32-bit
/// PCM, IEEE float, A-law, mu-law, ADPCM, RF64 or big-endian RIFX, fails with
/// <see cref="NotSupportedException"/> naming the encoding. A header that does not follow the RIFF/WAVE
/// layout fails with <see cref="InvalidDataException"/>.
/// </para>
/// <para>
/// Chunks other than <c>fmt </c> and <c>data</c> (such as <c>LIST</c>, <c>fact</c> or <c>JUNK</c>) are
/// skipped, including their pad byte when their size is odd. A data size of 0xFFFFFFFF, or of 0 when the
/// RIFF size is also 0 or 0xFFFFFFFF, marks a file written as a stream: the source reads to the end of
/// the stream. A data size larger than the stream (a truncated file) plays the audio that is there.
/// A partial sample frame at the end of the data is dropped.
/// </para>
/// <para>
/// The constructors read the header synchronously. Audio is read from the stream one frame at a time
/// and the file is never loaded whole. The source reuses one rented buffer, so a frame's
/// <see cref="AudioFrame.Data"/> is valid until the next read or until the source is disposed; copy it
/// to keep it longer. <see cref="TryRead"/> reads synchronously from the stream; use
/// <see cref="ReadAsync"/> for a stream whose reads wait on a network. One reader at a time.
/// </para>
/// <para>
/// The source does not resample or remix: <see cref="Format"/> is the file's format.
/// </para>
/// </remarks>
public sealed class WavAudioSource : IAudioSource
{
    private const uint UnknownSize = 0xFFFFFFFF;
    private const int MaxFormatBytes = 40;
    private const ushort PcmTag = 0x0001;
    private const ushort ExtensibleTag = 0xFFFE;

    // KSDATAFORMAT_SUBTYPE_PCM is 00000001-0000-0010-8000-00AA00389B71. The first two bytes of the
    // little-endian GUID hold the format tag; the remaining fourteen are the same for every tag.
    private static ReadOnlySpan<byte> SubformatGuidTail =>
        [0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    private readonly object gate = new();
    private readonly Stream stream;
    private readonly bool leaveOpen;
    private readonly int blockAlign;
    private readonly long? dataLength;
    private byte[]? buffer;
    private int filled;
    private long dataConsumed;
    private long frameIndex;
    private long position;
    private bool endOfData;
    private bool reading;
    private bool disposed;
    private bool streamReleased;
    private Exception? failure;

    /// <summary>Initializes a new instance of the <see cref="WavAudioSource"/> class that reads the file at <paramref name="path"/>.</summary>
    /// <param name="path">The path of the WAV file.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null or empty.</exception>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="NotSupportedException">The file holds an encoding other than 16-bit PCM.</exception>
    /// <exception cref="InvalidDataException">The file is not a well-formed RIFF/WAVE file.</exception>
    /// <remarks>The source owns the file and closes it when disposed, or when the constructor throws.</remarks>
    public WavAudioSource(string path)
        : this(OpenFile(path), leaveOpen: false)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="WavAudioSource"/> class that reads WAV data from <paramref name="stream"/>.</summary>
    /// <param name="stream">A readable stream positioned at the start of the RIFF header.</param>
    /// <param name="leaveOpen">
    /// <see langword="true"/> to leave <paramref name="stream"/> open when the source is disposed;
    /// <see langword="false"/> to dispose it with the source, or when the constructor throws.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> is not readable.</exception>
    /// <exception cref="NotSupportedException">The stream holds an encoding other than 16-bit PCM.</exception>
    /// <exception cref="InvalidDataException">The stream is not a well-formed RIFF/WAVE file.</exception>
    public WavAudioSource(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
        {
            if (!leaveOpen)
            {
                stream.Dispose();
            }

            throw new ArgumentException("The stream must be readable.", nameof(stream));
        }

        this.stream = stream;
        this.leaveOpen = leaveOpen;
        Header header;
        try
        {
            header = ReadHeader(stream);
        }
        catch
        {
            if (!leaveOpen)
            {
                stream.Dispose();
            }

            throw;
        }

        Format = header.Format;
        blockAlign = header.BlockAlign;
        dataLength = header.DataLength;
        Duration = header.AvailableBytes is { } available
            ? AudioFrameClock.ToTime(available / blockAlign, Format.SampleRate)
            : null;
        buffer = ArrayPool<byte>.Shared.Rent(AudioFrameClock.MaxSamplesPerFrame(Format.SampleRate) * blockAlign);
    }

    /// <summary>Gets the file's format: PCM16 at the file's sample rate and channel count.</summary>
    public AudioFormat Format { get; }

    /// <inheritdoc />
    public bool CanChangeFormat => false;

    /// <summary>
    /// Gets the length of the audio the file holds, as known when the source opened, or
    /// <see langword="null"/> when the file was written as a stream and the stream cannot seek.
    /// </summary>
    /// <remarks>For a truncated file on a seekable stream this is the audio actually present, not the declared size.</remarks>
    public TimeSpan? Duration { get; }

    /// <inheritdoc />
    public AudioSourceState State
    {
        get
        {
            lock (gate)
            {
                if (disposed)
                {
                    return AudioSourceState.Disposed;
                }

                if (failure is not null)
                {
                    return AudioSourceState.Failed;
                }

                return endOfData && filled == 0 ? AudioSourceState.Completed : AudioSourceState.Open;
            }
        }
    }

    /// <summary>Reads the next frame synchronously from the stream.</summary>
    /// <param name="frame">The frame, valid until the next read or until the source is disposed.</param>
    /// <returns><see langword="true"/> when a frame was read; <see langword="false"/> when the source completed, is disposed or another read is in progress.</returns>
    /// <exception cref="AudioSourceException">
    /// The stream failed (<see cref="AudioStreamErrorKind.TransportFailure"/>), or the source was disposed
    /// while this read was in progress (<see cref="AudioStreamErrorKind.Disposed"/>).
    /// </exception>
    public bool TryRead(out AudioFrame frame)
    {
        if (!TryBeginRead(out bool completed) || completed)
        {
            frame = default;
            return false;
        }

        bool hasFrame = false;
        frame = default;
        Exception? error = null;
        try
        {
            byte[] target = buffer!;
            int targetBytes = AudioFrameClock.SamplesInFrame(frameIndex, Format.SampleRate) * blockAlign;
            while (filled < targetBytes && !endOfData)
            {
                int want = NextReadLength(targetBytes);
                if (want == 0)
                {
                    endOfData = true;
                    break;
                }

                int read = stream.Read(target, filled, want);
                Advance(read);
            }

            hasFrame = TryCompleteFrame(target, out frame);
        }
        catch (Exception exception)
        {
            error = exception;
        }

        EndRead(error, ref hasFrame);
        return hasFrame;
    }

    /// <summary>Reads the next frame from the stream.</summary>
    /// <param name="cancellationToken">A token that cancels the read; a canceled read resumes the same frame on the next read.</param>
    /// <returns>The next frame, valid until the next read or until the source is disposed, or a completion result.</returns>
    /// <exception cref="AudioSourceException">
    /// The source is disposed (<see cref="AudioStreamErrorKind.Disposed"/>), the stream failed
    /// (<see cref="AudioStreamErrorKind.TransportFailure"/>), or another read is in progress
    /// (<see cref="AudioStreamErrorKind.Unknown"/>).
    /// </exception>
    public ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryBeginRead(out bool completed))
        {
            lock (gate)
            {
                if (disposed)
                {
                    throw new AudioSourceException(AudioStreamErrorKind.Disposed, "The WAV audio source is disposed.");
                }
            }

            throw new AudioSourceException(AudioStreamErrorKind.Unknown, "Another read of the WAV audio source is in progress.");
        }

        if (completed)
        {
            return new ValueTask<AudioReadResult>(new AudioReadResult { HasFrame = false });
        }

        // Reads that complete synchronously (a cached file, a memory stream) finish here without an
        // async state machine; the first read that has to wait continues in ContinueReadAsync.
        bool hasFrame = false;
        AudioFrame frame = default;
        Exception? error = null;
        try
        {
            byte[] target = buffer!;
            int targetBytes = AudioFrameClock.SamplesInFrame(frameIndex, Format.SampleRate) * blockAlign;
            while (filled < targetBytes && !endOfData)
            {
                int want = NextReadLength(targetBytes);
                if (want == 0)
                {
                    endOfData = true;
                    break;
                }

                ValueTask<int> pending = stream.ReadAsync(target.AsMemory(filled, want), cancellationToken);
                if (!pending.IsCompletedSuccessfully)
                {
                    return ContinueReadAsync(pending, target, targetBytes, cancellationToken);
                }

                Advance(pending.Result);
            }

            hasFrame = TryCompleteFrame(target, out frame);
        }
        catch (Exception exception)
        {
            error = exception;
        }

        EndRead(error, ref hasFrame);
        return new ValueTask<AudioReadResult>(hasFrame ? new AudioReadResult { HasFrame = true, Frame = frame } : new AudioReadResult { HasFrame = false });
    }

    /// <summary>
    /// Disposes the source: returns its buffer and, unless the stream was opened with <c>leaveOpen</c>,
    /// disposes the stream. A read in progress fails with <see cref="AudioStreamErrorKind.Disposed"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        byte[]? rented = null;
        bool releaseStream;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;

            // An owned stream is disposed now even when a read is in progress, which unblocks that
            // read. The buffer the read is filling is returned by the read itself when it ends.
            releaseStream = !leaveOpen && !streamReleased;
            streamReleased = true;
            if (!reading)
            {
                rented = buffer;
                buffer = null;
            }
        }

        if (rented is not null)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        if (releaseStream)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<AudioReadResult> ContinueReadAsync(ValueTask<int> pending, byte[] target, int targetBytes, CancellationToken cancellationToken)
    {
        bool hasFrame = false;
        AudioFrame frame = default;
        Exception? error = null;
        try
        {
            Advance(await pending.ConfigureAwait(false));
            while (filled < targetBytes && !endOfData)
            {
                int want = NextReadLength(targetBytes);
                if (want == 0)
                {
                    endOfData = true;
                    break;
                }

                Advance(await stream.ReadAsync(target.AsMemory(filled, want), cancellationToken).ConfigureAwait(false));
            }

            hasFrame = TryCompleteFrame(target, out frame);
        }
        catch (Exception exception)
        {
            error = exception;
        }

        EndRead(error, ref hasFrame);
        return hasFrame ? new AudioReadResult { HasFrame = true, Frame = frame } : new AudioReadResult { HasFrame = false };
    }

    private static FileStream OpenFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });
    }

    // Returns false when the source cannot be read now (disposed, or another read in progress). On
    // true, completed says the source already finished; otherwise the caller owns the read.
    private bool TryBeginRead(out bool completed)
    {
        lock (gate)
        {
            completed = false;
            if (disposed || reading)
            {
                return false;
            }

            if (failure is not null)
            {
                throw new AudioSourceException(AudioStreamErrorKind.TransportFailure, "The WAV stream failed during an earlier read.", failure);
            }

            if (endOfData && filled == 0)
            {
                completed = true;
                return true;
            }

            reading = true;
            return true;
        }
    }

    private void EndRead(Exception? error, ref bool hasFrame)
    {
        byte[]? rented = null;
        bool wasDisposed;
        lock (gate)
        {
            reading = false;
            wasDisposed = disposed;
            if (wasDisposed)
            {
                rented = buffer;
                buffer = null;
            }
            else if (error is not null and not OperationCanceledException)
            {
                failure = error;
            }
        }

        if (rented is not null)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        if (wasDisposed)
        {
            hasFrame = false;
            throw new AudioSourceException(AudioStreamErrorKind.Disposed, "The WAV audio source was disposed during the read.", error);
        }

        if (error is OperationCanceledException)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        }

        if (error is not null)
        {
            throw new AudioSourceException(AudioStreamErrorKind.TransportFailure, "The WAV stream failed while reading audio.", error);
        }
    }

    private int NextReadLength(int targetBytes)
    {
        int want = targetBytes - filled;
        return dataLength is { } length ? (int)Math.Min(want, length - dataConsumed) : want;
    }

    private void Advance(int read)
    {
        if (read == 0)
        {
            endOfData = true;
            return;
        }

        filled += read;
        dataConsumed += read;
        if (dataLength is { } length && dataConsumed >= length)
        {
            endOfData = true;
        }
    }

    private bool TryCompleteFrame(byte[] target, out AudioFrame frame)
    {
        int samples = filled / blockAlign;
        filled = 0;
        if (samples == 0)
        {
            // Only reached at the end of the data: a partial sample frame there is dropped.
            frame = default;
            return false;
        }

        frame = new AudioFrame
        {
            Data = target.AsMemory(0, samples * blockAlign),
            Format = Format,
            SamplesPerChannel = samples,
            SequenceNumber = frameIndex,
            CaptureTime = AudioFrameClock.ToTime(position, Format.SampleRate)
        };
        frameIndex++;
        position += samples;
        return true;
    }

    private static Header ReadHeader(Stream stream)
    {
        Span<byte> riff = stackalloc byte[12];
        int read = stream.ReadAtLeast(riff, riff.Length, throwOnEndOfStream: false);
        if (read < 4)
        {
            throw new InvalidDataException("The stream is too short to be a WAV file.");
        }

        ReadOnlySpan<byte> magic = riff[..4];
        if (magic.SequenceEqual("RF64"u8) || magic.SequenceEqual("BW64"u8))
        {
            throw new NotSupportedException("RF64 (64-bit RIFF) WAV files are not supported; only 16-bit PCM in a RIFF/WAVE file is.");
        }

        if (magic.SequenceEqual("RIFX"u8))
        {
            throw new NotSupportedException("Big-endian RIFX WAV files are not supported; only 16-bit PCM in a little-endian RIFF/WAVE file is.");
        }

        if (!magic.SequenceEqual("RIFF"u8))
        {
            throw new InvalidDataException("The stream is not a RIFF file: it does not start with 'RIFF'.");
        }

        if (read < riff.Length)
        {
            throw new InvalidDataException("The RIFF header is truncated.");
        }

        if (!riff[8..12].SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("The RIFF file is not a WAVE file: its form type is not 'WAVE'.");
        }

        uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(riff[4..]);
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> formatBody = stackalloc byte[MaxFormatBytes];
        AudioFormat format = default;
        int blockAlign = 0;
        bool hasFormat = false;
        while (true)
        {
            read = stream.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false);
            if (read == 0)
            {
                throw new InvalidDataException(hasFormat ? "The WAV file has no data chunk." : "The WAV file has no fmt chunk.");
            }

            if (read < chunk.Length)
            {
                throw new InvalidDataException("A chunk header in the WAV file is truncated.");
            }

            ReadOnlySpan<byte> id = chunk[..4];
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (id.SequenceEqual("fmt "u8))
            {
                if (hasFormat)
                {
                    throw new InvalidDataException("The WAV file has more than one fmt chunk.");
                }

                if (size < 16)
                {
                    throw new InvalidDataException($"The fmt chunk is {size} bytes; it must be at least 16.");
                }

                int take = (int)Math.Min(size, MaxFormatBytes);
                if (stream.ReadAtLeast(formatBody[..take], take, throwOnEndOfStream: false) < take)
                {
                    throw new InvalidDataException("The fmt chunk is truncated.");
                }

                (format, blockAlign) = ParseFormat(formatBody[..take]);
                hasFormat = true;
                Skip(stream, size - take + (size & 1));
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (!hasFormat)
                {
                    throw new InvalidDataException("The data chunk comes before the fmt chunk.");
                }

                bool streamed = size == UnknownSize || (size == 0 && riffSize is 0 or UnknownSize);
                long? dataLength = streamed ? null : size;
                long? available = dataLength;
                if (stream.CanSeek)
                {
                    long remaining = Math.Max(0, stream.Length - stream.Position);
                    available = dataLength is { } declared ? Math.Min(declared, remaining) : remaining;
                }

                return new Header(format, blockAlign, dataLength, available);
            }
            else
            {
                Skip(stream, (long)size + (size & 1));
            }
        }
    }

    private static (AudioFormat Format, int BlockAlign) ParseFormat(ReadOnlySpan<byte> body)
    {
        ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(body);
        ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
        uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
        ushort blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(body[12..]);
        ushort bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);
        if (tag == ExtensibleTag)
        {
            if (body.Length < MaxFormatBytes)
            {
                throw new InvalidDataException($"The WAVE_FORMAT_EXTENSIBLE fmt chunk is {body.Length} bytes; it must be at least {MaxFormatBytes}.");
            }

            ushort extensionSize = BinaryPrimitives.ReadUInt16LittleEndian(body[16..]);
            if (extensionSize < 22)
            {
                throw new InvalidDataException($"The WAVE_FORMAT_EXTENSIBLE extension is {extensionSize} bytes; it must be at least 22.");
            }

            ReadOnlySpan<byte> subformat = body[24..40];
            if (!subformat[2..].SequenceEqual(SubformatGuidTail))
            {
                throw new NotSupportedException($"WAVE_FORMAT_EXTENSIBLE with subformat {new Guid(subformat)} is not supported; only 16-bit PCM is.");
            }

            ushort subformatTag = BinaryPrimitives.ReadUInt16LittleEndian(subformat);
            if (subformatTag != PcmTag)
            {
                throw new NotSupportedException($"WAVE_FORMAT_EXTENSIBLE with subformat {DescribeTag(subformatTag)} is not supported; only 16-bit PCM is.");
            }

            ThrowIfNot16Bit(bitsPerSample);
            ushort validBits = BinaryPrimitives.ReadUInt16LittleEndian(body[18..]);
            if (validBits > bitsPerSample)
            {
                throw new InvalidDataException($"The WAVE_FORMAT_EXTENSIBLE fmt chunk declares {validBits} valid bits in a {bitsPerSample}-bit sample.");
            }
        }
        else if (tag == PcmTag)
        {
            ThrowIfNot16Bit(bitsPerSample);
        }
        else
        {
            throw new NotSupportedException($"WAV format {DescribeTag(tag)} is not supported; only 16-bit PCM is.");
        }

        if (channels == 0)
        {
            throw new InvalidDataException("The fmt chunk declares 0 channels.");
        }

        if (sampleRate == 0 || sampleRate > int.MaxValue)
        {
            throw new InvalidDataException($"The fmt chunk declares an invalid sample rate of {sampleRate} Hz.");
        }

        if (blockAlign != channels * sizeof(short))
        {
            throw new InvalidDataException($"The fmt chunk declares a block alignment of {blockAlign} bytes; 16-bit PCM with {channels} channels needs {channels * sizeof(short)}.");
        }

        var format = new AudioFormat { SampleRate = (int)sampleRate, ChannelCount = channels, SampleFormat = AudioSampleFormat.Pcm16 };
        if ((long)AudioFrameClock.MaxSamplesPerFrame(format.SampleRate) * blockAlign > Array.MaxLength)
        {
            throw new NotSupportedException($"A 20 ms frame of {channels} channels at {sampleRate} Hz is larger than the largest buffer.");
        }

        return (format, blockAlign);
    }

    private static void ThrowIfNot16Bit(ushort bitsPerSample)
    {
        if (bitsPerSample != 16)
        {
            throw new NotSupportedException($"{bitsPerSample}-bit PCM WAV is not supported; only 16-bit PCM is.");
        }
    }

    private static string DescribeTag(ushort tag) => tag switch
    {
        0x0002 => "Microsoft ADPCM (0x0002)",
        0x0003 => "IEEE float (0x0003)",
        0x0006 => "A-law (0x0006)",
        0x0007 => "mu-law (0x0007)",
        0x0011 => "IMA ADPCM (0x0011)",
        0x0031 => "GSM 6.10 (0x0031)",
        0x0050 => "MPEG (0x0050)",
        0x0055 => "MPEG Layer III (0x0055)",
        _ => $"format tag 0x{tag:X4}"
    };

    // Skips count bytes: by seeking when the stream can, otherwise by reading and discarding.
    // Skipping past the end is not an error here; the next chunk header read then finds the end.
    private static void Skip(Stream stream, long count)
    {
        if (count == 0)
        {
            return;
        }

        if (stream.CanSeek)
        {
            stream.Seek(count, SeekOrigin.Current);
            return;
        }

        Span<byte> scratch = stackalloc byte[512];
        while (count > 0)
        {
            int read = stream.Read(scratch[..(int)Math.Min(count, scratch.Length)]);
            if (read == 0)
            {
                return;
            }

            count -= read;
        }
    }

    private readonly record struct Header(AudioFormat Format, int BlockAlign, long? DataLength, long? AvailableBytes);
}
