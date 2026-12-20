#nullable enable

using Microsoft.Extensions.Logging;

namespace HPD.Media.Congestion;

/// <summary>Configures a <see cref="CongestionController"/>.</summary>
public sealed record CongestionControllerOptions
{
    /// <summary>Gets the time source. Every timestamp given to the controller comes from it; the controller never reads it except at construction. <see cref="TimeProvider.System"/> by default.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets the rate the target starts at, in bit/s: 300 kbit/s, libwebrtc's <c>bitrate_settings.h:44</c> default.</summary>
    public long StartBitrate { get; init; } = 300_000;

    /// <summary>Gets the lowest target, in bit/s: 5 kbit/s (libwebrtc <c>kCongestionControllerMinBitrate</c>). The allocator's minimum raises it.</summary>
    public long MinBitrate { get; init; } = 5_000;

    /// <summary>Gets the highest target in bit/s, or null for none; the allocator's maximum then caps the target (twice the sum of the maximums).</summary>
    public long? MaxBitrate { get; init; }

    /// <summary>Gets how congestion-feedback observations name packets. Transport sequence by default; RFC 8888 uses SSRC and RTP sequence.</summary>
    public CongestionPacketMatching Matching { get; init; } = CongestionPacketMatching.TransportSequence;

    /// <summary>
    /// Gets a value indicating whether a congestion-feedback mechanism (transport-cc, -02 or RFC 8888) is negotiated. It sets the
    /// pacing factor to 1.1 (2.5 without) and turns on the feedback-loss rules of design section 4.3. True by default.
    /// </summary>
    public bool CongestionFeedbackNegotiated { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether the controller probes periodically while application limited (screenshare). Off by default:
    /// libwebrtc enables it only for screenshare (<c>probe_controller.cc:171,441</c>).
    /// </summary>
    public bool PeriodicAlrProbing { get; init; }

    /// <summary>Gets the logger for state-change events (category <c>HPD.Media.Congestion.CongestionController</c>), or null for none.</summary>
    public ILogger? Logger { get; init; }

    internal void Validate()
    {
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        ArgumentOutOfRangeException.ThrowIfLessThan(MinBitrate, 1000, "options.MinBitrate");
        ArgumentOutOfRangeException.ThrowIfLessThan(StartBitrate, MinBitrate, "options.StartBitrate");
        if (MaxBitrate is { } max)
        {
            if (max < MinBitrate)
            {
                throw new ArgumentException("MaxBitrate must not be below MinBitrate.", "options.MaxBitrate");
            }

            if (StartBitrate > max)
            {
                throw new ArgumentException("StartBitrate must not exceed MaxBitrate.", "options.StartBitrate");
            }
        }

        if (!Enum.IsDefined(Matching))
        {
            throw new ArgumentOutOfRangeException("options.Matching");
        }
    }
}
