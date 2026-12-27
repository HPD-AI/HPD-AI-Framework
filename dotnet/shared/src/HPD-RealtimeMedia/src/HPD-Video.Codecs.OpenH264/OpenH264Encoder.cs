#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Video.Codecs.OpenH264;

/// <summary>
/// An H.264 encoder over OpenH264. It produces Constrained Baseline, one Annex B access unit a frame with the parameter
/// sets before each IDR, from I420 frames of even size.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Configure"/>, <see cref="Encode"/> and disposal belong to the thread that encodes;
/// <see cref="SetRates"/> and <see cref="RequestKeyFrame"/> may be called from any thread.
/// </para>
/// <para>
/// In packetization mode 0 every NAL unit travels in an RTP packet of its own, so the slices are kept within
/// <see cref="VideoEncoderConfiguration.MaxEncodedUnitSize"/> (1188 bytes when null), which must be more than 400.
/// </para>
/// <para>
/// Until <see cref="SetRates"/> is called the target is a tenth of a bit per pixel per frame. When level asymmetry is not
/// allowed, a configuration beyond the negotiated level is refused, and the rates are kept within it.
/// </para>
/// <para>
/// A frame the sink refuses is lost to the receiver, so the next one is made a keyframe.
/// </para>
/// </remarks>
public sealed class OpenH264Encoder : IVideoEncoder
{
    private const int MinDimension = 16;
    private const int MaxDimension = 4096;
    private const int MaxMacroblocks = 36_864; // Level 5.2, ITU-T H.264 Table A-1.
    private const int MinSliceSize = 401; // OpenH264 needs more than a macroblock's largest size, 400 bytes.
    private const int DefaultSliceSize = 1188; // A 1,200-byte RTP packet less its 12-byte header.
    private const long MinBitrate = 30_000;
    private const long MaxBitrate = 240_000_000;

    private static readonly IReadOnlyList<VideoScalabilityMode> Modes = Array.AsReadOnly([VideoScalabilityMode.L1T1]);

    private readonly IOpenH264ProviderFactory providers;
    private readonly ILogger logger;
    private readonly Lock rateLock = new();

    private long requestedBitrate;
    private double requestedFrameRate;
    private bool hasRates;
    private bool ratesChanged;
    private int keyFrameRequested;

    private IOpenH264EncoderProvider? provider;
    private VideoEncoderConfiguration current;
    private long bitrateCeiling = MaxBitrate;
    private double frameRate;
    private long timestamp;
    private bool keyFramePending;
    private bool failing;
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="OpenH264Encoder"/> class, not yet configured.</summary>
    /// <param name="providers">Opens the native encoder.</param>
    /// <param name="logger">Where lifecycle and errors are logged.</param>
    public OpenH264Encoder(IOpenH264ProviderFactory providers, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        this.providers = providers;
        this.logger = logger ?? NullLogger.Instance;
        Info = new VideoEncoderInfo
        {
            Encoding = VideoEncoding.H264,
            Implementation = providers.Implementation,
            ScalabilityModes = Modes,
            MinWidth = MinDimension,
            MinHeight = MinDimension,
            MaxWidth = MaxDimension,
            MaxHeight = MaxDimension,
            MinBitrate = MinBitrate,
            MaxBitrate = MaxBitrate,
        };
    }

    /// <inheritdoc />
    public VideoEncoderInfo Info { get; }

    /// <inheritdoc />
    public VideoCodecStatus Configure(in VideoEncoderConfiguration configuration) => TryConfigure(configuration, out _);

    /// <inheritdoc />
    public void SetRates(in VideoEncoderRates rates)
    {
        long total = rates.TotalBitrate;
        lock (rateLock)
        {
            requestedBitrate = total;
            requestedFrameRate = rates.FrameRate;
            hasRates = true;
            ratesChanged = true;
        }
    }

    /// <inheritdoc />
    public void RequestKeyFrame() => Interlocked.Exchange(ref keyFrameRequested, 1);

    /// <inheritdoc />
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

        if (frame.Format.PixelFormat != VideoPixelFormat.I420)
        {
            return VideoCodecStatus.UnsupportedFormat;
        }

        if (frame.Format.Width != current.Width || frame.Format.Height != current.Height || !frame.TryValidate(out _))
        {
            return VideoCodecStatus.InvalidInput;
        }

        ApplyRates();
        if (Interlocked.Exchange(ref keyFrameRequested, 0) != 0 && !keyFramePending)
        {
            keyFramePending = true;
            OpenH264Log.KeyFrameForced(logger);
        }

