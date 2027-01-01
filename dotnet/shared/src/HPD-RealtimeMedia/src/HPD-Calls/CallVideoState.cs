#nullable enable

namespace HPD.Calls;

/// <summary>Which audio directions a call carries now, as <see cref="CallAudio.State"/> returns them.</summary>
public readonly record struct CallAudioState
{
    /// <summary>Gets a value indicating whether the peer is sending audio to this side, as negotiated.</summary>
    public bool CanReceive { get; init; }

    /// <summary>Gets a value indicating whether the peer is receiving audio from this side, as negotiated.</summary>
    public bool CanSend { get; init; }
}

/// <summary>Where one video of a call stands, as <see cref="CallVideo.State"/> returns it.</summary>
public readonly record struct CallVideoState
{
    /// <summary>Gets a value indicating whether the peer is sending this video.</summary>
    public bool CanReceive { get; init; }

    /// <summary>Gets a value indicating whether the peer is receiving this video.</summary>
    public bool CanSend { get; init; }

    /// <summary>
    /// Gets why the peer's picture stands still. <see cref="VideoPause.Off"/> exactly when <see cref="CanReceive"/> is false.
    /// </summary>
    public VideoPause ReceivePause { get; init; }

    /// <summary>
    /// Gets why no picture can leave now, so that rendering one is wasted work. <see cref="VideoPause.Off"/> whenever
    /// <see cref="CanSend"/> is false, and while the call is not connected.
    /// </summary>
    public VideoPause SendPause { get; init; }
}

/// <summary>
/// Why a picture stands still, as <see cref="CallVideoState.ReceivePause"/> and <see cref="CallVideoState.SendPause"/> say.
/// Several reasons may hold at once; the state shows the first of them in the order declared here.
/// </summary>
public enum VideoPause
{
    /// <summary>Nothing holds the picture back.</summary>
    None,

    /// <summary>The direction does not run: the peer sends or takes nothing, it failed, or the call is not connected.</summary>
    Off,

    /// <summary>Receiving: this side paused it (<see cref="CallVideo.ReceiveRequest"/>). Sending: the peer paused it.</summary>
    Requested,

    /// <summary>Receiving only: nobody reads it here.</summary>
    NotRead,

    /// <summary>Sending only: nobody in the room looks at it.</summary>
    NotWatched,

    /// <summary>Receiving: a server holds it back. Sending: the link carries none of the sizes that are wanted.</summary>
    Bandwidth
}
