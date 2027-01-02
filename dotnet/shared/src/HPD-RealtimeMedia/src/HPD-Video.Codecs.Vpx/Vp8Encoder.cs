#nullable enable

using HPD.Buffers;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Video.Codecs.Vpx;

/// <summary>
/// The VP8 encoder over a provider: one spatial and up to three temporal layers, constant bitrate, keyframes on demand.
/// </summary>
/// <remarks>
/// <para>
/// The encoder is given a synthetic clock: each frame advances it by the frame interval of the planned rate, whatever the
/// frame's own timestamps, which pass through to the output only. The planned rate is the configuration's
/// <see cref="VideoEncoderConfiguration.MaxFrameRate"/>, or a lower <see cref="VideoEncoderRates.FrameRate"/>.
/// </para>
/// <para>
/// A frame the sink refuses is lost to the receiver while later frames would depend on it, so the next emitted frame is then a
/// keyframe.
/// </para>
/// </remarks>
public sealed class Vp8Encoder : IVideoEncoder
{
    private const int ClockRate = 90_000;
    private const int MaxSize = 16_383;
    private const long MinBitrate = 30_000;
    private const long MaxBitrate = 100_000_000;

    private static readonly IReadOnlyList<VideoScalabilityMode> Modes =
        [VideoScalabilityMode.L1T1, VideoScalabilityMode.L1T2, VideoScalabilityMode.L1T3];

    private readonly IVp8ProviderFactory providers;
    private readonly IByteBufferPool buffers;
    private readonly ILogger logger;
    private readonly long startBitrate;
    private readonly Lock rates = new();

    private IVp8EncoderProvider? provider;
    private VideoEncoderConfiguration configuration;
    private VideoTemporalPattern pattern = new(VideoScalabilityMode.L1T1);
    private VideoEncoderRates requested;
    private double requestedFrameRate;
    private bool ratesChanged;
    private VideoEncoderRates given;
    private long presentationTime;
    private int keyFrameRequested;
    private bool failing;
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="Vp8Encoder"/> class, not yet configured.</summary>
    /// <param name="providers">The VP8 implementation.</param>
    /// <param name="options">The adapter's settings.</param>
    public Vp8Encoder(IVp8ProviderFactory providers, VpxCodecOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        this.providers = providers;
        buffers = options?.BufferPool ?? new ArrayPoolByteBufferPool();
        startBitrate = options?.StartBitrate ?? new VpxCodecOptions().StartBitrate;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(startBitrate, nameof(options));
        logger = VpxCodecOptions.CreateLogger(options?.LoggerFactory);
        Info = new VideoEncoderInfo
        {
            Encoding = VideoEncoding.Vp8,
            Implementation = providers.Implementation,
            ScalabilityModes = Modes,
            MinWidth = 1,
            MinHeight = 1,
            MaxWidth = MaxSize,
            MaxHeight = MaxSize,
            MinBitrate = MinBitrate,
            MaxBitrate = MaxBitrate,
        };
    }

    /// <inheritdoc />
    public VideoEncoderInfo Info { get; }

    /// <inheritdoc />
    /// <remarks>Each success makes a new provider encoder. A refusal leaves the encoder as it was.</remarks>
    public VideoCodecStatus Configure(in VideoEncoderConfiguration configuration) => Configure(configuration, out _);

