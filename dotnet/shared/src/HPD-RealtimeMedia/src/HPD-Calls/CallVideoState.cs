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
    /// Gets a value indicating whether a server holds the peer's picture back, such as for bandwidth. The peer has not
    /// stopped sending: what has arrived stays. False whenever <see cref="CanReceive"/> is.
    /// </summary>
    public bool IsReceivePaused { get; init; }

    /// <summary>
    /// Gets a value indicating whether no picture can leave now, for whatever reason, so that rendering one is wasted
    /// work. True whenever <see cref="CanSend"/> is false.
    /// </summary>
    public bool IsSendPaused { get; init; }
}
