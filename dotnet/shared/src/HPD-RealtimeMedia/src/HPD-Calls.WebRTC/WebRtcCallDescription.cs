#nullable enable

using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace HPD.Calls.WebRTC;

/// <summary>What a media section of a browser call is for, said by whoever offers it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WebRtcSectionKind>))]
public enum WebRtcSectionKind
{
    /// <summary>The voice (<see cref="Call.Audio"/>), an audio section.</summary>
    [JsonStringEnumMemberName("voice")]
    Voice,

    /// <summary>The camera (<see cref="Call.Video"/>), a video section.</summary>
    [JsonStringEnumMemberName("camera")]
    Camera,

    /// <summary>The shared screen (<see cref="Call.Screen"/>), a video section.</summary>
    [JsonStringEnumMemberName("screen")]
    Screen,

    /// <summary>The sound of the shared screen (<see cref="Call.ScreenAudio"/>), an audio section.</summary>
    [JsonStringEnumMemberName("screenAudio")]
    ScreenAudio
}

/// <summary>
/// A session description of a browser call: the SDP, and what its media sections are, by their mid (<c>a=mid</c>). SDP does
/// not say which of two audio sections is the voice, or which of two pictures the screen.
/// </summary>
/// <remarks>
/// <para>
/// A name counts when its mid first appears and holds for the life of the section; a later description may repeat it or leave
/// it out. A description is refused with <see cref="CallFailure.InvalidRequest"/>, and nothing is changed, when it gives a
/// living section another name, gives two living sections one name, gives a name to the wrong kind of media, or names a mid
/// that its SDP does not have. A section is living while its m-line is not rejected (port 0).
/// </para>
/// <para>
/// A section that is not named when it first appears is the voice if it is audio and no living section is the voice, and the
/// camera if it is video and no living section is the camera. Any further one is answered inactive. So a page that sends a
/// microphone and a camera names nothing, and one that shares a screen says so.
/// </para>
/// </remarks>
public sealed record WebRtcCallDescription
{
    /// <summary>Gets the SDP.</summary>
    public required string Sdp { get; init; }

    /// <summary>Gets what the sections are, by mid; empty names none.</summary>
    public IReadOnlyDictionary<string, WebRtcSectionKind> Sections { get; init; } = ReadOnlyDictionary<string, WebRtcSectionKind>.Empty;
}
