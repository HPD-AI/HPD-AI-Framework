#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Resampling;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Carriers;

/// <summary>
/// Configures paced inbound playout: received audio waits in a buffer and leaves it one frame at a
/// time on a local clock, which smooths the bursts a TCP stall causes at the cost of delay.
/// </summary>
public sealed record CarrierPlayoutOptions
{
    /// <summary>Gets how much audio is buffered before playout starts.</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromMilliseconds(60);

    /// <summary>Gets the lowest target delay the buffer decays to while nothing underruns.</summary>
    public TimeSpan MinDelay { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>Gets the highest target delay underruns raise it to; TCP stalls exceed UDP jitter.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMilliseconds(300);
}

/// <summary>Configures a <see cref="CarrierAudioCall"/>.</summary>
public sealed record CarrierAudioCallOptions : AudioCallOptions
{
    private static readonly int[] SupportedRates = [8000, 16000, 24000, 32000, 44100, 48000];

    /// <summary>
    /// Gets the sample rate of <see cref="AudioCall.InboundAudio"/> and <see cref="AudioCall.OutboundAudio"/>:
    /// 8000, 16000, 24000, 32000, 44100, or 48000; null keeps the carrier's rate (8000). Audio is
    /// resampled at the call's edge.
    /// </summary>
    public int? SampleRate { get; init; }

    /// <summary>Gets the resampler quality when <see cref="SampleRate"/> differs from the carrier's rate.</summary>
    public AudioResamplerQuality ResamplerQuality { get; init; } = AudioResamplerQuality.Standard;

    /// <summary>Gets the duration of the frames sent to the carrier and of paced or concealed inbound frames, from 10 to 60 ms in whole samples.</summary>
    public TimeSpan FrameDuration { get; init; } = TimeSpan.FromMilliseconds(20);

    /// <summary>Gets the paced inbound playout, or null to deliver each media message as it arrives (the lowest delay).</summary>
    public CarrierPlayoutOptions? InboundPlayout { get; init; }

    /// <summary>
    /// Gets a value indicating whether a jump in the carrier's media timestamps is filled with
    /// concealed audio, so the inbound stream keeps real time across audio the carrier did not send.
    /// </summary>
    public bool ConcealTimestampGaps { get; init; } = true;

    /// <summary>Gets the longest timestamp gap concealed; the frame after a longer gap is flagged as a discontinuity.</summary>
    public TimeSpan MaxConcealedGap { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets how much outbound audio waits locally before writes see backpressure.</summary>
    public TimeSpan MaxQueuedDuration { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets how far ahead of the carrier's playout outbound audio is sent. The carrier buffers what
    /// it receives; keeping that buffer this short lets a clear cut speech off quickly.
    /// </summary>
    public TimeSpan PlayoutLead { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Gets a value indicating whether <see cref="AudioCall.SendDtmfAsync"/> sends digits as Q.23 dual
    /// tones in the outbound audio, the only way a carrier media stream carries them. The default is true.
    /// </summary>
    /// <remarks>
    /// The tones (-9 and -7 dBm0, 2 ms raised-cosine ramps, 50 ms of silence after each) are queued
    /// behind the outbound audio already written, so they keep its order and its backpressure; call
    /// <see cref="AudioCall.ClearOutboundAudioAsync"/> first to send them at once. When false,
    /// <see cref="AudioCall.CanSendDtmf"/> is false.
    /// </remarks>
    public bool SendDtmfAsTones { get; init; } = true;

    /// <summary>Gets how long <see cref="CarrierAudioCall.ReadStartAsync"/> waits for the carrier's start message.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets the largest WebSocket message read; a longer one is skipped and counted as dropped.</summary>
    public int MaxMessageBytes { get; init; } = 64 * 1024;

    /// <summary>Gets the clock for pacing, playout, DTMF timestamps, and timeouts.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Gets the factory for the call's logger (category <c>HPD.Audio.Carriers.CarrierAudioCall</c>), or null for none. A
    /// <see cref="CarrierCallEndpoint"/> fills it with <see cref="CarrierCallEndpointOptions.LoggerFactory"/> when it is null.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Checks every value, throwing <see cref="ArgumentOutOfRangeException"/> for the first one out of range.</summary>
    internal void Validate(int carrierRate)
    {
        ArgumentNullException.ThrowIfNull(TimeProvider, "options.TimeProvider");
        if (SampleRate is { } rate && Array.IndexOf(SupportedRates, rate) < 0)
        {
            throw new ArgumentOutOfRangeException("options.SampleRate", rate, "The sample rate must be 8000, 16000, 24000, 32000, 44100, or 48000.");
        }

        if (FrameDuration < TimeSpan.FromMilliseconds(10) || FrameDuration > TimeSpan.FromMilliseconds(60) ||
            !IsWholeSamples(FrameDuration, carrierRate) || !IsWholeSamples(FrameDuration, SampleRate ?? carrierRate))
        {
            throw new ArgumentOutOfRangeException("options.FrameDuration", FrameDuration, "The frame duration must be 10 to 60 ms and a whole number of samples at the carrier's and the call's rates.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcealedGap, TimeSpan.Zero, "options.MaxConcealedGap");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxQueuedDuration, TimeSpan.Zero, "options.MaxQueuedDuration");
        ArgumentOutOfRangeException.ThrowIfLessThan(PlayoutLead, FrameDuration, "options.PlayoutLead");
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(StartTimeout, TimeSpan.Zero, "options.StartTimeout");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxMessageBytes, 1024, "options.MaxMessageBytes");
        if (InboundPlayout is { } playout)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(playout.MinDelay, FrameDuration, "options.InboundPlayout.MinDelay");
            ArgumentOutOfRangeException.ThrowIfLessThan(playout.InitialDelay, playout.MinDelay, "options.InboundPlayout.InitialDelay");
            ArgumentOutOfRangeException.ThrowIfLessThan(playout.MaxDelay, playout.InitialDelay, "options.InboundPlayout.MaxDelay");
            ArgumentOutOfRangeException.ThrowIfGreaterThan(playout.MaxDelay, TimeSpan.FromSeconds(5), "options.InboundPlayout.MaxDelay");
        }
    }

    private static bool IsWholeSamples(TimeSpan duration, int rate) => duration.Ticks * rate % TimeSpan.TicksPerSecond == 0;
}
