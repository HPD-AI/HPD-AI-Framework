using System.Text;
using HPD.Audio.Primitives;

namespace HPD.Audio.Primitives.Tests;

public sealed class WavAudioSourceTests
{
    [Theory]
    [InlineData(8000, 1, 8000, 160)]
    [InlineData(16000, 1, 4321, 320)]
    [InlineData(44100, 2, 44100, 882)]
    [InlineData(48000, 2, 12345, 960)]
    [InlineData(48000, 6, 4800, 960)]
    [InlineData(11025, 1, 11025, 221)]
    public async Task Pcm16_ReadsEverySampleIn20MsFrames(int rate, int channels, int sampleFrames, int maxFrame)
    {
        short[] expected = Wav.Ramp(sampleFrames * channels);
        await using var source = new WavAudioSource(new MemoryStream(Wav.Pcm16(expected, rate, channels)));

        Assert.Equal(rate, source.Format.SampleRate);
        Assert.Equal(channels, source.Format.ChannelCount);
        Assert.Equal(AudioSampleFormat.Pcm16, source.Format.SampleFormat);
        Assert.False(source.CanChangeFormat);
        Assert.Equal(TimeSpan.FromTicks((long)sampleFrames * TimeSpan.TicksPerSecond / rate), source.Duration);
        Assert.Equal(AudioSourceState.Open, source.State);

        (short[] samples, List<int> lengths) = await AudioRead.AllAsync(source);

        Assert.Equal(expected, samples);
        Assert.All(lengths.Take(lengths.Count - 1), length => Assert.InRange(length, maxFrame - 1, maxFrame));
        Assert.Equal(AudioSourceState.Completed, source.State);
        Assert.False((await source.ReadAsync()).HasFrame);
        Assert.False(source.TryRead(out _));
    }

    [Fact]
    public async Task TryRead_ReadsTheSameAudioAsReadAsync()
    {
        short[] expected = Wav.Ramp(48000 * 2);
        byte[] file = Wav.Pcm16(expected, 48000, 2);
        await using var viaAsync = new WavAudioSource(new MemoryStream(file));
        await using var viaSync = new WavAudioSource(new TestStream(file) { MaxReadLength = 777 });

        Assert.Equal(expected, (await AudioRead.AllAsync(viaAsync)).Samples);
        (short[] samples, List<int> lengths) = AudioRead.AllSync(viaSync);
        Assert.Equal(expected, samples);
        Assert.Equal(50, lengths.Count);
        Assert.Equal(AudioSourceState.Completed, viaSync.State);
    }

    [Fact]
    public async Task Frames_CarrySequenceNumberAndCaptureTime()
    {
        await using var source = new WavAudioSource(new MemoryStream(Wav.Pcm16(Wav.Ramp(800), 8000, 1)));
        for (int i = 0; i < 5; i++)
        {
            Assert.True(source.TryRead(out AudioFrame frame));
            Assert.Equal(i, frame.SequenceNumber);
            Assert.Equal(TimeSpan.FromMilliseconds(20 * i), frame.CaptureTime);
            Assert.Equal(TimeSpan.FromMilliseconds(20), frame.Duration);
        }

        Assert.False(source.TryRead(out _));
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData(1, 44100)]
    [InlineData(2, 48000)]
    [InlineData(4, 8000)]
    public async Task ExtensiblePcm_IsAccepted(int channels, int rate)
    {
        short[] expected = Wav.Ramp(rate / 10 * channels);
        byte[] file = Wav.Riff(Wav.FmtExtensible(channels, rate, Wav.PcmSubformat), Wav.Data(Wav.ToBytes(expected)));
        await using var source = new WavAudioSource(new MemoryStream(file));

        Assert.Equal(rate, source.Format.SampleRate);
        Assert.Equal(channels, source.Format.ChannelCount);
        Assert.Equal(expected, (await AudioRead.AllAsync(source)).Samples);
    }

