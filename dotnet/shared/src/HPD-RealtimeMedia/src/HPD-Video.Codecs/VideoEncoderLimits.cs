#nullable enable

using System.Diagnostics.CodeAnalysis;

namespace HPD.Video.Codecs;

/// <summary>
/// The limits a receiving peer declared for the video it is sent. A null member limits nothing, and so does the default value.
/// </summary>
/// <remarks>
/// For VP8 the frame size limit bounds the picture's area, at 256 pixels a macroblock (RFC 7741 section 6.1, RFC 8851
/// section 8.1). For H.264 it bounds the macroblocks the coded picture takes (ITU-T H.264 Annex A). The other limits count
/// macroblocks of 16 by 16 pixels, rounding each dimension up.
/// </remarks>
public readonly record struct VideoEncoderLimits
{
    /// <summary>Gets the most macroblocks of a frame (<c>max-fs</c>, MaxFS).</summary>
    public int? MaxFrameSize { get; init; }

    /// <summary>Gets the most macroblocks of a frame's width, and of its height.</summary>
    public int? MaxDimension { get; init; }

    /// <summary>Gets the highest frame rate in frames per second (<c>max-fr</c>).</summary>
    public double? MaxFrameRate { get; init; }

    /// <summary>Gets the most macroblocks per second (<c>max-mbps</c>, MaxMBPS).</summary>
    public long? MaxMacroblocksPerSecond { get; init; }

    /// <summary>
    /// Gets the highest bitrate in bit/s (<c>max-br</c>, MaxBR). A configuration has no bitrate, so
    /// <see cref="Validate"/> does not check it: it bounds the rates the encoder is given.
    /// </summary>
    public long? MaxBitrate { get; init; }

    /// <summary>Derives the limits of a VP8 receiver from its <c>max-fs</c> and <c>max-fr</c> fmtp parameters.</summary>
    /// <param name="maxFs">The <c>max-fs</c> value in macroblocks, or null when not declared.</param>
    /// <param name="maxFr">The <c>max-fr</c> value in frames per second, or null when not declared.</param>
    public static VideoEncoderLimits FromVp8(int? maxFs = null, int? maxFr = null)
    {
        RequirePositive(maxFs, nameof(maxFs));
        RequirePositive(maxFr, nameof(maxFr));
        return new VideoEncoderLimits
        {
            MaxFrameSize = maxFs,
            MaxDimension = maxFs is int size ? MaxDimensionFor(size) : null,
            MaxFrameRate = maxFr,
        };
    }

    /// <summary>
    /// Derives the limits of an H.264 receiver from its negotiated level (ITU-T H.264 Table A-1), with the <c>max-fs</c>,
    /// <c>max-mbps</c> and <c>max-br</c> fmtp parameters in place of the level's values where they are declared
    /// (RFC 6184 section 8.1).
    /// </summary>
    /// <param name="profile">The negotiated profile, which sets the unit of the bitrate (<c>cpbBrVclFactor</c>, Table A-2).</param>
    /// <param name="level">The negotiated level.</param>
    /// <param name="maxFs">The <c>max-fs</c> value in macroblocks.</param>
    /// <param name="maxMbps">The <c>max-mbps</c> value in macroblocks per second.</param>
    /// <param name="maxBr">The <c>max-br</c> value, in units of <c>cpbBrVclFactor</c> bit/s.</param>
    public static VideoEncoderLimits FromH264(
        H264Profile profile,
        H264Level level,
        int? maxFs = null,
        long? maxMbps = null,
        long? maxBr = null)
    {
        RequirePositive(maxFs, nameof(maxFs));
        RequirePositive(maxMbps, nameof(maxMbps));
        RequirePositive(maxBr, nameof(maxBr));
        (long levelMbps, int levelFs, long levelBr) = H264Levels.LimitsOf(level);
        long factor = profile switch
        {
            H264Profile.High or H264Profile.ConstrainedHigh => 1_250,
            H264Profile.PredictiveHigh444 => 4_000,
            _ => 1_000,
        };
        int frameSize = maxFs ?? levelFs;
        long bitrate = maxBr ?? levelBr;
        return new VideoEncoderLimits
        {
            MaxFrameSize = frameSize,
            MaxDimension = MaxDimensionFor(frameSize),
            MaxMacroblocksPerSecond = maxMbps ?? levelMbps,
            MaxBitrate = bitrate > long.MaxValue / factor ? long.MaxValue : bitrate * factor,
        };
    }

    /// <summary>Checks a configuration's size and frame rate against the limits.</summary>
    /// <param name="configuration">The configuration; its encoding selects how the frame size is counted.</param>
    /// <param name="reason">The limit broken, when the configuration is refused.</param>
    /// <returns>True when the configuration is within the limits.</returns>
    public bool Validate(in VideoEncoderConfiguration configuration, [NotNullWhen(false)] out string? reason)
    {
        int width = configuration.Width;
        int height = configuration.Height;
        double frameRate = configuration.MaxFrameRate;
        if (width <= 0 || height <= 0 || !(frameRate > 0) || double.IsPositiveInfinity(frameRate))
        {
            reason = $"The size {width}x{height} at {frameRate} frames per second is not a size and a rate.";
            return false;
        }

        long widthMacroblocks = (width + 15L) / 16;
        long heightMacroblocks = (height + 15L) / 16;
        long macroblocks = widthMacroblocks * heightMacroblocks;
        if (MaxFrameSize is int frameSize)
        {
            bool over = configuration.Format.Encoding == VideoEncoding.Vp8
                ? (long)width * height > frameSize * 256L
                : macroblocks > frameSize;
            if (over)
            {
                reason = $"A {width}x{height} frame is larger than the peer's {frameSize} macroblocks.";
                return false;
            }
        }

        if (MaxDimension is int dimension && (widthMacroblocks > dimension || heightMacroblocks > dimension))
        {
            reason = $"A {width}x{height} frame is wider or taller than the peer's {dimension} macroblocks.";
            return false;
        }

        if (MaxFrameRate is double rate && frameRate > rate)
        {
            reason = $"{frameRate} frames per second is more than the peer's {rate}.";
            return false;
        }

        if (MaxMacroblocksPerSecond is long mbps && macroblocks * frameRate > mbps)
        {
            reason = $"A {width}x{height} frame at {frameRate} frames per second is more than the peer's {mbps} macroblocks per second.";
            return false;
        }

        reason = null;
        return true;
    }

    // floor(sqrt(8 * frameSize)): no side of a frame is longer (RFC 7741 section 6.1, ITU-T H.264 A.3.1).
    private static int MaxDimensionFor(int frameSize)
    {
        long area = 8L * frameSize;
        long root = (long)Math.Sqrt(area);
        while (root * root > area)
        {
            root--;
        }

        while ((root + 1) * (root + 1) <= area)
        {
            root++;
        }

        return (int)root;
    }

    private static void RequirePositive(long? value, string name)
    {
        if (value is long number)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number, name);
        }
    }
}
