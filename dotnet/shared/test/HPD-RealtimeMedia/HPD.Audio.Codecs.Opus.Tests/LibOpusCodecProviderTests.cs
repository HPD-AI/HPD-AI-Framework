#nullable enable

using System.Buffers.Binary;
using HPD.Audio.Primitives;

namespace HPD.Audio.Codecs.Opus.Tests;

/// <summary>A theory that runs where libopus loads.</summary>
public sealed class LibOpusTheoryAttribute : TheoryAttribute
{
    public LibOpusTheoryAttribute()
    {
        if (LibOpusLocator.Path is null)
        {
            Skip = "libopus not found: the bundled build is missing (run HPD-Audio.Codecs.Opus.Native/pack/prepare-libopus.cs) and HPD_LIBOPUS_PATH is not set.";
        }
    }
}

/// <summary>
/// Runs when libopus is available: <c>HPD_LIBOPUS_PATH</c>, else the bundled build, else a standard
/// install location. Without one the tests are reported as skipped, not passed.
/// </summary>
public sealed class LibOpusFactAttribute : FactAttribute
{
    public LibOpusFactAttribute()
    {
        if (LibOpusLocator.Path is null)
        {
            Skip = "libopus not found: the bundled build is missing (run HPD-Audio.Codecs.Opus.Native/pack/prepare-libopus.cs) and HPD_LIBOPUS_PATH is not set.";
        }
    }
}

internal static class LibOpusLocator
{
    public static readonly string? Path = Find();

    private static string? Find()
    {
        string? configured = Environment.GetEnvironmentVariable("HPD_LIBOPUS_PATH");
        if (!string.IsNullOrEmpty(configured))
        {
            return File.Exists(configured) ? configured : null;
        }

        // The build HPD-Audio.Codecs.Opus.Native copies into this test's output.
        string file = OperatingSystem.IsWindows() ? "opus.dll" : OperatingSystem.IsMacOS() ? "libopus.dylib" : "libopus.so";
        string bundled = System.IO.Path.Combine(AppContext.BaseDirectory, "runtimes", System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, "native", file);
        if (File.Exists(bundled))
        {
            return bundled;
        }

        string[] candidates =
        [
            "/opt/homebrew/lib/libopus.dylib",
            "/usr/local/lib/libopus.dylib",
            "/usr/lib/x86_64-linux-gnu/libopus.so.0",
            "/usr/lib/aarch64-linux-gnu/libopus.so.0",
            "/usr/lib64/libopus.so.0"
        ];
        return candidates.FirstOrDefault(File.Exists);
    }
}

public sealed class LibOpusCodecProviderTests
{
    private static readonly EncodedAudioFormat WebRtcOpus = new()
    {
        Encoding = AudioEncoding.Opus,
        SampleRate = 48000,
        ChannelCount = 2,
        RtpClockRate = 48000
    };

    private static readonly AudioFormat Stereo48k = new()
    {
        SampleFormat = AudioSampleFormat.Pcm16,
        SampleRate = 48000,
        ChannelCount = 2
    };

    [Fact]
    public void TryCreate_ReportsAMissingLibraryWithoutThrowing()
    {
        bool created = LibOpusCodecProviderFactory.TryCreate(
            new LibOpusOptions { LibraryPath = "/nonexistent/libopus.dylib" },
            out LibOpusCodecProviderFactory? factory,
            out string? error);

        Assert.False(created);
        Assert.Null(factory);
        Assert.Contains("/nonexistent/libopus.dylib", error);
    }

    [LibOpusFact]
    public void TryCreate_LoadsLibopusAndReportsItsVersion()
    {
        using LibOpusCodecProviderFactory factory = CreateFactory();

        Assert.StartsWith("libopus", factory.Version, StringComparison.Ordinal);
    }

