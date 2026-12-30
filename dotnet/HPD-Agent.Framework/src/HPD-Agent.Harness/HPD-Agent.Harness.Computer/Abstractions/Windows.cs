using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>One window-layer operation (window-vocabulary.yaml <c>operations</c>). <see cref="Placement"/> is for move_resize.</summary>
internal sealed record WindowRequest(WindowSubject Operation, Rect? Placement = null);

/// <summary>
/// A window as the window system sees it, read for every operation's read-back. Each field is evidence: a window manager
/// that cannot say whether a window is minimized answers Unknown, never false.
/// </summary>
/// <param name="Frame">The visible frame, decorations included (DWM extended frame bounds, the X11 frame window, the AX frame).</param>
internal sealed record WindowState(Evidence<bool> Exists, Evidence<bool> Minimized, Evidence<bool> Maximized, Evidence<Rect> Frame, Evidence<bool> Foreground)
{
    public static WindowState Gone(string reason) =>
        new(Evidence<bool>.Known(false), Evidence<bool>.Unknown(reason), Evidence<bool>.Unknown(reason), Evidence<Rect>.Unknown(reason), Evidence<bool>.Known(false));

    /// <summary>Nothing can be said about it, not even that it is gone: which window it is could not be told.</summary>
    public static WindowState Unreadable(string reason) =>
        new(Evidence<bool>.Unknown(reason), Evidence<bool>.Unknown(reason), Evidence<bool>.Unknown(reason), Evidence<Rect>.Unknown(reason), Evidence<bool>.Unknown(reason));
}

/// <summary>What running one route did.</summary>
internal enum WindowAttemptKind
{
    /// <summary>The route does not apply to this window here (not built, a requirement is missing, no such handle): try the next.</summary>
    NotApplicable,

    /// <summary>The request was sent; the read-back decides what it did.</summary>
    Sent,

    /// <summary>Refused before anything was sent.</summary>
    Refused,

    /// <summary>Sent, and the call did not finish.</summary>
    Uncertain,
}

internal sealed record WindowAttempt(WindowAttemptKind Kind, string? Detail = null, RefusalCode? Refusal = null)
{
    public static WindowAttempt NotApplicable(string? why = null) => new(WindowAttemptKind.NotApplicable, why);
    public static WindowAttempt Sent(string? what = null) => new(WindowAttemptKind.Sent, what);
    public static WindowAttempt Refuse(RefusalCode code, string? why = null) => new(WindowAttemptKind.Refused, why, code);
    public static WindowAttempt Uncertain(string? why = null) => new(WindowAttemptKind.Uncertain, why);
}

/// <summary>
/// The window system of one session (window-vocabulary.yaml): Win32, X11 with or without a window manager, a Wayland
/// compositor, or AppKit. It runs the routes that are not accessibility routes and reads windows back. Windows are the
/// accessibility layer's <see cref="WindowId"/>s; the backend maps each to its native handle when it runs, and a window
/// it cannot map is <see cref="WindowAttemptKind.NotApplicable"/> or gone, never guessed. The ladder, the accessibility
/// rungs and the read-back rules are shared (<see cref="WindowOperations"/>).
/// </summary>
internal interface IWindowSystem : IAsyncDisposable
{
    WindowSystem System { get; }

    /// <summary>The requirement tokens that hold in this session (<c>ewmh_window_manager</c>, <c>wlr_foreign_toplevel</c>, ...).</summary>
    IReadOnlySet<string> Requirements { get; }

    /// <summary>Runs one route of the generated ladder on a window.</summary>
    ValueTask<WindowAttempt> RunAsync(string route, WindowId window, WindowRequest request, Deadline deadline, CancellationToken cancellationToken = default);

    ValueTask<WindowState> ReadAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the clipboard's text through one clipboard route. Text is Known (empty when nothing is on the clipboard),
    /// Absent when the clipboard holds no text, Unknown when it could not be read; the attempt says whether the route ran.
    /// </summary>
    ValueTask<ClipboardRead> ReadClipboardAsync(string route, Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>Puts text on the clipboard through one clipboard route; the executor reads it back.</summary>
    ValueTask<WindowAttempt> WriteClipboardAsync(string route, string text, Deadline deadline, CancellationToken cancellationToken = default);
}

/// <summary>One clipboard read: whether the route ran, the text, and the clipboard's change counter where the OS keeps one.</summary>
internal sealed record ClipboardRead(WindowAttempt Attempt, Evidence<string> Text, Evidence<long> ChangeCount)
{
    public static ClipboardRead Not(WindowAttempt attempt) =>
        new(attempt, Evidence<string>.Unknown(attempt.Detail), Evidence<long>.Unknown(attempt.Detail));
}