    internal VideoCodecStatus Configure(in VideoEncoderConfiguration wanted, out string? reason)
    {
        if (disposed)
        {
            reason = "The encoder was disposed.";
            return VideoCodecStatus.Disposed;
        }

        VideoCodecStatus status = Check(wanted, out reason);
        if (status != VideoCodecStatus.Success)
        {
            VpxLog.ConfigurationRefused(logger, reason!);
            return status;
        }

        VideoEncoderRates startAt;
        lock (rates)
        {
            startAt = Resolve(requested.TotalBitrate > 0 ? requested : new VideoEncoderRates(startBitrate, 0), wanted);
            ratesChanged = false;
        }

        var settings = new Vp8EncoderSettings
        {
            Width = wanted.Width,
            Height = wanted.Height,
            Threads = ChooseThreads(wanted.Width, wanted.Height, Environment.ProcessorCount, wanted.Threads),
            Rates = startAt,
            ScalabilityMode = wanted.ScalabilityMode,
            ContentHint = wanted.ContentHint,
            KeyFrameInterval = wanted.KeyFrameInterval,
        };
        if (!providers.TryCreateEncoderProvider(settings, out IVp8EncoderProvider? created, out reason))
        {
            VpxLog.ConfigurationRefused(logger, reason);
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        provider?.Dispose();
        provider = created;
        configuration = wanted;
        pattern = new VideoTemporalPattern(wanted.ScalabilityMode);
        given = startAt;
        presentationTime = 0;
        failing = false;
        Volatile.Write(ref keyFrameRequested, 1);
        VpxLog.EncoderConfigured(logger, settings.Width, settings.Height, startAt.FrameRate, settings.Threads);
        return VideoCodecStatus.Success;
    }

    /// <inheritdoc />
    public void SetRates(in VideoEncoderRates targets)
    {
        double rate = targets.FrameRate;
        lock (rates)
        {
            // A target of nothing is the lowest the encoder does.
            requested = targets.TotalBitrate >= MinBitrate ? targets : new VideoEncoderRates(MinBitrate, rate);
            if (rate > 0 && double.IsFinite(rate))
            {
                requestedFrameRate = rate;
            }

            ratesChanged = true;
        }
    }

    /// <inheritdoc />
    public void RequestKeyFrame() => Volatile.Write(ref keyFrameRequested, 1);

    /// <inheritdoc />
    /// <remarks>
    /// A frame that is not of the configured size, or whose planes do not hold it, is
    /// <see cref="VideoCodecStatus.InvalidInput"/>: a new size is configured first.
    /// </remarks>
    public VideoCodecStatus Encode(in VideoFrame frame, IEncodedVideoFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (disposed)
        {
            return VideoCodecStatus.Disposed;
        }

        if (provider is null)
        {
            return VideoCodecStatus.NotConfigured;
        }

        var view = new VideoFrameView(frame);
        if (frame.Format.Width != configuration.Width ||
            frame.Format.Height != configuration.Height ||
            !view.TryValidate(out _))
        {
            return VideoCodecStatus.InvalidInput;
        }

        ApplyRates();
        bool force = Interlocked.Exchange(ref keyFrameRequested, 0) != 0;
        uint duration = (uint)Math.Clamp(Math.Round(ClockRate / given.FrameRate), 1, uint.MaxValue);
        VideoCodecStatus status = provider.Encode(view, presentationTime, duration, force, pattern.Next(force), out Vp8EncodedPacket packet);
        presentationTime += duration;

        // A request is met only by a keyframe that comes out.
        if (force && (status != VideoCodecStatus.Success || packet.Data.IsEmpty || !packet.IsKeyFrame))
        {
            RequestKeyFrame();
        }

        if (status != VideoCodecStatus.Success)
        {
            if (!failing)
            {
                failing = true;
                VpxLog.EncodeFailed(logger, status);
            }

            return status;
        }

        failing = false;
        if (packet.Data.IsEmpty)
        {
            sink.FrameDropped(frame.RtpTimestamp ?? 0);
            return VideoCodecStatus.Success;
        }

        VideoTemporalStep step = pattern.Next(packet.IsKeyFrame);
        pattern.Encoded(packet.IsKeyFrame);
        using IByteBufferLease lease = buffers.Rent(packet.Data.Length);
        Memory<byte> data = lease.Memory[..packet.Data.Length];
        packet.Data.CopyTo(data.Span);
        var encoded = new EncodedVideoFrame
        {
            Format = configuration.Format,
            Data = data,
            IsKeyFrame = packet.IsKeyFrame,
            Width = configuration.Width,
            Height = configuration.Height,
            RtpTimestamp = frame.RtpTimestamp,
            CaptureTime = frame.CaptureTime,
            Layers = step.Layers,
            Dependencies = step.Dependencies,
            CodecInfo = new VideoCodecInfo { Vp8 = new Vp8Info { NonReference = packet.IsDroppable } },
        };
        if (!sink.TryWrite(encoded))
        {
            RequestKeyFrame();
            return VideoCodecStatus.SinkBackpressure;
        }

        return VideoCodecStatus.Success;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    internal void Dispose()
    {
        if (!disposed)
        {
            disposed = true;
            provider?.Dispose();
            provider = null;
            VpxLog.CodecClosed(logger, "encoder");
        }
    }

    // libwebrtc's thread table (libvpx_vp8_encoder.cc, NumberOfThreads), capped by the configuration.
    internal static int ChooseThreads(int width, int height, int processors, int cap)
    {
        long area = (long)width * height;
        int threads =
            area >= 1920 * 1080 && processors > 8 ? 8 :
            area > 640 * 480 && processors >= 6 ? 3 :
            area > 640 * 480 && processors >= 3 ? 2 :
            1;
        return cap > 0 ? Math.Min(threads, cap) : threads;
    }

    private static VideoCodecStatus Check(in VideoEncoderConfiguration requested, out string? reason)
    {
        if (requested.Format.Encoding != VideoEncoding.Vp8 || requested.Format.H264 is not null)
        {
            reason = "The format is not VP8.";
            return VideoCodecStatus.UnsupportedFormat;
        }

        if (!Enum.IsDefined(requested.ScalabilityMode))
        {
            reason = "The scalability mode is not known.";
        }
        else if (requested.Width is < 1 or > MaxSize || requested.Height is < 1 or > MaxSize)
        {
            reason = $"A {requested.Width}x{requested.Height} frame is outside 1 to {MaxSize} pixels a side.";
        }
        else if (!(requested.MaxFrameRate > 0 && requested.MaxFrameRate <= ClockRate))
        {
            reason = $"{requested.MaxFrameRate} is not a frame rate.";
        }
        else if (requested.ContentHint is not (VideoContentHint.Motion or VideoContentHint.Detail or VideoContentHint.Text))
        {
            reason = "The content hint is not known.";
        }
        else if (requested.Threads < 0)
        {
            reason = "The thread count is negative.";
        }
        else if (requested.KeyFrameInterval is < 1)
        {
            reason = "The keyframe interval is less than one frame.";
        }
        else if (requested.PeerLimits.Validate(requested, out reason))
        {
            return VideoCodecStatus.Success;
        }

        return VideoCodecStatus.UnsupportedConfiguration;
    }

    private static long ClampBitrate(long value, in VideoEncoderLimits limits) =>
        Math.Clamp(value, MinBitrate, Math.Clamp(limits.MaxBitrate ?? MaxBitrate, MinBitrate, MaxBitrate));

    private static double ClampFrameRate(double requested, double maximum) =>
        requested > 0 ? Math.Clamp(requested, Math.Min(1, maximum), maximum) : maximum;

    // What the encoder is given of the rates asked for: within its limits and the peer's, for the layers of its mode. Under the lock.
    private VideoEncoderRates Resolve(in VideoEncoderRates asked, in VideoEncoderConfiguration configured)
    {
        long total = ClampBitrate(asked.TotalBitrate, configured.PeerLimits);
        double rate = ClampFrameRate(requestedFrameRate, configured.MaxFrameRate);
        VideoEncoderRates divided = VideoEncoderRates.Divide(configured.ScalabilityMode, total, rate);
        return total == asked.TotalBitrate && asked.SpatialLayers == 1 && asked.TemporalLayers == divided.TemporalLayers
            ? asked.WithFrameRate(rate)
            : divided;
    }

    private void ApplyRates()
    {
        VideoEncoderRates target;
        lock (rates)
        {
            if (!ratesChanged)
            {
                return;
            }

            ratesChanged = false;
            target = Resolve(requested, configuration);
        }

        if (target == given)
        {
            return;
        }

        VideoCodecStatus status = provider!.SetRates(target);
        if (status != VideoCodecStatus.Success)
        {
            VpxLog.RatesRefused(logger, target.TotalBitrate, target.FrameRate, status);
            return;
        }

        given = target;
    }
}
