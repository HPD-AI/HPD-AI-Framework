#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Primitives;

namespace HPD.Video.Codecs.Tests;

public sealed class VideoCodecSetTests
{
    private static readonly EncodedVideoFormat Vp8 = new() { Encoding = VideoEncoding.Vp8 };
    private static readonly EncodedVideoFormat H264 = new() { Encoding = VideoEncoding.H264 };

    private static VideoEncoderConfiguration Configuration(EncodedVideoFormat format) =>
        new() { Format = format, Width = 640, Height = 360, MaxFrameRate = 30 };

    [Fact]
    public void TheFirstFactoryThatServesAFormatProvidesIt()
    {
        var first = new Factory("first", VideoEncoding.Vp8);
        var second = new Factory("second", VideoEncoding.Vp8, VideoEncoding.H264);
        var set = new VideoCodecSet(first, second);

        Assert.True(set.TryCreateDecoder(Vp8, out IVideoDecoder? vp8, out string? reason));
        Assert.Null(reason);
        Assert.Equal("first", vp8.Info.Implementation);
        Assert.True(set.TryCreateDecoder(H264, out IVideoDecoder? h264, out _));
        Assert.Equal("second", h264.Info.Implementation);
        Assert.True(set.TryCreateEncoder(H264, Configuration(H264), out IVideoEncoder? encoder, out _));
        Assert.Equal("second", encoder.Info.Implementation);
    }

    [Fact]
    public void NoFactory_GivesEveryReasonOnce()
    {
        var set = new VideoCodecSet(new Factory("a", VideoEncoding.Vp8), new Factory("b", VideoEncoding.Vp8), new Factory("b", VideoEncoding.Vp8));

        Assert.False(set.TryCreateDecoder(H264, out IVideoDecoder? decoder, out string? reason));
        Assert.Null(decoder);
        Assert.Equal("a refuses. b refuses.", reason);
        Assert.False(set.TryCreateEncoder(H264, Configuration(H264), out IVideoEncoder? encoder, out reason));
        Assert.Null(encoder);
        Assert.Equal("a refuses. b refuses.", reason);
    }

    [Fact]
    public void AnEmptySet_SaysSo()
    {
        var set = new VideoCodecSet();

        Assert.False(set.TryCreateDecoder(Vp8, out _, out string? reason));
        Assert.Contains("no factory", reason, StringComparison.Ordinal);
        Assert.Empty(set.Capabilities);
    }

    [Fact]
    public void Capabilities_AreMergedByEncodingAndProfile()
    {
        var encoder = new Factory("e")
        {
            Capabilities = [new() { Encoding = VideoEncoding.H264, H264Profile = H264Profile.Main, CanEncode = true }],
        };
        var decoder = new Factory("d")
        {
            Capabilities =
            [
                new() { Encoding = VideoEncoding.H264, H264Profile = H264Profile.Main, CanDecode = true },
                new() { Encoding = VideoEncoding.H264, H264Profile = H264Profile.High, CanDecode = true },
            ],
        };

        IReadOnlyList<VideoCodecCapability> capabilities = new VideoCodecSet(encoder, decoder).Capabilities;

        Assert.Equal(
            [
                new VideoCodecCapability { Encoding = VideoEncoding.H264, H264Profile = H264Profile.Main, CanEncode = true, CanDecode = true },
                new VideoCodecCapability { Encoding = VideoEncoding.H264, H264Profile = H264Profile.High, CanDecode = true },
            ],
            capabilities);
    }

    private sealed class Factory(string name, params VideoEncoding[] encodings) : IVideoCodecFactory
    {
        public IReadOnlyList<VideoCodecCapability> Capabilities { get; init; } = [];

        public bool TryCreateEncoder(
            in EncodedVideoFormat format,
            in VideoEncoderConfiguration configuration,
            [NotNullWhen(true)] out IVideoEncoder? encoder,
            [NotNullWhen(false)] out string? reason)
        {
            bool serves = encodings.Contains(format.Encoding);
            encoder = serves ? new Encoder(name, format.Encoding) : null;
            reason = serves ? null : $"{name} refuses.";
            return serves;
        }

        public bool TryCreateDecoder(
            in EncodedVideoFormat format,
            [NotNullWhen(true)] out IVideoDecoder? decoder,
            [NotNullWhen(false)] out string? reason)
        {
            bool serves = encodings.Contains(format.Encoding);
            decoder = serves ? new Decoder(name, format.Encoding) : null;
            reason = serves ? null : $"{name} refuses.";
            return serves;
        }
    }

    private sealed class Encoder(string name, VideoEncoding encoding) : IVideoEncoder
    {
        public VideoEncoderInfo Info { get; } = new()
        {
            Encoding = encoding,
            Implementation = name,
            ScalabilityModes = [VideoScalabilityMode.L1T1],
            MinWidth = 1,
            MinHeight = 1,
            MaxWidth = 1,
            MaxHeight = 1,
            MinBitrate = 1,
            MaxBitrate = 1,
        };

        public VideoCodecStatus Configure(in VideoEncoderConfiguration configuration) => VideoCodecStatus.Success;

        public void SetRates(in VideoEncoderRates rates)
        {
        }

        public void RequestKeyFrame()
        {
        }

        public VideoCodecStatus Encode(in VideoFrame frame, IEncodedVideoFrameSink sink) => VideoCodecStatus.Success;

        public ValueTask DisposeAsync() => default;
    }

    private sealed class Decoder(string name, VideoEncoding encoding) : IVideoDecoder
    {
        public VideoDecoderInfo Info { get; } = new() { Encoding = encoding, Implementation = name };

        public VideoCodecStatus Decode(in EncodedVideoFrame frame, IOwnedVideoFrameSink sink) => VideoCodecStatus.Success;

        public VideoCodecStatus Decode(in EncodedVideoFrame frame, IVideoFrameSink sink) => VideoCodecStatus.Success;

        public ValueTask DisposeAsync() => default;
    }
}