    [LibOpusFact]
    public void EncoderSettings_ReadBackThroughTheVariadicCtlCall()
    {
        // opus_encoder_ctl is variadic. A wrong calling convention (for example a plain binding on
        // Apple arm64) sends libopus a garbage value, which this read-back would expose.
        using LibOpusCodecProviderFactory factory = CreateFactory(new LibOpusOptions
        {
            LibraryPath = LibOpusLocator.Path,
            Complexity = 7,
            ExpectedPacketLossPercent = 12
        });
        Assert.True(factory.TryCreateEncoderProvider(Stereo48k, WithFecAndDtx(WebRtcOpus), new OpusCodecOptions(), new AudioEncodingOptions { Bitrate = 41_000 }, out IOpusEncoderProvider encoder));
        using (encoder)
        {
            Assert.Equal(41_000, LibOpusCodecProviderFactory.GetEncoderSetting(encoder, LibOpusNative.GetBitrateRequest));
            Assert.Equal(7, LibOpusCodecProviderFactory.GetEncoderSetting(encoder, LibOpusNative.GetComplexityRequest));
            Assert.Equal(1, LibOpusCodecProviderFactory.GetEncoderSetting(encoder, LibOpusNative.GetInbandFecRequest));
            Assert.Equal(12, LibOpusCodecProviderFactory.GetEncoderSetting(encoder, LibOpusNative.GetPacketLossPercRequest));
            Assert.Equal(1, LibOpusCodecProviderFactory.GetEncoderSetting(encoder, LibOpusNative.GetDtxRequest));
        }

        Assert.True(factory.TryCreateEncoderProvider(Stereo48k, WebRtcOpus, new OpusCodecOptions(), new AudioEncodingOptions(), out IOpusEncoderProvider plain));
        using (plain)
        {
            Assert.Equal(0, LibOpusCodecProviderFactory.GetEncoderSetting(plain, LibOpusNative.GetInbandFecRequest));
            Assert.Equal(0, LibOpusCodecProviderFactory.GetEncoderSetting(plain, LibOpusNative.GetDtxRequest));
        }
    }

    [LibOpusTheory]
    [InlineData(AudioContent.Speech, null, 32_000, 1)]
    [InlineData(AudioContent.Music, null, 96_000, 0)]
    [InlineData(AudioContent.Music, 128_000, 128_000, 0)]
    public void EachAudioHasItsOwnRate_AndMusicIsNeverSentDiscontinuously(AudioContent content, int? asked, int bitrate, int dtx)
    {
        using LibOpusCodecProviderFactory factory = CreateFactory();
        var encoding = new AudioEncodingOptions { Content = content, Bitrate = asked };

        // The peer asks for DTX and FEC: music takes the second alone.
        Assert.True(factory.TryCreateEncoderProvider(Stereo48k, WithFecAndDtx(WebRtcOpus), new OpusCodecOptions(), encoding, out IOpusEncoderProvider encoder));
        using (encoder)
        {
            Assert.Equal(bitrate, encoder.ConfiguredBitrate);
            Assert.Equal(bitrate, LibOpusCodecProviderFactory.GetEncoderSetting(encoder, LibOpusNative.GetBitrateRequest));
            Assert.Equal(dtx, LibOpusCodecProviderFactory.GetEncoderSetting(encoder, LibOpusNative.GetDtxRequest));
        }
    }

    // The configuration number of an Opus packet (RFC 6716 section 3.1) says which of its codecs made it: below 16, the
    // speech codec takes part; from 16 on it is CELT, the music codec, alone.
    [LibOpusTheory]
    [InlineData(AudioContent.Speech, false)]
    [InlineData(AudioContent.Music, true)]
    public async Task MusicStaysWithTheMusicCodec_WhenThePeerAsksForForwardErrorCorrection(AudioContent content, bool celt)
    {
        using LibOpusCodecProviderFactory provider = CreateFactory();
        Assert.True(new OpusCodecFactory(provider).TryCreateEncoder(
            Stereo48k, WithFecAndDtx(WebRtcOpus), new AudioEncodingOptions { Content = content }, out IAudioEncoder encoder));
        await using (encoder)
        {
            var packets = new CollectingEncodedSink();
            for (int frame = 0; frame < 50; frame++)
            {
                Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrame { Data = Sine(440, 960, frame * 960), Format = Stereo48k, SamplesPerChannel = 960 }, packets));
            }

