using System.Buffers.Binary;
using System.Text;
using HPD.Audio.Primitives;

namespace HPD.Audio.Primitives.Tests;

/// <summary>Builds WAV files byte by byte, including malformed ones.</summary>
internal static class Wav
{
    public static readonly byte[] PcmSubformat =
        [0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    /// <summary>A complete 16-bit PCM WAV file.</summary>
    public static byte[] Pcm16(short[] samples, int sampleRate, int channels) =>
        Riff(FmtPcm(channels, sampleRate), Data(ToBytes(samples)));

    public static byte[] Riff(params byte[][] chunks) => Riff(null, "RIFF", "WAVE", chunks);

    public static byte[] Riff(uint? riffSize, string magic, string form, params byte[][] chunks)
    {
        using var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes(magic));
        int body = 4 + chunks.Sum(chunk => chunk.Length);
        WriteUInt32(stream, riffSize ?? (uint)body);
        stream.Write(Encoding.ASCII.GetBytes(form));
        foreach (byte[] chunk in chunks)
        {
            stream.Write(chunk);
        }

        return stream.ToArray();
    }

    /// <summary>A chunk: id, size (the body length unless overridden), body, and a pad byte when the body length is odd.</summary>
    public static byte[] Chunk(string id, byte[] body, uint? declaredSize = null, bool pad = true)
    {
        using var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes(id));
        WriteUInt32(stream, declaredSize ?? (uint)body.Length);
        stream.Write(body);
        if (pad && (body.Length & 1) == 1)
        {
            stream.WriteByte(0);
        }

        return stream.ToArray();
    }

    public static byte[] Data(byte[] body, uint? declaredSize = null) => Chunk("data", body, declaredSize, pad: declaredSize is null);

    public static byte[] FmtPcm(int channels, int sampleRate, int bitsPerSample = 16, ushort tag = 1, int? blockAlign = null, int size = 16)
    {
        byte[] body = new byte[size];
        int align = blockAlign ?? (channels * bitsPerSample / 8);
        WriteCommon(body, tag, channels, sampleRate, align, bitsPerSample);
        return Chunk("fmt ", body);
    }

    public static byte[] FmtExtensible(int channels, int sampleRate, byte[] subformat, int bitsPerSample = 16, int validBits = 16, int extensionSize = 22, int size = 40)
    {
        byte[] body = new byte[size];
        WriteCommon(body, 0xFFFE, channels, sampleRate, channels * bitsPerSample / 8, bitsPerSample);
        if (size >= 18)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(16), (ushort)extensionSize);
        }

        if (size >= 40)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(18), (ushort)validBits);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20), channels == 2 ? 0x3u : 0x4u);
            subformat.CopyTo(body.AsSpan(24));
        }

        return Chunk("fmt ", body);
    }

    public static byte[] Subformat(ushort tag)
    {
        byte[] guid = (byte[])PcmSubformat.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(guid, tag);
        return guid;
    }

    public static byte[] ToBytes(short[] samples)
    {
        byte[] bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), samples[i]);
        }

        return bytes;
    }

    /// <summary>Deterministic, distinct sample values, so any misplaced byte shows.</summary>
    public static short[] Ramp(int count)
    {
        short[] samples = new short[count];
        for (int i = 0; i < count; i++)
        {
            samples[i] = (short)((i * 7919) - 16000);
        }

        return samples;
    }

    private static void WriteCommon(byte[] body, ushort tag, int channels, int sampleRate, int blockAlign, int bitsPerSample)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(body, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), (uint)(sampleRate * blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(12), (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(14), (ushort)bitsPerSample);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }
}

internal static class AudioRead
{
    /// <summary>Reads every frame with ReadAsync, checking each frame's shape, and returns the samples.</summary>
    public static async Task<(short[] Samples, List<int> FrameLengths)> AllAsync(IAudioSource source)
    {
        var samples = new List<short>();
        var lengths = new List<int>();
        while (true)
        {
            AudioReadResult result = await source.ReadAsync();
            if (!result.HasFrame)
            {
                break;
            }

            Append(result.Frame, source.Format, samples, lengths);
        }

        return (samples.ToArray(), lengths);
    }

