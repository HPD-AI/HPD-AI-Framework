#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Codecs;
using HPD.Video.Codecs.OpenH264;
using HPD.Video.Codecs.Vpx;
using HPD.Video.Primitives;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>The real codecs, loaded from the libraries under test, one factory for both encodings.</summary>
internal sealed class RealCodecs : IVideoCodecFactory, IDisposable
{
    private readonly LibVpxProviderFactory? vpxLibrary;
    private readonly VpxCodecFactory? vpx;
    private readonly OpenH264CodecFactory? h264;
    private readonly RecyclingVideoFramePool pool = new(maxRetainedPerFormat: 8);

    /// <param name="needVp8">Whether VP8 is used. Its library must then load.</param>
    /// <param name="needH264">Whether H.264 is used. Its library must then load.</param>
    public RealCodecs(bool needVp8, bool needH264)
    {
        if (needVp8)
        {
            Assert.True(
                LibVpxProviderFactory.TryCreate(new LibVpxOptions { LibraryPath = Natives.Vpx }, out vpxLibrary, out string? error),
                error);
            vpx = new VpxCodecFactory(vpxLibrary, new VpxCodecOptions { FramePool = pool });
        }

        if (needH264)
        {
            Assert.True(
                OpenH264CodecFactory.TryCreate(
                    new OpenH264Options { LibraryPath = Natives.OpenH264, FramePool = pool }, out h264, out string? failure),
                failure);
        }
    }

    public IReadOnlyList<VideoCodecCapability> Capabilities { get; } = [];

    public bool TryCreateEncoder(in EncodedVideoFormat format, in VideoEncoderConfiguration configuration, [NotNullWhen(true)] out IVideoEncoder? encoder, [NotNullWhen(false)] out string? reason) =>
        For(format).TryCreateEncoder(format, configuration, out encoder, out reason);

    public bool TryCreateDecoder(in EncodedVideoFormat format, [NotNullWhen(true)] out IVideoDecoder? decoder, [NotNullWhen(false)] out string? reason) =>
        For(format).TryCreateDecoder(format, out decoder, out reason);

    public void Dispose()
    {
        h264?.Dispose();
        vpxLibrary?.Dispose();
        pool.Dispose();
    }

    private IVideoCodecFactory For(in EncodedVideoFormat format) =>
        format.Encoding == VideoEncoding.Vp8
            ? vpx ?? throw new InvalidOperationException("The test did not ask for VP8.")
            : h264 ?? throw new InvalidOperationException("The test did not ask for H.264.");
}

/// <summary>What the encoder was given and what it made of it.</summary>
internal sealed record EncodedRecord(
    uint Rtp,
    VideoEncoding Encoding,
    bool KeyFrame,
    int Width,
    int Height,
    byte[] Data,
    byte[] InputLuma,
    int InputWidth,
    int InputHeight);

/// <summary>What the decoder was given and said.</summary>
internal sealed record DecodedRecord(uint Rtp, VideoEncoding Encoding, bool KeyFrame, byte[] Data, VideoCodecStatus Status);

/// <summary>The real codecs, with every frame they took and made remembered. For tests of behaviour; it allocates.</summary>
internal sealed class RecordingCodecs(RealCodecs real) : IVideoCodecFactory
{
    public List<EncodedRecord> Encoded { get; } = [];

    public List<DecodedRecord> Decodes { get; } = [];

    public Dictionary<uint, EncodedRecord> ByRtp { get; } = [];

    public int EncodersCreated { get; private set; }

    public int EncodersDisposed { get; private set; }

    public int DecodersCreated { get; private set; }

    public int DecodersDisposed { get; private set; }

    public IReadOnlyList<VideoCodecCapability> Capabilities => real.Capabilities;

    public bool TryCreateEncoder(in EncodedVideoFormat format, in VideoEncoderConfiguration configuration, [NotNullWhen(true)] out IVideoEncoder? encoder, [NotNullWhen(false)] out string? reason)
    {
        if (!real.TryCreateEncoder(format, configuration, out encoder, out reason))
        {
            return false;
        }

        EncodersCreated++;
        encoder = new Encoder(this, encoder);
        return true;
    }

    public bool TryCreateDecoder(in EncodedVideoFormat format, [NotNullWhen(true)] out IVideoDecoder? decoder, [NotNullWhen(false)] out string? reason)
    {
        if (!real.TryCreateDecoder(format, out decoder, out reason))
        {
            return false;
        }

        DecodersCreated++;
        decoder = new Decoder(this, decoder);
        return true;
    }

    private sealed class Encoder(RecordingCodecs owner, IVideoEncoder inner) : IVideoEncoder, IEncodedVideoFrameSink
    {
        private IEncodedVideoFrameSink? target;
        private byte[] luma = [];
        private int width;
        private int height;

        public VideoEncoderInfo Info => inner.Info;

        public VideoCodecStatus Configure(in VideoEncoderConfiguration configuration) => inner.Configure(configuration);

        public void SetRates(in VideoEncoderRates rates) => inner.SetRates(rates);

        public void RequestKeyFrame() => inner.RequestKeyFrame();

        public VideoCodecStatus Encode(in VideoFrame frame, IEncodedVideoFrameSink sink)
        {
            target = sink;
            width = frame.Format.Width;
            height = frame.Format.Height;
            luma = new byte[width * height];
            for (int row = 0; row < height; row++)
            {
                frame.Y.Data.Span.Slice(row * frame.Y.Stride, width).CopyTo(luma.AsSpan(row * width));
            }

            return inner.Encode(frame, this);
        }

        public ValueTask DisposeAsync()
        {
            owner.EncodersDisposed++;
            return inner.DisposeAsync();
        }

        public bool TryWrite(in EncodedVideoFrame frame)
        {
            var record = new EncodedRecord(
                frame.RtpTimestamp!.Value, frame.Format.Encoding, frame.IsKeyFrame, frame.Width, frame.Height,
                frame.Data.ToArray(), luma, width, height);
            owner.Encoded.Add(record);
            owner.ByRtp[record.Rtp] = record;
            return target!.TryWrite(frame);
        }

        public void FrameDropped(uint rtpTimestamp) => target!.FrameDropped(rtpTimestamp);
    }

    private sealed class Decoder(RecordingCodecs owner, IVideoDecoder inner) : IVideoDecoder
    {
        public VideoDecoderInfo Info => inner.Info;

        public VideoCodecStatus Decode(in EncodedVideoFrame frame, IOwnedVideoFrameSink sink)
        {
            byte[] data = frame.Data.ToArray();
            VideoCodecStatus status = inner.Decode(frame, sink);
            owner.Decodes.Add(new DecodedRecord(frame.RtpTimestamp!.Value, frame.Format.Encoding, frame.IsKeyFrame, data, status));
            return status;
        }

        public VideoCodecStatus Decode(in EncodedVideoFrame frame, IVideoFrameSink sink) => inner.Decode(frame, sink);

        public ValueTask DisposeAsync()
        {
            owner.DecodersDisposed++;
            return inner.DisposeAsync();
        }
    }
}