            Assert.All(packets.Frames, packet => Assert.Equal(celt, packet.Data.Span[0] >> 3 >= 16));
        }
    }

    [Fact]
    public void AnEncodingOutOfRangeIsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioEncodingOptions { Bitrate = 5999 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioEncodingOptions { Bitrate = 510_001 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new AudioEncodingOptions { Content = (AudioContent)7 }.Validate());
    }

    [LibOpusFact]
    public async Task Adapters_EncodeAndDecodeA440HzToneThroughTheCodecFactory()
    {
        using LibOpusCodecProviderFactory provider = CreateFactory();
        var factory = new OpusCodecFactory(provider);
        Assert.True(factory.TryCreateEncoder(Stereo48k, WebRtcOpus, new AudioEncodingOptions(), out IAudioEncoder encoder));
        Assert.True(factory.TryCreateDecoder(WebRtcOpus, out IAudioDecoder decoder));
        await using (encoder)
        await using (decoder)
        {
            var packets = new CollectingEncodedSink();
            var decoded = new CollectingPcmSink();
            const int FrameSamples = 960;
            for (int frame = 0; frame < 25; frame++)
            {
                byte[] pcm = Sine(440, FrameSamples, startSample: frame * FrameSamples);
                Assert.Equal(AudioCodecStatus.Success, encoder.Encode(new AudioFrame { Data = pcm, Format = Stereo48k, SamplesPerChannel = FrameSamples }, packets));
            }

            Assert.Equal(25, packets.Frames.Count);
            foreach (EncodedAudioFrame packet in packets.Frames)
            {
                Assert.InRange(packet.Data.Length, 1, 400);
                Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Primary(packet.Data), decoded));
            }

            short[] left = decoded.LeftChannel();
            Assert.Equal(25 * FrameSamples, left.Length);

            // Skip the encoder lookahead and compare tone energy with an unrelated frequency.
            ReadOnlySpan<short> steady = left.AsSpan(4800);
            Assert.True(Goertzel(steady, 440) > 50 * Goertzel(steady, 1300));
            Assert.All(decoded.Frames, frame => Assert.Equal(AudioRecoveryKind.None, frame.RecoveryKind));
        }
    }

    [LibOpusFact]
    public void Decode_ConcealsALostPacketForTheRequestedDuration()
    {
        using LibOpusCodecProviderFactory factory = CreateFactory();
        using IOpusDecoderProvider decoder = CreateDecoder(factory);
        byte[] packet = EncodeOne(factory, WebRtcOpus, 960);
        byte[] pcm = new byte[new OpusCodecOptions().MaxPcmBytes];
        Assert.Equal(AudioCodecStatus.Success, decoder.Decode(packet, DecodeMode.Primary, TimeSpan.FromMilliseconds(20), false, pcm, out _));

        AudioCodecStatus status = decoder.Decode(default, DecodeMode.ConcealLoss, TimeSpan.FromMilliseconds(20), false, pcm, out int written);

        Assert.Equal(AudioCodecStatus.Success, status);
        Assert.Equal(960 * 2 * 2, written);
    }

    [LibOpusFact]
    public void Decode_RecoversALostPacketFromTheNextPacketsInBandFec()
    {
        using LibOpusCodecProviderFactory factory = CreateFactory();
        Assert.True(factory.TryCreateEncoderProvider(Stereo48k, WithFecAndDtx(WebRtcOpus), new OpusCodecOptions(), new AudioEncodingOptions(), out IOpusEncoderProvider encoder));
        using IOpusDecoderProvider decoder = CreateDecoder(factory);
        byte[] packet = new byte[1500];
        var packets = new List<byte[]>();
        using (encoder)
        {
            for (int frame = 0; frame < 10; frame++)
            {
                Assert.Equal(AudioCodecStatus.Success, encoder.Encode(Sine(300, 960, frame * 960), 960, packet, out int length));
                packets.Add(packet[..length]);
            }
        }

        byte[] pcm = new byte[new OpusCodecOptions().MaxPcmBytes];
        for (int frame = 0; frame < 5; frame++)
        {
            Assert.Equal(AudioCodecStatus.Success, decoder.Decode(packets[frame], DecodeMode.Primary, TimeSpan.FromMilliseconds(20), true, pcm, out _));
        }

        // Packet 5 is lost; packet 6 carries a low-bitrate copy of it.
        AudioCodecStatus status = decoder.Decode(packets[6], DecodeMode.RecoverPreviousFromFec, TimeSpan.FromMilliseconds(20), true, pcm, out int written);

        Assert.Equal(AudioCodecStatus.Success, status);
        Assert.Equal(960 * 2 * 2, written);
        Assert.True(Goertzel(LeftChannel(pcm.AsSpan(0, written)), 300) > 0);
    }

    [LibOpusFact]
    public async Task Decoder_AcceptsSixtyMillisecondPacketsWithDefaultOptions()
    {
        using LibOpusCodecProviderFactory provider = CreateFactory();
        byte[] packet = EncodeOne(provider, WebRtcOpus, 2880);
        Assert.True(new OpusCodecFactory(provider).TryCreateDecoder(WebRtcOpus, out IAudioDecoder decoder));
        await using (decoder)
        {
            var decoded = new CollectingPcmSink();

            Assert.Equal(AudioCodecStatus.Success, decoder.Decode(Primary(packet), decoded));

            Assert.Equal(2880, Assert.Single(decoded.Frames).SamplesPerChannel);
        }
    }

    [LibOpusFact]
    public void Decode_RejectsAMalformedPacket()
    {
        using LibOpusCodecProviderFactory factory = CreateFactory();
        using IOpusDecoderProvider decoder = CreateDecoder(factory);
        byte[] pcm = new byte[new OpusCodecOptions().MaxPcmBytes];

        // TOC code 3 (arbitrary frame count) with a frame count of zero is invalid (RFC 6716 3.2.5).
        AudioCodecStatus status = decoder.Decode(new byte[] { 0x03, 0x00 }, DecodeMode.Primary, TimeSpan.FromMilliseconds(20), false, pcm, out int written);

        Assert.Equal(AudioCodecStatus.InvalidInput, status);
        Assert.Equal(0, written);
    }

    [LibOpusFact]
    public void Encode_RejectsFrameSizesOpusDoesNotSupport()
    {
        using LibOpusCodecProviderFactory factory = CreateFactory();
        Assert.True(factory.TryCreateEncoderProvider(Stereo48k, WebRtcOpus, new OpusCodecOptions(), new AudioEncodingOptions(), out IOpusEncoderProvider encoder));
        using (encoder)
        {
            byte[] destination = new byte[1500];

            Assert.Equal(AudioCodecStatus.InvalidInput, encoder.Encode(Sine(440, 1000, 0), 1000, destination, out _));
            Assert.Equal(AudioCodecStatus.Success, encoder.Encode(Sine(440, 480, 0), 480, destination, out _));
        }
    }

    private static LibOpusCodecProviderFactory CreateFactory(LibOpusOptions? options = null)
    {
        Assert.True(
            LibOpusCodecProviderFactory.TryCreate(options ?? new LibOpusOptions { LibraryPath = LibOpusLocator.Path }, out LibOpusCodecProviderFactory? factory, out string? error),
            error);
        return factory!;
    }

    private static IOpusDecoderProvider CreateDecoder(LibOpusCodecProviderFactory factory)
    {
        Assert.True(factory.TryCreateDecoderProvider(WebRtcOpus, new OpusCodecOptions(), out IOpusDecoderProvider decoder));
        return decoder;
    }

    private static byte[] EncodeOne(LibOpusCodecProviderFactory factory, EncodedAudioFormat format, int samples)
    {
        Assert.True(factory.TryCreateEncoderProvider(Stereo48k, format, new OpusCodecOptions(), new AudioEncodingOptions(), out IOpusEncoderProvider encoder));
        using (encoder)
        {
            byte[] packet = new byte[1500];
            Assert.Equal(AudioCodecStatus.Success, encoder.Encode(Sine(440, samples, 0), samples, packet, out int length));
            return packet[..length];
        }
    }

    private static EncodedAudioFormat WithFecAndDtx(EncodedAudioFormat format)
    {
        return new EncodedAudioFormat
        {
            Encoding = format.Encoding,
            SampleRate = format.SampleRate,
            ChannelCount = format.ChannelCount,
            RtpClockRate = format.RtpClockRate,
            Parameters = new Parameters(
                new EncodedAudioFormatParameter { Parameter = EncodedAudioParameter.OpusUseInBandFec, BooleanValue = true },
                new EncodedAudioFormatParameter { Parameter = EncodedAudioParameter.OpusDtx, BooleanValue = true })
        };
    }

    private static AudioDecodeInput Primary(ReadOnlyMemory<byte> payload)
    {
        return new AudioDecodeInput
        {
            Format = WebRtcOpus,
            Duration = TimeSpan.FromMilliseconds(20),
            Mode = DecodeMode.Primary,
            Payload = payload
        };
    }

    private static byte[] Sine(double frequency, int samples, int startSample)
    {
        byte[] pcm = new byte[samples * 4];
        for (int i = 0; i < samples; i++)
        {
            short value = (short)(Math.Sin(2 * Math.PI * frequency * (startSample + i) / 48000) * 12000);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4), value);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan((i * 4) + 2), value);
        }

        return pcm;
    }

    private static short[] LeftChannel(ReadOnlySpan<byte> interleaved)
    {
        short[] left = new short[interleaved.Length / 4];
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = BinaryPrimitives.ReadInt16LittleEndian(interleaved[(i * 4)..]);
        }

        return left;
    }

    private static double Goertzel(ReadOnlySpan<short> samples, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / 48000);
        double previous = 0;
        double beforePrevious = 0;
        foreach (short sample in samples)
        {
            double current = sample + (coefficient * previous) - beforePrevious;
            beforePrevious = previous;
            previous = current;
        }

        return (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
    }

    private sealed class Parameters(params EncodedAudioFormatParameter[] values) : IEncodedAudioFormatParameters
    {
        public bool TryGet(EncodedAudioParameter parameter, out EncodedAudioFormatParameter value)
        {
            foreach (EncodedAudioFormatParameter candidate in values)
            {
                if (candidate.Parameter == parameter)
                {
                    value = candidate;
                    return true;
                }
            }

            value = default;
            return false;
        }
    }

    private sealed class CollectingEncodedSink : IEncodedAudioFrameSink
    {
        public List<EncodedAudioFrame> Frames { get; } = [];

        public bool TryWrite(in EncodedAudioFrame frame)
        {
            Frames.Add(new EncodedAudioFrame { Format = frame.Format, Data = frame.Data.ToArray(), Duration = frame.Duration });
            return true;
        }
    }

    private sealed class CollectingPcmSink : IAudioFrameSink
    {
        public List<AudioFrame> Frames { get; } = [];

        public bool TryWrite(in AudioFrame frame)
        {
            Frames.Add(new AudioFrame
            {
                Data = frame.Data.ToArray(),
                Format = frame.Format,
                SamplesPerChannel = frame.SamplesPerChannel,
                RecoveryKind = frame.RecoveryKind
            });
            return true;
        }

        public short[] LeftChannel() => LibOpusCodecProviderTests.LeftChannel(Frames.SelectMany(frame => frame.Data.ToArray()).ToArray());
    }
}

