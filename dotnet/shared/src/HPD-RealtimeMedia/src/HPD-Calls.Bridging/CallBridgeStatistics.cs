#nullable enable

namespace HPD.Calls.Bridging;

/// <summary>A snapshot of a <see cref="CallBridge"/>'s counters.</summary>
public sealed record CallBridgeStatistics
{
    /// <summary>Gets what passed from the first call to the second.</summary>
    public CallBridgeDirectionStatistics FirstToSecond { get; init; } = new();

    /// <summary>Gets what passed from the second call to the first.</summary>
    public CallBridgeDirectionStatistics SecondToFirst { get; init; } = new();

    /// <summary>Gets the DTMF digits sent to the other call, both directions together.</summary>
    public long DtmfForwarded { get; init; }

    /// <summary>Gets the DTMF digits received but not sent to the other call, both directions together.</summary>
    public long DtmfNotForwarded { get; init; }
}

/// <summary>The counters of one direction of a <see cref="CallBridge"/>, by medium.</summary>
public sealed record CallBridgeDirectionStatistics
{
    /// <summary>Gets the voice.</summary>
    public CallBridgeAudioStatistics Voice { get; init; }

    /// <summary>Gets the sound of the shared screen.</summary>
    public CallBridgeAudioStatistics ScreenAudio { get; init; }

    /// <summary>Gets the camera.</summary>
    public CallBridgeVideoStatistics Camera { get; init; }

    /// <summary>Gets the shared screen.</summary>
    public CallBridgeVideoStatistics Screen { get; init; }
}

/// <summary>The counters of one sound in one direction of a <see cref="CallBridge"/>.</summary>
public readonly record struct CallBridgeAudioStatistics
{
    /// <summary>Gets the frames read from the one call and written to the other.</summary>
    public long Frames { get; init; }

    /// <summary>Gets the frames dropped because the receiving call's outbound queue held more than <see cref="CallBridgeOptions.MaxQueuedLatency"/>.</summary>
    public long DroppedForLatency { get; init; }

    /// <summary>Gets the frames dropped because a playback sent on the receiving call.</summary>
    public long DroppedForPlayback { get; init; }
}

/// <summary>The counters of one picture in one direction of a <see cref="CallBridge"/>.</summary>
public readonly record struct CallBridgeVideoStatistics
{
    /// <summary>Gets the pictures handed to the receiving call.</summary>
    public long Frames { get; init; }

    /// <summary>
    /// Gets the pictures the bridge's own queue dropped because it was full, and those that waited when their direction went
    /// off.
    /// </summary>
    public long DroppedFrames { get; init; }

    /// <summary>Gets the pictures dropped because a playback sent on the receiving call.</summary>
    public long DroppedForPlayback { get; init; }
}
