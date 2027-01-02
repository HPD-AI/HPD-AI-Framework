#nullable enable

using HPD.Audio.Resampling;

namespace HPD.Calls.Bridging;

/// <summary>The media a <see cref="CallBridge"/> passes between its calls.</summary>
[Flags]
public enum CallBridgeMedia
{
    /// <summary>No media: the bridge passes the DTMF digits only.</summary>
    None = 0,

    /// <summary>The caller's voice, <see cref="Call.Audio"/>.</summary>
    Voice = 1 << 0,

    /// <summary>The camera, <see cref="Call.Video"/>.</summary>
    Camera = 1 << 1,

    /// <summary>The shared screen, <see cref="Call.Screen"/>.</summary>
    Screen = 1 << 2,

    /// <summary>The sound of the shared screen, <see cref="Call.ScreenAudio"/>.</summary>
    ScreenAudio = 1 << 3,

    /// <summary>All four.</summary>
    All = Voice | Camera | Screen | ScreenAudio
}

/// <summary>What a <see cref="CallBridge"/> does with the DTMF digits one call receives.</summary>
public enum CallBridgeDtmf
{
    /// <summary>Never sends the digits to the other call; <see cref="CallBridgeOptions.DtmfReceived"/> still sees them.</summary>
    Drop,

    /// <summary>
    /// Sends each digit to the other call with <see cref="CallDtmf.SendAsync"/> when that call can
    /// send DTMF (<see cref="CallDtmf.CanSend"/>); otherwise <see cref="CallBridgeOptions.DtmfReceived"/> sees it.
    /// </summary>
    ForwardWhenSupported
}

/// <summary>Configures a <see cref="CallBridge"/>. A record, so defaults can be adjusted with <c>with { ... }</c>.</summary>
public sealed record CallBridgeOptions
{
    /// <summary>
    /// Gets the media to pass. <see cref="CallBridgeMedia.All"/> by default. A medium passes when both calls carry it, at any
    /// time during the bridge; one that is not named here is not read, so its picture is not decoded.
    /// </summary>
    public CallBridgeMedia Media { get; init; } = CallBridgeMedia.All;

    /// <summary>Gets what is lent the sound and the pictures the bridge passes, such as a transcript or a recorder; null for nothing.</summary>
    public ICallBridgeTap? Tap { get; init; }

    /// <summary>Gets the resampling filter quality used when the calls run at different rates. <see cref="AudioResamplerQuality.LowLatency"/> by default.</summary>
    public AudioResamplerQuality Quality { get; init; } = AudioResamplerQuality.LowLatency;

    /// <summary>
    /// Gets how much audio a call's outbound queue may hold before the bridge drops audio for it
    /// instead of queueing more. 200 ms by default; must be positive. Applies to calls whose
    /// outbound path reports its queue, such as paced RTP and carrier calls. A carrier call's queue
    /// includes the audio it keeps buffered at the carrier on purpose (its playout lead, 100 ms by
    /// default), so keep this comfortably above that lead plus one frame.
    /// </summary>
    public TimeSpan MaxQueuedLatency { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Gets what the bridge does with received DTMF digits. <see cref="CallBridgeDtmf.ForwardWhenSupported"/> by default.</summary>
    public CallBridgeDtmf Dtmf { get; init; } = CallBridgeDtmf.ForwardWhenSupported;

    /// <summary>
    /// Gets a callback that receives each DTMF digit the bridge does not send to the other call, with
    /// the call that received it. It runs on the bridge's DTMF loop; an exception it throws stops
    /// the bridge and faults <see cref="CallBridge.Completion"/>.
    /// </summary>
    public Action<Call, DtmfEvent>? DtmfReceived { get; init; }

    /// <summary>
    /// Gets a value indicating whether the bridge hangs up the other call, with
    /// <see cref="CallEnd.HungUp"/>, when one call ends. True by default.
    /// </summary>
    public bool HangUpTogether { get; init; } = true;
}