/// <summary>Runs when this test's output has the HPD-Audio.Codecs.Opus.Native build for the current RID.</summary>
public sealed class BundledLibOpusFactAttribute : FactAttribute
{
    public static readonly string BundledPath = System.IO.Path.Combine(
        AppContext.BaseDirectory,
        "runtimes",
        System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier,
        "native",
        OperatingSystem.IsWindows() ? "opus.dll" : OperatingSystem.IsMacOS() ? "libopus.dylib" : "libopus.so");

    public BundledLibOpusFactAttribute()
    {
        if (!File.Exists(BundledPath))
        {
            Skip = "No bundled libopus for this RID; run HPD-Audio.Codecs.Opus.Native/pack/prepare-libopus.cs.";
        }
    }
}

/// <summary>The default load, with no path, finds the build HPD-Audio.Codecs.Opus.Native bundles.</summary>
public sealed class BundledLibOpusTests
{
    [BundledLibOpusFact]
    public void TryCreate_WithoutAPath_LoadsTheBundledLibopus()
    {
        Assert.True(LibOpusCodecProviderFactory.TryCreate(null, out LibOpusCodecProviderFactory? factory, out string? error), error);
        using (factory)
        {
            Assert.Equal("libopus 1.5.2", factory!.Version);
        }
    }
}
