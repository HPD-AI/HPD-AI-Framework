using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// A time budget carried through every native call, so a hung application ends
/// the call with a timeout instead of blocking the agent (lessons ledger P2).
/// </summary>
public readonly record struct Deadline(DateTimeOffset At)
{
    public static Deadline After(TimeSpan budget) => new(DateTimeOffset.UtcNow + budget);
    public TimeSpan Remaining => At - DateTimeOffset.UtcNow is var r && r > TimeSpan.Zero ? r : TimeSpan.Zero;
    public bool Expired => Remaining == TimeSpan.Zero;
}

/// <summary>Whether input reached the application (lessons ledger C3: an API return value is never proof).</summary>
public enum Delivery
{
    NotDelivered,
    DeliveredUnverified,
    DeliveredVerified,
}

/// <summary>What an action is known to have done.</summary>
public enum ActionEffect
{
    /// <summary>A read-back shows the requested effect.</summary>
    Confirmed,

    /// <summary>Only part was delivered; the outcome says how much.</summary>
    Partial,

    /// <summary>Delivered, but nothing can confirm the effect.</summary>
    Unverifiable,

    /// <summary>The readable state did not change; not proof that nothing happened.</summary>
    SuspectedNoop,

    /// <summary>Deliberately not delivered.</summary>
    Refused,
}

/// <summary>One fact an outcome rests on (a value read back, a window that opened).</summary>
public sealed record EvidenceItem(string Kind, string Detail);

/// <summary>
/// The result of one action or input. <see cref="Effect"/> is <see cref="ActionEffect.Confirmed"/>
/// only with at least one <see cref="Evidence"/> item (lessons ledger C2).
/// </summary>
public sealed record Outcome(
    Delivery Delivery,
    ActionEffect Effect,
    string Route,
    IReadOnlyList<EvidenceItem> Evidence,
    RefusalCode? Refusal = null,
    string? Hint = null)
{
    public static Outcome Refused(RefusalCode code, string route, string? hint = null) =>
        new(Delivery.NotDelivered, ActionEffect.Refused, route, [], code, hint ?? RefusalInfo.Meaning(code));
}

// ---------------------------------------------------------------- accessibility

/// <summary>An opaque, backend-issued window handle (corroborated identity, not a raw HWND).</summary>
public readonly record struct WindowId(string Value);

public readonly record struct Rect(double X, double Y, double Width, double Height);

public sealed record WindowInfo(WindowId Id, int ProcessId, Evidence<string> Title, Evidence<Rect> Bounds, Evidence<bool> Focused);

/// <summary>
/// The windows found. When an application does not answer, its windows are missing and
/// <see cref="Complete"/> is false: confirmed windows stay usable, but a missing window
/// proves nothing (it did not necessarily close).
/// </summary>
public sealed record WindowInventory(IReadOnlyList<WindowInfo> Windows, bool Complete, IReadOnlyList<string> Issues);

/// <summary>
/// The identity evidence needed to find an element again before acting on it.
/// Values and bounds are never identity (lessons ledger E3).
/// </summary>
public sealed record ElementIdentity(WindowId Window, string NativeId, IReadOnlyDictionary<string, string> Fields);

/// <summary>One element of an observed tree, in the canonical vocabulary, with its native facts kept for diagnostics.</summary>
public sealed record ObservedNode(
    int Index,
    int? Parent,
    int Depth,
    RoleResolution Role,
    StateResolution States,
    Evidence<string> Name,
    Evidence<string> Description,
    Evidence<Rect> Bounds,
    ElementIdentity Identity,
    string? NativeRole,
    string? NativeSubrole,
    IReadOnlyDictionary<string, IReadOnlyList<string>> NativeDetail,
    IReadOnlyDictionary<Property, Evidence<string>> Properties);

/// <param name="Properties">Canonical properties to read for every node (each costs native reads; name, description and bounds are always read).</param>
/// <param name="MaxManagedChildren">
/// A container that manages its descendants (virtualized) is walked only when it reports at most this
/// many children; above it the walk stops there and the tree is incomplete.
/// </param>
public sealed record TreeQuery(int MaxNodes = 2000, int MaxDepth = 40, int MaxManagedChildren = VirtualizationInfo.MaxProbe, IReadOnlySet<Property>? Properties = null);

/// <summary>
/// An observed window tree. <see cref="Complete"/> is false when the walk was cut short;
/// missing nodes are then unknown, not absent (lessons ledger E4).
/// </summary>
public sealed record ObservedTree(WindowId Window, IReadOnlyList<ObservedNode> Nodes, bool Complete, string? IncompleteReason);

/// <summary>A resolved live element; backends subclass it with their native handle.</summary>
public abstract class LiveElement
{
    protected LiveElement(ElementIdentity identity) => Identity = identity;
    public ElementIdentity Identity { get; }
}

public sealed record AccessibleActionRequest(AccessibleAction Action, string? Value = null);