    [Fact]
    public async Task ExtensiblePcm_WithFewerValidBits_IsAccepted()
    {
        short[] expected = Wav.Ramp(160);
        byte[] file = Wav.Riff(Wav.FmtExtensible(1, 8000, Wav.PcmSubformat, validBits: 12), Wav.Data(Wav.ToBytes(expected)));
        await using var source = new WavAudioSource(new MemoryStream(file));
        Assert.Equal(expected, (await AudioRead.AllAsync(source)).Samples);
    }

    [Fact]
    public async Task FmtChunkLargerThanNeeded_IsAccepted()
    {
        // A PCM fmt chunk with cbSize (18 bytes) and an odd-sized one with trailing bytes.
        short[] expected = Wav.Ramp(320);
        foreach (int size in new[] { 18, 19, 50 })
        {
            byte[] file = Wav.Riff(Wav.FmtPcm(1, 8000, size: size), Wav.Data(Wav.ToBytes(expected)));
            await using var source = new WavAudioSource(new TestStream(file));
            Assert.Equal(expected, (await AudioRead.AllAsync(source)).Samples);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownChunks_AreSkipped_IncludingOddSizePadding(bool seekable)
    {
        short[] expected = Wav.Ramp(1000);
        byte[] file = Wav.Riff(
            Wav.Chunk("JUNK", new byte[28]),
            Wav.Chunk("LIST", Encoding.ASCII.GetBytes("INFOx")), // 5 bytes, then a pad byte
            Wav.FmtPcm(1, 16000),
            Wav.Chunk("fact", [0xE8, 0x03, 0x00, 0x00]),
            Wav.Chunk("bext", new byte[1001]), // odd, larger than any scratch buffer
            Wav.Chunk("id3 ", [1, 2, 3]),
            Wav.Data(Wav.ToBytes(expected)),
            Wav.Chunk("LIST", Encoding.ASCII.GetBytes("INFOtrailing"))); // after data: never read as audio
        await using var source = new WavAudioSource(new TestStream(file) { Seekable = seekable });

        Assert.Equal(16000, source.Format.SampleRate);
        Assert.Equal(expected, (await AudioRead.AllAsync(source)).Samples);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TruncatedData_ReadsWhatIsThere(bool seekable)
    {
        short[] present = Wav.Ramp(1001);
        byte[] file = Wav.Riff(Wav.FmtPcm(1, 8000), Wav.Data(Wav.ToBytes(present), declaredSize: 16000));
        await using var source = new WavAudioSource(new TestStream(file) { Seekable = seekable });

        Assert.Equal(seekable ? TimeSpan.FromTicks(1001L * TimeSpan.TicksPerSecond / 8000) : TimeSpan.FromSeconds(1), source.Duration);
        (short[] samples, List<int> lengths) = await AudioRead.AllAsync(source);
        Assert.Equal(present, samples);
        Assert.Equal(1001 - (6 * 160), lengths[^1]);
        Assert.Equal(AudioSourceState.Completed, source.State);
    }

    [Fact]
    public async Task TruncatedStereo_DropsThePartialSampleFrame()
    {
        // Two whole stereo sample frames, then one lone left-channel sample.
        byte[] data = Wav.ToBytes([1, 2, 3, 4, 5]);
        byte[] file = Wav.Riff(Wav.FmtPcm(2, 8000), Wav.Data(data, declaredSize: 4000));
        await using var source = new WavAudioSource(new MemoryStream(file));

        (short[] samples, List<int> lengths) = await AudioRead.AllAsync(source);
        Assert.Equal([1, 2, 3, 4], samples);
        Assert.Equal([2], lengths);
    }

    [Fact]
    public async Task OddDataSize_DropsTheTrailingByte()
    {
        byte[] data = [.. Wav.ToBytes([10, 20, 30]), 0x55];
        byte[] file = Wav.Riff(Wav.FmtPcm(1, 8000), Wav.Chunk("data", data));
        await using var source = new WavAudioSource(new MemoryStream(file));
        Assert.Equal([10, 20, 30], (await AudioRead.AllAsync(source)).Samples);
    }

    [Theory]
    [InlineData(0xFFFFFFFFu, 0xFFFFFFFFu, true)]
    [InlineData(0xFFFFFFFFu, 0xFFFFFFFFu, false)]
    [InlineData(0u, 0u, false)]
    [InlineData(0u, 0xFFFFFFFFu, true)]
    [InlineData(0xFFFFFFFFu, 0u, false)]
    public async Task StreamingDataSize_ReadsToTheEnd(uint riffSize, uint dataSize, bool seekable)
    {
        short[] expected = Wav.Ramp(2500);
        byte[] file = Wav.Riff(riffSize, "RIFF", "WAVE", Wav.FmtPcm(1, 8000), Wav.Data(Wav.ToBytes(expected), declaredSize: dataSize));
        await using var source = new WavAudioSource(new TestStream(file) { Seekable = seekable });

        Assert.Equal(seekable ? TimeSpan.FromTicks(2500L * TimeSpan.TicksPerSecond / 8000) : null, source.Duration);
        Assert.Equal(expected, (await AudioRead.AllAsync(source)).Samples);
        Assert.Equal(AudioSourceState.Completed, source.State);
    }

    [Fact]
    public async Task ZeroDataSize_WithARealRiffSize_IsEmpty()
    {
        byte[] file = Wav.Riff(
            Wav.FmtPcm(1, 8000),
            Wav.Chunk("data", []),
            Wav.Chunk("LIST", Encoding.ASCII.GetBytes("INFOnot audio at all")));
        await using var source = new WavAudioSource(new MemoryStream(file));

        Assert.Equal(TimeSpan.Zero, source.Duration);
        Assert.Empty((await AudioRead.AllAsync(source)).Samples);
        Assert.Equal(AudioSourceState.Completed, source.State);
    }

    [Theory]
    [InlineData(8, "8-bit PCM")]
    [InlineData(24, "24-bit PCM")]
    [InlineData(32, "32-bit PCM")]
    public void OtherPcmBitDepths_AreRejected(int bits, string named)
    {
        byte[] file = Wav.Riff(Wav.FmtPcm(1, 8000, bitsPerSample: bits), Wav.Data(new byte[64]));
        NotSupportedException error = Assert.Throws<NotSupportedException>(() => new WavAudioSource(new MemoryStream(file)));
        Assert.Contains(named, error.Message);
    }

    [Theory]
    [InlineData(0x0002, "Microsoft ADPCM")]
    [InlineData(0x0003, "IEEE float")]
    [InlineData(0x0006, "A-law")]
    [InlineData(0x0007, "mu-law")]
    [InlineData(0x0011, "IMA ADPCM")]
    [InlineData(0x0055, "MPEG Layer III")]
    [InlineData(0x1234, "format tag 0x1234")]
    public void NonPcmFormats_AreRejectedByName(int tag, string named)
    {
        byte[] file = Wav.Riff(Wav.FmtPcm(1, 8000, bitsPerSample: 16, tag: (ushort)tag), Wav.Data(new byte[64]));
        NotSupportedException error = Assert.Throws<NotSupportedException>(() => new WavAudioSource(new MemoryStream(file)));
        Assert.Contains(named, error.Message);
    }

    [Fact]
    public void ExtensibleNonPcm_IsRejectedByName()
    {
        byte[] floatFile = Wav.Riff(Wav.FmtExtensible(2, 48000, Wav.Subformat(0x0003), bitsPerSample: 32, validBits: 32), Wav.Data(new byte[64]));
        Assert.Contains("IEEE float", Assert.Throws<NotSupportedException>(() => new WavAudioSource(new MemoryStream(floatFile))).Message);

        byte[] pcm24 = Wav.Riff(Wav.FmtExtensible(2, 48000, Wav.PcmSubformat, bitsPerSample: 24, validBits: 24), Wav.Data(new byte[60]));
        Assert.Contains("24-bit PCM", Assert.Throws<NotSupportedException>(() => new WavAudioSource(new MemoryStream(pcm24))).Message);

        byte[] otherGuid = [.. Wav.PcmSubformat];
        otherGuid[15] = 0x00;
        byte[] unknown = Wav.Riff(Wav.FmtExtensible(1, 8000, otherGuid), Wav.Data(new byte[64]));
        string message = Assert.Throws<NotSupportedException>(() => new WavAudioSource(new MemoryStream(unknown))).Message;
        Assert.Contains("subformat", message);
        Assert.Contains(new Guid(otherGuid).ToString(), message);
    }

    [Theory]
    [InlineData("RF64", "RF64")]
    [InlineData("BW64", "RF64")]
    [InlineData("RIFX", "RIFX")]
    public void OtherContainers_AreRejectedByName(string magic, string named)
    {
        byte[] file = Wav.Riff(0xFFFFFFFF, magic, "WAVE", Wav.FmtPcm(1, 8000), Wav.Data(new byte[64]));
        Assert.Contains(named, Assert.Throws<NotSupportedException>(() => new WavAudioSource(new MemoryStream(file))).Message);
    }

    public static TheoryData<string, byte[]> MalformedFiles()
    {
        byte[] data = Wav.Data(new byte[64]);
        byte[] fmt = Wav.FmtPcm(1, 8000);
        byte[] full = Wav.Riff(fmt, data);
        return new TheoryData<string, byte[]>
        {
            { "empty", [] },
            { "only RIFF magic", "RIFF"u8.ToArray() },
            { "truncated RIFF header", full[..10] },
            { "not RIFF", Wav.Riff(null, "OggS", "WAVE", fmt, data) },
            { "not WAVE", Wav.Riff(null, "RIFF", "AVI ", fmt, data) },
            { "no chunks", Wav.Riff() },
            { "no fmt chunk", Wav.Riff(Wav.Chunk("LIST", new byte[4])) },
            { "no data chunk", Wav.Riff(fmt, Wav.Chunk("LIST", new byte[4])) },
            { "data before fmt", Wav.Riff(data, fmt) },
            { "truncated chunk header", [.. Wav.Riff(fmt), .. "dat"u8.ToArray()] },
            { "truncated fmt chunk", full[..(12 + 8 + 10)] },
            { "short fmt chunk", Wav.Riff(Wav.Chunk("fmt ", new byte[14]), data) },
            { "duplicate fmt chunk", Wav.Riff(fmt, fmt, data) },
            { "zero channels", Wav.Riff(Wav.FmtPcm(0, 8000, blockAlign: 2), data) },
            { "zero sample rate", Wav.Riff(Wav.FmtPcm(1, 0), data) },
            { "wrong block align", Wav.Riff(Wav.FmtPcm(2, 8000, blockAlign: 2), data) },
            { "short extensible fmt", Wav.Riff(Wav.FmtExtensible(1, 8000, Wav.PcmSubformat, size: 18), data) },
            { "short extensible extension", Wav.Riff(Wav.FmtExtensible(1, 8000, Wav.PcmSubformat, extensionSize: 10), data) },
            { "valid bits above container", Wav.Riff(Wav.FmtExtensible(1, 8000, Wav.PcmSubformat, validBits: 20), data) },
            { "chunk overruns the file before data", Wav.Riff(fmt, Wav.Chunk("LIST", new byte[4], declaredSize: 100000), data) },
        };
    }

    [Theory]
    [MemberData(nameof(MalformedFiles))]
    public void MalformedHeaders_ThrowInvalidData(string description, byte[] file)
    {
        Assert.Throws<InvalidDataException>(() => new WavAudioSource(new MemoryStream(file)));
        Assert.Throws<InvalidDataException>(() => new WavAudioSource(new TestStream(file)));
        Assert.NotEmpty(description);
    }

    [Fact]
    public async Task LeaveOpen_KeepsTheStreamOpen()
    {
        var stream = new TestStream(Wav.Pcm16(Wav.Ramp(320), 8000, 1));
        var source = new WavAudioSource(stream, leaveOpen: true);
        await AudioRead.AllAsync(source);
        await source.DisposeAsync();

        Assert.False(stream.IsDisposed);
        Assert.Equal(AudioSourceState.Disposed, source.State);
    }

    [Fact]
    public async Task WithoutLeaveOpen_DisposesTheStream()
    {
        var stream = new TestStream(Wav.Pcm16(Wav.Ramp(320), 8000, 1));
        var source = new WavAudioSource(stream);
        Assert.True(source.TryRead(out _));
        await source.DisposeAsync();

        Assert.True(stream.IsDisposed);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ConstructorFailure_DisposesTheStreamOnlyWhenOwned(bool leaveOpen, bool expectDisposed)
    {
        var stream = new TestStream(Wav.Riff(Wav.FmtPcm(1, 8000, bitsPerSample: 8), Wav.Data(new byte[8])));
        Assert.Throws<NotSupportedException>(() => new WavAudioSource(stream, leaveOpen));
        Assert.Equal(expectDisposed, stream.IsDisposed);

        var malformed = new TestStream("RIFF????WAVE"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => new WavAudioSource(malformed, leaveOpen));
        Assert.Equal(expectDisposed, malformed.IsDisposed);
    }

    [Fact]
    public void Constructor_RejectsNullAndUnreadableStreams()
    {
        Assert.Throws<ArgumentNullException>(() => new WavAudioSource((Stream)null!));
        var closed = new TestStream([]);
        closed.Dispose();
        Assert.Throws<ArgumentException>("stream", () => new WavAudioSource(closed, leaveOpen: true));
        Assert.Throws<ArgumentException>(() => new WavAudioSource(""));
        Assert.Throws<ArgumentNullException>(() => new WavAudioSource((string)null!));
    }

    [Fact]
    public async Task Path_ReadsTheFileAndClosesItOnDispose()
    {
        string directory = Directory.CreateTempSubdirectory("hpd-wav-").FullName;
        try
        {
            string path = Path.Combine(directory, "clip.wav");
            short[] expected = Wav.Ramp(44100 * 2 * 3);
            await File.WriteAllBytesAsync(path, Wav.Riff(Wav.Chunk("LIST", new byte[7]), Wav.FmtPcm(2, 44100), Wav.Data(Wav.ToBytes(expected))));

            var source = new WavAudioSource(path);
            Assert.Equal(TimeSpan.FromSeconds(3), source.Duration);
            Assert.Equal(expected, (await AudioRead.AllAsync(source)).Samples);
            await source.DisposeAsync();

            // The file is closed: it opens exclusively.
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
            }

            string missing = Path.Combine(directory, "missing.wav");
            Assert.Throws<FileNotFoundException>(() => new WavAudioSource(missing));

            string bad = Path.Combine(directory, "bad.wav");
            await File.WriteAllBytesAsync(bad, Wav.Riff(Wav.FmtPcm(1, 8000, tag: 3), Wav.Data(new byte[8])));
            Assert.Throws<NotSupportedException>(() => new WavAudioSource(bad));
            using (new FileStream(bad, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Dispose_EndsReadingAndIsIdempotent()
    {
        var source = new WavAudioSource(new MemoryStream(Wav.Pcm16(Wav.Ramp(8000), 8000, 1)));
        Assert.True(source.TryRead(out _));
        await source.DisposeAsync();
        await source.DisposeAsync();

        Assert.Equal(AudioSourceState.Disposed, source.State);
        Assert.False(source.TryRead(out _));
        AudioSourceException error = await Assert.ThrowsAsync<AudioSourceException>(async () => await source.ReadAsync());
        Assert.Equal(AudioStreamErrorKind.Disposed, error.Kind);
    }

    [Fact]
    public async Task Dispose_DuringAPendingRead_FailsThatReadAsDisposed()
    {
        var stream = new TestStream(Wav.Pcm16(Wav.Ramp(8000), 8000, 1)) { MaxReadLength = 100, BlockAfter = 44 + 100 };
        var source = new WavAudioSource(stream);
        ValueTask<AudioReadResult> pending = source.ReadAsync();
        await stream.ReadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pending.IsCompleted);

        await source.DisposeAsync();

        AudioSourceException error = await Assert.ThrowsAsync<AudioSourceException>(async () => await pending);
        Assert.Equal(AudioStreamErrorKind.Disposed, error.Kind);
        Assert.True(stream.IsDisposed);
        Assert.Equal(AudioSourceState.Disposed, source.State);
    }

    [Fact]
    public async Task SecondReadWhileOneIsPending_IsRefused()
    {
        var stream = new TestStream(Wav.Pcm16(Wav.Ramp(8000), 8000, 1)) { BlockAfter = 44 };
        await using var source = new WavAudioSource(stream);
        using var cts = new CancellationTokenSource();
        ValueTask<AudioReadResult> pending = source.ReadAsync(cts.Token);
        await stream.ReadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(source.TryRead(out _));
        AudioSourceException error = await Assert.ThrowsAsync<AudioSourceException>(async () => await source.ReadAsync());
        Assert.Equal(AudioStreamErrorKind.Unknown, error.Kind);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
    }

    [Fact]
    public async Task CanceledRead_ResumesTheSameFrameWithoutLosingAudio()
    {
        short[] expected = Wav.Ramp(800);
        var stream = new TestStream(Wav.Pcm16(expected, 8000, 1)) { MaxReadLength = 100, BlockAfter = 44 + 100 };
        await using var source = new WavAudioSource(stream);
        using var cts = new CancellationTokenSource();
        ValueTask<AudioReadResult> pending = source.ReadAsync(cts.Token);
        await stream.ReadBlocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.Equal(AudioSourceState.Open, source.State);

        stream.BlockAfter = null;
        (short[] samples, List<int> lengths) = await AudioRead.AllAsync(source);
        Assert.Equal(expected, samples);
        Assert.Equal([160, 160, 160, 160, 160], lengths);
    }

    [Fact]
    public async Task StreamFailure_FailsTheSource()
    {
        var stream = new TestStream(Wav.Pcm16(Wav.Ramp(8000), 8000, 1)) { FailAfter = 44 + 320 };
        await using var source = new WavAudioSource(stream);
        Assert.True((await source.ReadAsync()).HasFrame);

        AudioSourceException error = await Assert.ThrowsAsync<AudioSourceException>(async () => await source.ReadAsync());
        Assert.Equal(AudioStreamErrorKind.TransportFailure, error.Kind);
        Assert.IsType<IOException>(error.InnerException);
        Assert.Equal(AudioSourceState.Failed, source.State);

        Assert.Equal(AudioStreamErrorKind.TransportFailure, Assert.Throws<AudioSourceException>(() => source.TryRead(out _)).Kind);
        Assert.Equal(AudioStreamErrorKind.TransportFailure, (await Assert.ThrowsAsync<AudioSourceException>(async () => await source.ReadAsync())).Kind);
    }

    [Fact]
    public async Task ReadAsync_HonorsAnAlreadyCanceledToken()
    {
        await using var source = new WavAudioSource(new MemoryStream(Wav.Pcm16(Wav.Ramp(320), 8000, 1)));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await source.ReadAsync(cts.Token));
        Assert.Equal(2, (await AudioRead.AllAsync(source)).FrameLengths.Count);
    }

    [Fact]
    public async Task SteadyStateReading_DoesNotAllocate()
    {
        byte[] file = Wav.Pcm16(Wav.Ramp(48000 * 2 * 30), 48000, 2);
        await using var viaAsync = new WavAudioSource(new MemoryStream(file));
        await using var viaSync = new WavAudioSource(new MemoryStream(file));
        for (int i = 0; i < 10; i++)
        {
            await viaAsync.ReadAsync();
            viaSync.TryRead(out _);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; i++)
        {
            Assert.True(AudioRead.Synchronously(viaAsync.ReadAsync()).HasFrame);
            Assert.True(viaSync.TryRead(out _));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
