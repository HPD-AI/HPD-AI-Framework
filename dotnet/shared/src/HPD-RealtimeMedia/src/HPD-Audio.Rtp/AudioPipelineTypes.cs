#nullable enable

namespace HPD.Audio.Rtp;

/// <summary>What an <see cref="AudioPipeline"/> sends while the application writes no audio.</summary>
public enum RtpIdleFill
{
    /// <summary>Nothing: RTP stops while the application is silent.</summary>
    None = 0,

    /// <summary>Encoded silence every packet time, so PBX RTP timeouts and NAT bindings see continuous RTP.</summary>
    Silence = 1,

    /// <summary>One RFC 3389 comfort-noise packet when idling starts and every second after, when comfort noise is negotiated.</summary>
    ComfortNoise = 2
}

/// <summary>How an audio pipeline or call sends DTMF.</summary>
public enum RtpDtmfMode
{
    /// <summary>RFC 4733 events when telephone-event is negotiated, else in-band tones on G.711 or L16.</summary>
    Auto = 0,

    /// <summary>RFC 4733 events only.</summary>
    Rfc4733 = 1,

    /// <summary>In-band tones only, on G.711 or L16.</summary>
    InBand = 2,

    /// <summary>No DTMF is sent.</summary>
    Off = 3
}

/// <summary>Configures how an audio pipeline sends and receives DTMF.</summary>
public sealed record RtpDtmfOptions
{
    /// <summary>Gets how DTMF is sent. The default is <see cref="RtpDtmfMode.Auto"/>.</summary>
    public RtpDtmfMode Mode { get; init; } = RtpDtmfMode.Auto;

    /// <summary>Gets the RFC 4733 volume of sent events, in -dBm0 (0-63). The default is 10 (libre <c>telev.c:51</c>; pjmedia sends -10).</summary>
    public byte Volume { get; init; } = 10;

    /// <summary>Gets the pause between sent digits. The default is 50 ms.</summary>
    public TimeSpan InterDigitGap { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Gets how many end packets close each sent event, one packet time apart (1-5). The default is 3 (libre <c>telev.c:48</c>).</summary>
    public int EndPacketCount { get; init; } = 3;

    /// <summary>
    /// Gets whether outbound audio is suppressed while an event is sent, as pjmedia does (<c>stream.c:1162-1192</c>).
    /// The default is true; false with matching clock rates interleaves audio and events.
    /// </summary>
    public bool SuppressAudioDuringEvents { get; init; } = true;

    /// <summary>
    /// Gets how long a received event may go without a packet before it completes without its end packets, or null
    /// for five remote packet times, at least 250 ms.
    /// </summary>
    public TimeSpan? ReceiveEndTimeout { get; init; }

    /// <summary>Checks every value up front.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A value is out of range; the message names it.</exception>
    public void Validate()
    {
        if (!Enum.IsDefined(Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(Mode), Mode, "The DTMF mode is not defined.");
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(Volume, (byte)63, "options.Dtmf.Volume");
        ArgumentOutOfRangeException.ThrowIfLessThan(InterDigitGap, TimeSpan.Zero, "options.Dtmf.InterDigitGap");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(InterDigitGap, TimeSpan.FromSeconds(5), "options.Dtmf.InterDigitGap");
        ArgumentOutOfRangeException.ThrowIfLessThan(EndPacketCount, 1, "options.Dtmf.EndPacketCount");
        ArgumentOutOfRangeException.ThrowIfGreaterThan(EndPacketCount, 5, "options.Dtmf.EndPacketCount");
        if (ReceiveEndTimeout is { } timeout && (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(1)))
        {
            throw new ArgumentOutOfRangeException("options.Dtmf.ReceiveEndTimeout", timeout, "The receive end timeout must be positive and at most one minute.");
        }
    }
}
