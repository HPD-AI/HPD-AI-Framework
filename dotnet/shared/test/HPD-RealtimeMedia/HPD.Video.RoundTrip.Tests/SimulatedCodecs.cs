#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Codecs;
using HPD.Video.Codecs.OpenH264;
using HPD.Video.Codecs.Vpx;
using HPD.Video.Primitives;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>A frame the sending side's encoder made.</summary>
internal readonly record struct EncodedSize(TimeSpan At, int Bytes, bool IsKeyFrame, int Width);

/// <summary>The native codec of one simulated call, with the pictures it decodes into and the sizes of the frames it encodes.</summary>
internal sealed class SimulatedCodecs : IVideoCodecFactory, IDisposable
{
    private readonly RecyclingVideoFramePool pool = new();
    private readonly IDisposable library;
    private readonly IVideoCodecFactory native;

    public SimulatedCodecs(bool h264)
    {
        if (h264)
        {
            Assert.True(
                OpenH264CodecFactory.TryCreate(new OpenH264Options { LibraryPath = Natives.OpenH264, FramePool = pool }, out OpenH264CodecFactory? factory, out string? failure),
                failure);
            (native, library) = (factory, factory);
        }
        else
        {
            Assert.True(LibVpxProviderFactory.TryCreate(new LibVpxOptions { LibraryPath = Natives.Vpx }, out LibVpxProviderFactory? providers, out string? error), error);
            (native, library) = (new VpxCodecFactory(providers, new VpxCodecOptions { FramePool = pool }), providers);
        }
    }

    /// <summary>Gets or sets the simulation's time, which stamps <see cref="Encoded"/>.</summary>
    public Func<TimeSpan> Now { get; set; } = static () => TimeSpan.Zero;

    public List<EncodedSize> Encoded { get; } = [];

    /// <summary>
    /// Gets or sets a size the next VP8 delta frame is filled up to with zero bytes after its last partition, which the decoder never reads: the
    /// real frame, as large as the one a scenario is about. Zero once it was used.
    /// </summary>
    public int FillNextDeltaTo { get; set; }

    public IReadOnlyList<VideoCodecCapability> Capabilities => native.Capabilities;

    public bool TryCreateEncoder(in EncodedVideoFormat format, in VideoEncoderConfiguration configuration, [NotNullWhen(true)] out IVideoEncoder? encoder, [NotNullWhen(false)] out string? reason)
    {
        if (!native.TryCreateEncoder(format, configuration, out IVideoEncoder? made, out reason))
        {
            encoder = null;
            return false;
        }

        encoder = new Measured(this, made);
        return true;
    }

    public bool TryCreateDecoder(in EncodedVideoFormat format, [NotNullWhen(true)] out IVideoDecoder? decoder, [NotNullWhen(false)] out string? reason) =>
        native.TryCreateDecoder(format, out decoder, out reason);

    public void Dispose()
    {
        library.Dispose();
        pool.Dispose();
    }

    private sealed class Measured(SimulatedCodecs owner, IVideoEncoder inner) : IVideoEncoder, IEncodedVideoFrameSink
    {
        private IEncodedVideoFrameSink? target;

        public VideoEncoderInfo Info => inner.Info;

        public VideoCodecStatus Configure(in VideoEncoderConfiguration configuration) => inner.Configure(configuration);

        public void SetRates(in VideoEncoderRates rates) => inner.SetRates(rates);

        public void RequestKeyFrame() => inner.RequestKeyFrame();

        public VideoCodecStatus Encode(in VideoFrame frame, IEncodedVideoFrameSink sink)
        {
            target = sink;
            return inner.Encode(frame, this);
        }

        public bool TryWrite(in EncodedVideoFrame frame)
        {
            if (frame.IsKeyFrame || owner.FillNextDeltaTo <= frame.Data.Length)
            {
                owner.Encoded.Add(new EncodedSize(owner.Now(), frame.Data.Length, frame.IsKeyFrame, frame.Width));
                return target!.TryWrite(frame);
            }

            byte[] filled = new byte[owner.FillNextDeltaTo];
            frame.Data.Span.CopyTo(filled);
            owner.FillNextDeltaTo = 0;
            owner.Encoded.Add(new EncodedSize(owner.Now(), filled.Length, frame.IsKeyFrame, frame.Width));
            return target!.TryWrite(new EncodedVideoFrame
            {
                Format = frame.Format,
                Data = filled,
                IsKeyFrame = false,
                Width = frame.Width,
                Height = frame.Height,
                RtpTimestamp = frame.RtpTimestamp,
                CaptureTime = frame.CaptureTime,
                Layers = frame.Layers,
                CodecInfo = frame.CodecInfo,
            });
        }

        public void FrameDropped(uint rtpTimestamp) => target!.FrameDropped(rtpTimestamp);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
