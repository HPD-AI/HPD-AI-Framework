using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Runs one <c>Capture</c> (Capture.Proposal.md): resolves its target from the session's refs or an earlier capture,
/// captures through the backend (identity sandwich, stillness, black-frame check, fit and budget all there), and
/// describes the picture. Refusals are tokens; nothing is clamped or guessed.
/// </summary>
internal static class ComputerCapturer
{
    /// <summary>The stillness wait: the default, and the spec's ceiling (physical-vocabulary.yaml timing.stillness).</summary>
    public const int DefaultSettleMs = 800, MaxSettleMs = 3000;

    /// <summary>The smallest zoom box side, in the parent image's pixels.</summary>
    public const int MinZoomSide = 8;

    public static async Task<CaptureResult> RunAsync(IAccessibilityBackend? a11y, ICaptureBackend? capture, ObserveState state, CaptureRequest request, TimeSpan timeout, CancellationToken ct, DateTimeOffset? lastInput = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(request);
        if (capture is null)
            return CaptureResult.Fail(RefusalInfo.Token(RefusalCode.CaptureUnavailable), "The desktop's helper offers no capture backend.");
        var targets = (request.Window is not null ? 1 : 0) + (request.Element is not null ? 1 : 0) + (request.Display is not null ? 1 : 0) + (request.Zoom is not null ? 1 : 0);
        if (targets != 1)
            return CaptureResult.Fail("invalid_argument", "Give exactly one of window, element, display or zoom.");
        var settleMs = request.SettleMs ?? DefaultSettleMs;
        if (settleMs is < 0 or > MaxSettleMs)
            return CaptureResult.Fail("invalid_argument", $"settleMs is 0 to {MaxSettleMs}.");
        var settle = TimeSpan.FromMilliseconds(settleMs);
        var deadline = Deadline.After(timeout + settle);
        var refs = state.Refs;

        CaptureTarget target;
        CaptureOf of;
        string? parent = null;
        Rect? parentWindowRect = null;
        if (request.Window is { } windowRef)
        {
            if (!refs.TryWindow(windowRef, out var window)) return UnknownRef(windowRef, "window");
            target = new CaptureTarget(CaptureTargetKind.Window, window);
            of = new CaptureOf(Window: windowRef);
            state.WorkedIn = windowRef;
        }
        else if (request.Element is { } elementRef)
        {
            var found = refs.LookUp(elementRef, out var identity);
            if (found == RefLookup.Expired)
                return CaptureResult.Fail("stale_element", RefTable.ExpiredMessage(elementRef), "Observe again for a current ref.");
            if (found != RefLookup.Found) return UnknownRef(elementRef, "element");
            if (a11y is null) return CaptureResult.Fail("no_accessibility", "The desktop's helper offers no accessibility backend to find the element.");
            // The element as it is now: its bounds are read live, never taken from an old tree.
            var tree = await a11y.ReadTreeAsync(identity.Window, new TreeQuery(MaxNodes: 1, MaxDepth: 0, Root: identity), deadline, ct).ConfigureAwait(false);
            if (tree.Nodes.Count == 0)
                return CaptureResult.Fail("stale_element", $"{elementRef} is not in its window now ({tree.IncompleteReason}).", "Observe again for a current ref.");
            var bounds = tree.Nodes[0].Bounds;
            if (!bounds.IsKnown || bounds.Value.Width <= 0 || bounds.Value.Height <= 0)
                return CaptureResult.Fail(RefusalInfo.Token(RefusalCode.CaptureUnavailable), $"{elementRef} has no bounds on screen ({bounds}).", "Capture its window instead.");
            target = new CaptureTarget(CaptureTargetKind.Window, identity.Window, Crop: bounds.Value);
            of = new CaptureOf(Window: refs.WindowOf(identity), Element: elementRef);
            state.WorkedIn = of.Window;
        }
        else if (request.Display is { } display)
        {
            if (!string.Equals(display, "primary", StringComparison.Ordinal))
                return CaptureResult.Fail("invalid_argument", $"'{display}' is not a display.", "Use \"primary\".");
            target = new CaptureTarget(CaptureTargetKind.Display);
            of = new CaptureOf(Display: display);
        }
        else
        {
            var zoom = request.Zoom!;
            if (!capture.Ledger.TryGet(zoom.Capture, out var width, out var height, out var native, out var window, out var windowRect))
                return Refused(RefusalCode.CaptureExpired, $"capture {zoom.Capture} is unknown here (expired, or from an earlier computer helper)");
            if (zoom.X1 - zoom.X0 < MinZoomSide || zoom.Y1 - zoom.Y0 < MinZoomSide)
                return CaptureResult.Fail("invalid_argument", $"A zoom box is at least {MinZoomSide} pixels a side, with x1 > x0 and y1 > y0.");
            if (zoom.X0 < 0 || zoom.Y0 < 0 || zoom.X1 > width || zoom.Y1 > height)
                return CaptureResult.Fail("invalid_argument", $"The box is outside the {width}x{height} image of {zoom.Capture}; points are never clamped.");
            // Box edges map linearly onto the parent's native rectangle (edges, not pixel centres).
            double sx = native.Width / width, sy = native.Height / height;
            var crop = new Rect(native.X + zoom.X0 * sx, native.Y + zoom.Y0 * sy, (zoom.X1 - zoom.X0) * sx, (zoom.Y1 - zoom.Y0) * sy);
            target = window is { } w ? new CaptureTarget(CaptureTargetKind.Window, w, Crop: crop) : new CaptureTarget(CaptureTargetKind.Display, Crop: crop);
            of = state.Picture.CaptureOf(zoom.Capture) ?? (window is { } ww ? new CaptureOf(Window: refs.Window(ww)) : new CaptureOf(Display: "primary"));
            parent = zoom.Capture;
            parentWindowRect = window is not null ? windowRect : null;
        }

        // An app that has not begun to answer the last input looks as still as one that is done with it.
        if (settle > TimeSpan.Zero && lastInput + CaptureCore.MinSpan - DateTimeOffset.UtcNow is { } left && left > TimeSpan.Zero)
            await Task.Delay(left < settle ? left : settle, ct).ConfigureAwait(false);
        var shot = await capture.CaptureAsync(target, settle, deadline, ct).ConfigureAwait(false);
        if (!shot.Ok) return Refused(shot.Refusal!.Value, shot.Detail);
        var image = shot.Image!;
        // A zoom shows the parent's box only while the window stands where it did: otherwise the box names other content.
        if (parentWindowRect is { } then && capture.Ledger.TryGet(image.CaptureId, out _, out _, out _, out _, out var now) && !Near(now, then))
            return Refused(RefusalCode.LayoutChanged, $"the window moved since {parent} ({then} -> {now}); capture it again and zoom into the new capture");
        state.Picture.Captured(image.CaptureId, of, capture.Ledger.Capacity);
        var b = image.NativeBounds;
        return new CaptureResult
        {
            Ok = true,
            Image = image.Bytes,
            Shot = image,
            Capture = new CaptureView(image.CaptureId, of, parent, image.Width, image.Height, image.MediaType, image.Quiescent, image.Route,
                DateTimeOffset.UtcNow, new CaptureNative(new RectView(b.X, b.Y, b.Width, b.Height), image.ScaleX, image.ScaleY)),
        };
    }

    /// <summary>A refusal token as the error: the backend's detail, with the spec's meaning as the hint.</summary>
    private static CaptureResult Refused(RefusalCode code, string? detail) =>
        CaptureResult.Fail(RefusalInfo.Token(code), detail ?? RefusalInfo.Meaning(code), detail is null ? null : RefusalInfo.Meaning(code));

    private static CaptureResult UnknownRef(string reference, string what) =>
        CaptureResult.Fail("unknown_ref", $"'{reference}' is not a {what} ref of this session.",
            what == "window" ? "Use a window ref from Observe's windows action, e.g. \"w1\"." : "Use an element ref from a tree or find result, e.g. \"e12\".");

    private static bool Near(Rect a, Rect b) =>
        Math.Abs(a.X - b.X) <= 1 && Math.Abs(a.Y - b.Y) <= 1 && Math.Abs(a.Width - b.Width) <= 1 && Math.Abs(a.Height - b.Height) <= 1;
}