/// <summary>What a backend can do on this machine, for the capability matrix and refusals.</summary>
public sealed record BackendCapabilities(IReadOnlySet<AccessibleAction> Actions, IReadOnlySet<string> Notes);

/// <summary>
/// The accessibility lower layer for one OS (UI Automation, AT-SPI2 or AX).
/// Roles and states come from <see cref="RoleResolver"/> and <see cref="StateResolver"/>
/// over the generated rule tables; backends supply only native facts and actions.
/// </summary>
public interface IAccessibilityBackend : IAsyncDisposable
{
    AccessibilityPlatform Platform { get; }

    BackendCapabilities Capabilities { get; }

    ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken cancellationToken = default);

    ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>Finds the element again from its identity, live, immediately before input. Unknown or Absent: stale.</summary>
    ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken cancellationToken = default);

    ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>Reads canonical properties of a resolved element through the generated sources (<see cref="PropertyResolver"/>).</summary>
    ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a table without walking it, through the generated steps (<see cref="TableReader"/>): one cell's text,
    /// the header texts, or the selected row numbers (<see cref="TableOperationInfo.Returns"/>).
    /// <paramref name="cell"/> is read only by operations that take a cell.
    /// </summary>
    ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs one text operation through the generated steps (<see cref="TextOperations.RunAsync"/>); offsets and lengths are
    /// code points, converted at the edge. A secure element answers Absent(<see cref="TextOperations.SecureReason"/>) and is
    /// never read. The shared paging, select-by-text and caret executors are in <see cref="TextOperations"/>.
    /// </summary>
    ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken cancellationToken = default);
}

/// <summary>A 0-based cell address.</summary>
public readonly record struct TableCellAddress(int Row, int Column);

// ---------------------------------------------------------------- physical input

public enum PointerButton
{
    Left,
    Right,
    Middle,
    Back,
    Forward,
}

/// <summary>A point in a named coordinate space; pointer input always names the capture it was planned on.</summary>
public sealed record ScreenPoint(double X, double Y, string CaptureId);

/// <summary>One physical input request. The backend picks a route from the generated ladders.</summary>
public abstract record InputRequest;

public sealed record KeyChordInput(IReadOnlyList<Modifier> Modifiers, Key Key) : InputRequest
{
    /// <summary>
    /// The element the keys are meant for, when the caller knows it. A route that delivers to the focused control can
    /// fall back to it where nothing holds keyboard focus (a desktop that is never shown).
    /// </summary>
    public ElementIdentity? Field { get; init; }
}

public sealed record TextInput(string Text) : InputRequest
{
    /// <summary>The field the text is meant for, when the caller knows it (see <see cref="KeyChordInput.Field"/>).</summary>
    public ElementIdentity? Field { get; init; }
}

public sealed record ClickInput(ScreenPoint Point, PointerButton Button = PointerButton.Left, int Count = 1, IReadOnlyList<Modifier>? Modifiers = null) : InputRequest;

public sealed record ScrollInput(ScreenPoint Point, int NotchesX, int NotchesY) : InputRequest;

public sealed record DragInput(IReadOnlyList<ScreenPoint> Path, PointerButton Button = PointerButton.Left, TimeSpan? Duration = null) : InputRequest;

/// <summary>
/// Physical input for one OS and session. Each request runs on the first applicable
/// route of the generated ladder whose <see cref="InputRoute.Effects"/> fit
/// the allowed effects passed to <see cref="SendAsync"/>; otherwise it is refused before anything is sent.
/// </summary>
public interface IInputBackend : IAsyncDisposable
{
    /// <summary>The routes usable in this session (requirements already checked).</summary>
    IReadOnlyList<InputRoute> AvailableRoutes { get; }

    ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken cancellationToken = default);
}

// ---------------------------------------------------------------- capture

public enum CaptureTargetKind
{
    Display,
    Window,
    Region,
}

public sealed record CaptureTarget(CaptureTargetKind Kind, WindowId? Window = null, Rect? Region = null, string? DisplayId = null);

/// <summary>
/// A capture and the transform from its pixels to native input coordinates. Its
/// <see cref="CaptureId"/> is what coordinate input names (lessons ledger P8).
/// </summary>
public sealed record CapturedImage(string CaptureId, string MediaType, ReadOnlyMemory<byte> Bytes, int Width, int Height, Rect NativeBounds, double ScaleX, double ScaleY, bool Quiescent, string? Route = null);

public interface ICaptureBackend : IAsyncDisposable
{
    IReadOnlyList<InputRoute> AvailableRoutes { get; }

    /// <summary>Every capture's transform, by capture id: coordinate input maps through it (share it with the input backend).</summary>
    CaptureLedger Ledger { get; }

    /// <summary>Captures, with an identity check before and after; a change discards the bytes.</summary>
    ValueTask<Evidence<CapturedImage>> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken cancellationToken = default);
}