        if (keyFramePending)
        {
            VideoCodecStatus forced = provider.ForceKeyFrame();
            if (forced != VideoCodecStatus.Success)
            {
                return Failed("force a keyframe", forced);
            }
        }

        // The library's rate control wants a time in milliseconds that does not go back.
        long next = frame.CaptureTime is TimeSpan captured
            ? captured.Ticks / TimeSpan.TicksPerMillisecond
            : timestamp + (long)Math.Round(1000 / frameRate);
        timestamp = Math.Max(next, timestamp + 1);

        VideoCodecStatus status = provider.Encode(frame, timestamp, out ReadOnlyMemory<byte> data);
        if (status != VideoCodecStatus.Success)
        {
            return Failed("encode", status);
        }

        failing = false;
        uint rtpTimestamp = frame.RtpTimestamp.GetValueOrDefault();
        if (data.IsEmpty)
        {
            sink.FrameDropped(rtpTimestamp);
            return VideoCodecStatus.Success;
        }

        H264Info info = Describe(data.Span);
        var encoded = new EncodedVideoFrame
        {
            Format = current.Format,
            Data = data,
            IsKeyFrame = info.HasIdr,
            Width = current.Width,
            Height = current.Height,
            RtpTimestamp = frame.RtpTimestamp,
            CaptureTime = frame.CaptureTime,
            CodecInfo = new VideoCodecInfo { H264 = info },
        };
        if (info.HasIdr)
        {
            keyFramePending = false;
        }

        if (!sink.TryWrite(encoded))
        {
            keyFramePending = true;
            return VideoCodecStatus.SinkBackpressure;
        }

