#nullable enable

using HPD.Audio.Primitives;
using HPD.Video.Primitives;

namespace HPD.Calls.Bridging;

/// <summary>
/// Looks and listens on a <see cref="CallBridge"/> (<see cref="CallBridgeOptions.Tap"/>), such as for a transcript or a
/// recording. The bridge is the only reader of its calls, so it lends what passes: each piece of sound and each picture
/// that it hands to the other call, as it was received. What the bridge drops is not lent.
/// </summary>
/// <remarks>
/// <para>
/// The views are lent for the time of the call: copy what is to be kept. Each method runs on the loop that carries that
/// sound or picture, so it must return at once, and methods of different media and directions may run at the same time.
/// </para>
/// <para>An exception stops the bridge and faults <see cref="CallBridge.Completion"/>.</para>
/// </remarks>
public interface ICallBridgeTap
{
    /// <summary>Lends sound that passes. Does nothing unless implemented.</summary>
    /// <param name="from">The call that received it.</param>
    /// <param name="medium"><see cref="CallBridgeMedia.Voice"/> or <see cref="CallBridgeMedia.ScreenAudio"/>.</param>
    /// <param name="frame">The sound, in the format the call received it in.</param>
    void OnAudio(Call from, CallBridgeMedia medium, in AudioFrameView frame)
    {
    }

    /// <summary>Lends a picture that passes. Does nothing unless implemented.</summary>
    /// <param name="from">The call that received it.</param>
    /// <param name="medium"><see cref="CallBridgeMedia.Camera"/> or <see cref="CallBridgeMedia.Screen"/>.</param>
    /// <param name="frame">The picture, with the capture time it was received with.</param>
    void OnPicture(Call from, CallBridgeMedia medium, in VideoFrameView frame)
    {
    }
}