    /// <summary>Reads every frame with TryRead and returns the samples.</summary>
    public static (short[] Samples, List<int> FrameLengths) AllSync(IAudioSource source)
    {
        var samples = new List<short>();
        var lengths = new List<int>();
        while (source.TryRead(out AudioFrame frame))
        {
            Append(frame, source.Format, samples, lengths);
        }

        return (samples.ToArray(), lengths);
    }

    /// <summary>Returns the result of a read that must have completed synchronously.</summary>
    public static AudioReadResult Synchronously(ValueTask<AudioReadResult> pending)
    {
        Assert.True(pending.IsCompletedSuccessfully);
        return pending.GetAwaiter().GetResult();
    }

    public static short[] Samples(in AudioFrame frame)
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        short[] samples = new short[data.Length / 2];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(data[(i * 2)..]);
        }

        return samples;
    }

    private static void Append(in AudioFrame frame, AudioFormat format, List<short> samples, List<int> lengths)
    {
        Assert.Equal(format.SampleRate, frame.Format.SampleRate);
        Assert.Equal(format.ChannelCount, frame.Format.ChannelCount);
        Assert.Equal(AudioSampleFormat.Pcm16, frame.Format.SampleFormat);
        Assert.Equal(frame.SamplesPerChannel * format.ChannelCount * 2, frame.Data.Length);
        Assert.Equal(lengths.Count, frame.SequenceNumber);
        long position = samples.Count / format.ChannelCount;
        Assert.Equal(TimeSpan.FromTicks(position * TimeSpan.TicksPerSecond / format.SampleRate), frame.CaptureTime);
        samples.AddRange(Samples(frame));
        lengths.Add(frame.SamplesPerChannel);
    }
}

/// <summary>A read-only stream over bytes that cannot seek, and can hand out short reads or block.</summary>
internal sealed class TestStream(byte[] bytes) : Stream
{
    private int position;

    public bool Seekable { get; init; }

    /// <summary>The largest number of bytes one read returns.</summary>
    public int MaxReadLength { get; init; } = int.MaxValue;

    /// <summary>When set, the read after this many bytes have been read waits until canceled.</summary>
    public int? BlockAfter { get; set; }

    /// <summary>When set, reads past this offset throw <see cref="IOException"/>.</summary>
    public int? FailAfter { get; set; }

    public TaskCompletionSource ReadBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsDisposed { get; private set; }

    public override bool CanRead => !IsDisposed;

    public override bool CanSeek => Seekable && !IsDisposed;

    public override bool CanWrite => false;

    public override long Length => Seekable ? bytes.Length : throw new NotSupportedException();

    public override long Position
    {
        get => Seekable ? position : throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (FailAfter is { } fail && position >= fail)
        {
            throw new IOException("Simulated read failure.");
        }

        int count = Math.Min(Math.Min(buffer.Length, MaxReadLength), Math.Max(0, bytes.Length - position));
        if (count == 0)
        {
            return 0;
        }

        bytes.AsSpan(position, count).CopyTo(buffer);
        position += count;
        return count;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (BlockAfter is { } block && position >= block)
        {
            ReadBlocked.TrySetResult();
            Task cancelled = Task.Delay(Timeout.Infinite, cancellationToken);
            Task finished = await Task.WhenAny(cancelled, disposed.Task);
            await finished;
        }

        return Read(buffer.Span);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (!Seekable)
        {
            throw new NotSupportedException();
        }

        position = (int)(origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            _ => bytes.Length + offset
        });
        return position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        disposed.TrySetException(new ObjectDisposedException(nameof(TestStream)));
        base.Dispose(disposing);
    }
}