        return VideoCodecStatus.Success;
    }

    /// <summary>Releases the native encoder.</summary>
    public ValueTask DisposeAsync()
    {
        if (!disposed)
        {
            disposed = true;
            if (provider is not null)
            {
                provider.Dispose();
                provider = null;
                OpenH264Log.CodecClosed(logger, "encoder");
            }
        }

        return ValueTask.CompletedTask;
    }

    // A refused configuration leaves the encoder as it was.
    internal VideoCodecStatus TryConfigure(in VideoEncoderConfiguration configuration, out string? reason)
    {
        if (disposed)
        {
            reason = "The encoder is disposed.";
            return VideoCodecStatus.Disposed;
        }

        VideoCodecStatus status = Check(configuration, out H264Level? level, out long ceiling, out reason);
        if (status != VideoCodecStatus.Success)
        {
            OpenH264Log.EncoderRefused(logger, reason!);
            return status;
        }

        double rate;
        long bitrate;
        lock (rateLock)
        {
            rate = ClampFrameRate(hasRates ? requestedFrameRate : configuration.MaxFrameRate, configuration.MaxFrameRate);
            bitrate = ClampBitrate(
                hasRates ? requestedBitrate : (long)(configuration.Width * (double)configuration.Height * rate / 10),
                ceiling);
            ratesChanged = false;
        }

        H264Parameters parameters = configuration.Format.H264!.Value;
        var settings = new OpenH264EncoderSettings
        {
            Width = configuration.Width,
            Height = configuration.Height,
            FrameRate = rate,
            Bitrate = (int)bitrate,
            Mode = parameters.Mode,
            MaxSliceSize = configuration.MaxEncodedUnitSize ?? DefaultSliceSize,
            Level = level,
            ScreenContent = configuration.ContentHint == VideoContentHint.Text,
            Threads = Math.Max(configuration.Threads, 1),
            KeyFrameInterval = configuration.KeyFrameInterval ?? 0,
        };
        if (!providers.TryCreateEncoderProvider(settings, out IOpenH264EncoderProvider? created, out reason))
        {
            OpenH264Log.EncoderRefused(logger, reason);
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        provider?.Dispose();
        provider = created;
        current = configuration;
        bitrateCeiling = ceiling;
        frameRate = rate;
        keyFramePending = false; // A new encoder's first picture is an IDR.
        failing = false;
        OpenH264Log.EncoderConfigured(logger, settings.Width, settings.Height, rate, parameters.Mode);
        return VideoCodecStatus.Success;
    }

    private VideoCodecStatus Check(in VideoEncoderConfiguration configuration, out H264Level? level, out long ceiling, out string? reason)
    {
        level = null;
        ceiling = MaxBitrate;
        if (configuration.Format.Encoding != VideoEncoding.H264 || configuration.Format.H264 is not H264Parameters parameters)
        {
            reason = "The format is not H.264 with its parameters.";
            return VideoCodecStatus.UnsupportedFormat;
        }

        if (parameters.Profile is not (H264Profile.ConstrainedBaseline or H264Profile.Baseline or H264Profile.Main))
        {
            reason = $"OpenH264 encodes Constrained Baseline, which does not serve the {parameters.Profile} profile.";
            return VideoCodecStatus.UnsupportedFormat;
        }

        if (parameters.Mode is not (H264PacketizationMode.SingleNal or H264PacketizationMode.NonInterleaved))
        {
            reason = $"Packetization mode {(int)parameters.Mode} is not supported.";
            return VideoCodecStatus.UnsupportedFormat;
        }

        if (configuration.ScalabilityMode != VideoScalabilityMode.L1T1)
        {
            reason = $"Scalability mode {configuration.ScalabilityMode} is not supported; only L1T1 is.";
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        int width = configuration.Width;
        int height = configuration.Height;
        if ((width & 1) != 0 || (height & 1) != 0)
        {
            reason = $"H.264 4:2:0 has even dimensions, not {width}x{height}.";
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        if (width is < MinDimension or > MaxDimension || height is < MinDimension or > MaxDimension ||
            (width + 15) / 16 * ((height + 15) / 16) > MaxMacroblocks)
        {
            reason = $"The size {width}x{height} is outside what the encoder does.";
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        if (configuration.KeyFrameInterval is <= 0 || configuration.Threads is < 0 or > ushort.MaxValue)
        {
            reason = "The keyframe interval or thread count is out of range.";
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        if (parameters.Mode == H264PacketizationMode.SingleNal && configuration.MaxEncodedUnitSize is < MinSliceSize)
        {
            reason = $"Mode 0 needs a payload limit of at least {MinSliceSize} bytes, not {configuration.MaxEncodedUnitSize}.";
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        if (!configuration.PeerLimits.Validate(configuration, out reason))
        {
            return VideoCodecStatus.UnsupportedConfiguration;
        }

        if (configuration.PeerLimits.MaxBitrate is long peerBitrate)
        {
            ceiling = Math.Min(ceiling, peerBitrate);
        }

        if (!parameters.LevelAsymmetryAllowed)
        {
            // The library raises the level it was given when the stream needs more, so the level is enforced here.
            VideoEncoderLimits limits = VideoEncoderLimits.FromH264(parameters.Profile, parameters.Level);
            if (!limits.Validate(configuration, out string? broken))
            {
                reason = $"Beyond the negotiated level {parameters.Level}: {broken}";
                return VideoCodecStatus.UnsupportedConfiguration;
            }

            level = parameters.Level;
            ceiling = Math.Min(ceiling, limits.MaxBitrate!.Value);
        }

        return VideoCodecStatus.Success;
    }

    private static long ClampBitrate(long bitrate, long ceiling) => Math.Clamp(bitrate, Math.Min(MinBitrate, ceiling), ceiling);

    private static double ClampFrameRate(double rate, double maximum) => rate > 0 ? Math.Min(Math.Max(rate, 1), maximum) : maximum;

    private void ApplyRates()
    {
        long bitrate;
        double rate;
        lock (rateLock)
        {
            if (!ratesChanged)
            {
                return;
            }

            ratesChanged = false;
            bitrate = ClampBitrate(requestedBitrate, bitrateCeiling);
            rate = ClampFrameRate(requestedFrameRate, current.MaxFrameRate);
        }

        frameRate = rate;
        VideoCodecStatus status = provider!.SetRates((int)bitrate, rate);
        if (status != VideoCodecStatus.Success)
        {
            OpenH264Log.EncoderFailed(logger, "set rates", status);
        }
    }

    private VideoCodecStatus Failed(string operation, VideoCodecStatus status)
    {
        if (!failing)
        {
            failing = true;
            OpenH264Log.EncoderFailed(logger, operation, status);
        }

        return status;
    }

    private static H264Info Describe(ReadOnlySpan<byte> accessUnit)
    {
        int count = 0;
        bool idr = false;
        bool sps = false;
        bool pps = false;
        foreach (ReadOnlySpan<byte> nal in H264Nal.EnumerateAnnexB(accessUnit))
        {
            count++;
            H264NalUnitType type = H264NalHeader.Parse(nal[0]).Type;
            idr |= type == H264NalUnitType.Idr;
            sps |= type == H264NalUnitType.Sps;
            pps |= type == H264NalUnitType.Pps;
        }

        return new H264Info { NalCount = count, HasIdr = idr, HasSps = sps, HasPps = pps };
    }
}
