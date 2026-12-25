using System.ComponentModel;
using System.Text.Json.Serialization;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What <c>Capture</c> takes a picture of: exactly one target. Read-only: nothing on the desktop changes
/// (Capture.Proposal.md D1).
/// </summary>
public sealed record CaptureRequest(
    [property: Description("Window ref from Observe, e.g. \"w1\": the window's own pixels.")] string? Window = null,
    [property: Description("Element ref from Observe, e.g. \"e12\": its window, cut to the element's bounds.")] string? Element = null,
    [property: Description("\"primary\": the whole primary display.")] string? Display = null,
    [property: Description("A closer look at part of an earlier capture: its id and a box in that image's pixels. Fresh pixels at the screen's own resolution, as a capture of its own.")] CaptureZoom? Zoom = null,
    [property: Description("Wait up to this many milliseconds for the screen to be still before the picture (0 to 3000, default 800). quiescent says whether it was.")] int? SettleMs = null);

/// <summary>A box in an earlier capture's image pixels, from (x0, y0) to (x1, y1).</summary>
public sealed record CaptureZoom(
    [property: Description("The capture id to zoom into, e.g. \"cap-7f3a12-4\".")] string Capture,
    [property: Description("Left edge, in that image's pixels.")] double X0,
    [property: Description("Top edge, in that image's pixels.")] double Y0,
    [property: Description("Right edge, in that image's pixels.")] double X1,
    [property: Description("Bottom edge, in that image's pixels.")] double Y1);

/// <summary>
/// The answer of one <c>Capture</c>: the picture's description (its id is what pointer steps name), or why there is none.
/// The image itself travels next to this as a content part; programs read it from <see cref="Image"/>.
/// </summary>
public sealed record CaptureResult
{
    public required bool Ok { get; init; }

    /// <summary>The capture, when <see cref="Ok"/>.</summary>
    public CaptureView? Capture { get; init; }

    /// <summary>Why there is no capture. Its code is a refusal token (capture_blank, window_minimized, layout_changed, ...).</summary>
    public ComputerError? Error { get; init; }

    /// <summary>The encoded image (PNG or JPEG, <see cref="CaptureView.MediaType"/>); not part of the JSON.</summary>
    [JsonIgnore]
    public ReadOnlyMemory<byte> Image { get; init; }

    /// <summary>The capture as the backend gave it.</summary>
    internal CapturedImage? Shot { get; init; }

    internal static CaptureResult Fail(string code, string message, string? hint = null) =>
        new() { Ok = false, Error = new ComputerError(code, message, hint) };
}

/// <summary>
/// One capture. Pointer steps name <see cref="Id"/> with a point in this image's pixels; the harness maps it to the
/// screen. <see cref="Native"/> is for programs: the model never needs it.
/// </summary>
public sealed record CaptureView(
    string Id,
    CaptureOf Of,
    string? Parent,
    int Width,
    int Height,
    string MediaType,
    bool Quiescent,
    string? Route,
    DateTimeOffset TakenAt,
    CaptureNative Native);

/// <summary>What a capture shows: a window, an element (of a window), or a display.</summary>
public sealed record CaptureOf(string? Window = null, string? Element = null, string? Display = null);

/// <summary>The native rectangle the image covers and its scale (native units per image pixel).</summary>
public sealed record CaptureNative(RectView Bounds, double ScaleX, double ScaleY);
