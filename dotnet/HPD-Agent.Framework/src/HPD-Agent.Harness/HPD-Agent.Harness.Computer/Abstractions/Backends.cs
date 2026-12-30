using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// A time budget carried through every native call, so a hung application ends
/// the call with a timeout instead of blocking the agent (lessons ledger P2).
/// </summary>
internal readonly record struct Deadline(DateTimeOffset At)
{
    public static Deadline After(TimeSpan budget) => new(DateTimeOffset.UtcNow + budget);
    public TimeSpan Remaining => At - DateTimeOffset.UtcNow is var r && r > TimeSpan.Zero ? r : TimeSpan.Zero;
    public bool Expired => Remaining == TimeSpan.Zero;
}

/// <summary>One fact an outcome rests on (a value read back, a window that opened).</summary>
internal sealed record EvidenceItem(string Kind, string Detail);

/// <summary>How much of a partial input arrived, in the request's own unit (code points for text, events for keys).</summary>
internal readonly record struct PartialCount(int Arrived, int Of);

/// <summary>
/// The result of one action or input. <see cref="Effect"/> is <see cref="ActionEffect.Confirmed"/>
/// only with at least one <see cref="Evidence"/> item (lessons ledger C2).
/// </summary>
/// <param name="Count">For <see cref="ActionEffect.Partial"/>: how much arrived.</param>
/// <param name="Committed">For set_value and typing: whether the value survived focus leaving the control, when checked.</param>
/// <param name="Typing">For typed text: what the field's read-back found.</param>
internal sealed record Outcome(
    Delivery Delivery,
    ActionEffect Effect,
    string Route,
    IReadOnlyList<EvidenceItem> Evidence,
    RefusalCode? Refusal = null,
    string? Hint = null,
    PartialCount? Count = null,
    CommitState? Committed = null,
    TypingOutcome? Typing = null)
{
    /// <summary>Safe only when nothing was delivered (physical-vocabulary.yaml results.retry).</summary>
    public RetrySafety Retry => ResultInfo.Retry(Delivery);

    public static Outcome Refused(RefusalCode code, string route, string? hint = null) =>
        new(Delivery.NotDelivered, ActionEffect.Refused, route, [], code, hint ?? RefusalInfo.Meaning(code));

    /// <summary>
    /// The request was sent and the call did not finish (a timeout, a disconnect): the input may have landed
    /// (physical-vocabulary.yaml rules.uncertain_after_send). Never reported as delivered.
    /// </summary>
    public static Outcome Uncertain(string route, string? reason) =>
        new(Delivery.DeliveryUncertain, ActionEffect.Unverifiable, route, [], RefusalCode.DeliveryUncertain,
            $"The call did not complete ({reason ?? "no answer"}); the input may have landed. Read the target before sending anything else.");
}

// ---------------------------------------------------------------- accessibility

/// <summary>An opaque, backend-issued window handle (corroborated identity, not a raw HWND).</summary>
internal readonly record struct WindowId(string Value);

internal readonly record struct Rect(double X, double Y, double Width, double Height);

/// <param name="App">The application's name (the process image on Windows, the accessible application on Linux, the running application on macOS).</param>
/// <param name="Silent">Its application has stopped answering: the window is there, and nothing in it can be read. Not found out on macOS, where the windows of such an application are missing.</param>
internal sealed record WindowInfo(WindowId Id, int ProcessId, Evidence<string> Title, Evidence<Rect> Bounds, Evidence<bool> Focused, Evidence<string> App, bool Silent = false);

/// <summary>
/// The windows found. When an application does not answer, its windows are missing and
/// <see cref="Complete"/> is false: confirmed windows stay usable, but a missing window
/// proves nothing (it did not necessarily close).
/// </summary>
internal sealed record WindowInventory(IReadOnlyList<WindowInfo> Windows, bool Complete, IReadOnlyList<string> Issues);

/// <summary>
/// The identity evidence needed to find an element again before acting on it.
/// Values and bounds are never identity (lessons ledger E3).
/// </summary>
internal sealed record ElementIdentity(WindowId Window, string NativeId, IReadOnlyDictionary<string, string> Fields)
{
    /// <summary>
    /// A field set on an identity whose role and label no other element of the tree read had: only then may a backend accept,
    /// by them, an element its application rebuilt (accessibility-vocabulary.yaml resolution).
    /// </summary>
    public const string Unique = "unique";

    /// <summary>
    /// The window itself stands for whatever in it has the keyboard: its application gives no accessibility information, so
    /// no element in it can be named, found again or read back.
    /// </summary>
    public bool IsWindowOnly => NativeId == Window.Value;

    /// <summary>For an element others look like: the row it was seen in and that row's label. Kept by the tools; backends do not read it.</summary>
    public RowEvidence? Row { get; init; }

    /// <summary>
    /// One string per element, for refs and baselines: the window and the native id where the OS gives one (AT-SPI's
    /// object path, UIA's runtime id) or the backend can make one (AX: the retained element). Without one, every field the
    /// backend finds the element again by (index path, role, name, identifier) is the key.
    /// </summary>
    public string Key => NativeId.Length > 0
        ? Window.Value + "\u0001" + NativeId
        : Window.Value + "\u0002" + string.Join("\u0001", Fields.Where(f => f.Key != Unique).OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + "=" + f.Value));
}

/// <summary>A row by its identity and one label it held.</summary>
internal sealed record RowEvidence(ElementIdentity Row, string Label);

/// <summary>One element of an observed tree, in the canonical vocabulary, with its native facts kept for diagnostics.</summary>
internal sealed record ObservedNode(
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
    IReadOnlyDictionary<Property, Evidence<string>> Properties)
{
    /// <summary>
    /// Why this node's children are not all in the walk, and how many it has when known; null when they are. What is under
    /// it is unknown, not absent: the presentation marks it there.
    /// </summary>
    public WalkCut? Unwalked { get; init; }

    /// <summary>
    /// For one of several fields without a name, the words beside it, or empty when there are none
    /// (<c>projection.near_label</c>): read from the layout, so a hint,
    /// never evidence. Set above the backends, which leave it null.
    /// </summary>
    public string? Near { get; init; }

    /// <summary>Where one with <see cref="Near"/> is, as it is shown: pixels of the picture beside the answer, or of the screen.</summary>
    public string? Place { get; init; }
}

/// <summary>Where a walk did not descend, and why.</summary>
/// <param name="Kind">
/// <see cref="ClosedMenu"/> (a menu nobody opened: only its child count is read), <see cref="Virtualized"/> (a container
/// that manages its descendants, or a list read only to its bound), <see cref="Unreadable"/> (its children could not be
/// read), <see cref="MaxDepth"/> (the walk's depth limit).
/// </param>
/// <param name="Children">How many children it has, when the walk read the count.</param>
internal sealed record WalkCut(string Kind, int? Children, string Detail)
{
    public const string ClosedMenu = "closed_menu", Virtualized = "virtualized", Unreadable = "unreadable", MaxDepth = "max_depth", ClosedTab = "closed_tab";

    /// <summary>A deliberate skip, not something the walk failed to reach: the tree stays complete.</summary>
    public bool Deliberate => Kind == ClosedMenu;

    public override string ToString() => Children is { } n ? $"{Kind}: {n} children ({Detail})" : $"{Kind}: {Detail}";
}

/// <param name="Properties">Canonical properties to read for every node (each costs native reads; name, description and bounds are always read).</param>
/// <param name="MaxManagedChildren">
/// A container that manages its descendants (virtualized) is walked only when it reports at most this
/// many children; above it the walk stops there and the tree is incomplete.
/// </param>
/// <param name="Root">
/// Walk the subtree of this element instead of the whole window; depth and node limits count from it. A root that
/// cannot be found again gives an empty, incomplete tree with reason <see cref="TreeQuery.StaleRoot"/>: unknown, not empty.
/// </param>
/// <param name="NativeFacts">
/// Every raw native fact in <see cref="ObservedNode.NativeDetail"/> (captures and diagnostics). Without it only the actions or
/// patterns the presentation's rules ask about, and only on the elements they ask it of.
/// </param>
/// <param name="Flow">
/// The text of the document <paramref name="Root"/>, whole: its paragraphs in reading order right under it, those out of view
/// included, where the app hands out only the ones on the screen (spec <c>text.flow</c>). Incomplete when they cannot be had.
/// </param>
internal sealed record TreeQuery(int MaxNodes = 2000, int MaxDepth = 40, int MaxManagedChildren = VirtualizationInfo.MaxProbe, IReadOnlySet<Property>? Properties = null, ElementIdentity? Root = null, bool NativeFacts = false, bool Flow = false)
{
    /// <summary>The incomplete reason of a tree whose root is gone.</summary>
    public const string StaleRoot = "stale_element";
}

/// <summary>
/// A search for elements, inside the app where the OS offers it (UIA FindAll, AT-SPI Collection) and over a walk where it
/// does not (accessibility-vocabulary.yaml <c>search</c>). Every filter given must match.
/// </summary>
/// <param name="Name">Case-insensitive contains, or exact with <paramref name="NameExact"/>; exact matches rank first either way.</param>
/// <param name="Limit">At most this many matches are returned; <see cref="SearchResult.Total"/> counts them all.</param>
/// <param name="MaxNodes">The walk's node budget where the search runs over a walk.</param>
internal sealed record ElementSearch(
    ElementIdentity? Root = null,
    IReadOnlySet<Role>? Roles = null,
    string? Name = null,
    bool NameExact = false,
    IReadOnlySet<State>? States = null,
    int Limit = 20,
    int MaxNodes = 2000,
    IReadOnlySet<Property>? Properties = null);

/// <summary>
/// The elements a search found, best first. When <see cref="Complete"/> is false the search was cut short and
/// <see cref="Total"/> is a lower bound. <see cref="Route"/> says where it ran: <c>native</c> or <c>walk</c>.
/// </summary>
internal sealed record SearchResult(WindowId Window, IReadOnlyList<ObservedNode> Matches, int Total, bool Complete, string? IncompleteReason, string Route);

/// <summary>
/// An observed window tree. <see cref="Complete"/> is false when the walk was cut short;
/// missing nodes are then unknown, not absent (lessons ledger E4).
/// </summary>
internal sealed record ObservedTree(WindowId Window, IReadOnlyList<ObservedNode> Nodes, bool Complete, string? IncompleteReason);

/// <summary>A resolved live element; backends subclass it with their native handle.</summary>
internal abstract class LiveElement
{
    protected LiveElement(ElementIdentity identity) => Identity = identity;
    public ElementIdentity Identity { get; }
}

internal sealed record AccessibleActionRequest(AccessibleAction Action, string? Value = null);

/// <summary>What a backend can do on this machine, for the capability matrix and refusals.</summary>
internal sealed record BackendCapabilities(IReadOnlySet<AccessibleAction> Actions, IReadOnlySet<string> Notes);

/// <summary>
/// The accessibility lower layer for one OS (UI Automation, AT-SPI2 or AX).
/// Roles and states come from <see cref="RoleResolver"/> and <see cref="StateResolver"/>
/// over the generated rule tables; backends supply only native facts and actions.
/// </summary>
internal interface IAccessibilityBackend : IAsyncDisposable
{
    AccessibilityPlatform Platform { get; }

    BackendCapabilities Capabilities { get; }

    ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken cancellationToken = default);

    ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>Finds elements of a window, or of a subtree (<see cref="ElementSearch.Root"/>), through the OS's search where it has one.</summary>
    ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>The element that has keyboard focus now, with its window in its identity. Unknown when the platform cannot say.</summary>
    ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>
    /// The window's menu bar, as a root to walk (<see cref="TreeQuery.Root"/>). On macOS it is the application's, outside every
    /// window walk. Absent when the window has none.
    /// </summary>
    ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken cancellationToken = default);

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
    /// The cell at a table's row and column (0-based), through the generated cell_at steps: how a cell of a table that is
    /// never walked is named. Absent when the table has no such cell.
    /// </summary>
    ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs one text operation through the generated steps (<see cref="TextOperations.RunAsync"/>); offsets and lengths are
    /// code points, converted at the edge. A secure element answers Absent(<see cref="TextOperations.SecureReason"/>) and is
    /// never read. The shared paging, select-by-text and caret executors are in <see cref="TextOperations"/>.
    /// </summary>
    ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken cancellationToken = default);
}

/// <summary>A 0-based cell address.</summary>
internal readonly record struct TableCellAddress(int Row, int Column);

// ---------------------------------------------------------------- physical input

internal enum PointerButton
{
    Left,
    Right,
    Middle,
    Back,
    Forward,
}

/// <summary>A point in a named coordinate space; pointer input always names the capture it was planned on.</summary>
internal sealed record ScreenPoint(double X, double Y, string CaptureId);

/// <summary>One physical input request. The backend picks a route from the generated ladders.</summary>
internal abstract record InputRequest;

internal sealed record KeyChordInput(IReadOnlyList<Modifier> Modifiers, Key Key) : InputRequest
{
    /// <summary>
    /// The element the keys are meant for, when the caller knows it. A route that delivers to the focused control can
    /// fall back to it where nothing holds keyboard focus (a desktop that is never shown).
    /// </summary>
    public ElementIdentity? Field { get; init; }

    /// <summary>How often the key is tapped while the modifiers stay down.</summary>
    public int Taps { get; init; } = 1;
}

internal sealed record TextInput(string Text) : InputRequest
{
    /// <summary>The field the text is meant for, when the caller knows it (see <see cref="KeyChordInput.Field"/>).</summary>
    public ElementIdentity? Field { get; init; }

    /// <summary>The app was seen to have read all text sent before this: a route that holds text back for it need not.</summary>
    public bool CaughtUp { get; init; }
}

internal sealed record ClickInput(ScreenPoint Point, PointerButton Button = PointerButton.Left, int Count = 1, IReadOnlyList<Modifier>? Modifiers = null) : InputRequest;

internal sealed record ScrollInput(ScreenPoint Point, int NotchesX, int NotchesY, IReadOnlyList<Modifier>? Modifiers = null) : InputRequest;

/// <summary>Moves the pointer to a point and leaves it there, so hover menus and tooltips open (physical-vocabulary.yaml pointer.move).</summary>
internal sealed record HoverInput(ScreenPoint Point) : InputRequest;

internal sealed record DragInput(IReadOnlyList<ScreenPoint> Path, PointerButton Button = PointerButton.Left, TimeSpan? Duration = null, IReadOnlyList<Modifier>? Modifiers = null) : InputRequest;

/// <summary>
/// Physical input for one OS and session. Each request runs on the first applicable
/// route of the generated ladder whose <see cref="InputRoute.Effects"/> fit
/// the allowed effects passed to <see cref="SendAsync"/>; otherwise it is refused before anything is sent.
/// </summary>
internal interface IInputBackend : IAsyncDisposable
{
    /// <summary>The routes usable in this session (requirements already checked).</summary>
    IReadOnlyList<InputRoute> AvailableRoutes { get; }

    ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether keys and text sent to a window now, front or behind, land in <paramref name="field"/>: it, something in it or
    /// what holds it has the window's own keyboard focus, or a route delivers straight to it. Unknown when the system does not
    /// say. Sends nothing.
    /// </summary>
    ValueTask<Evidence<bool>> ReachesAsync(ElementIdentity field, Deadline deadline, CancellationToken cancellationToken = default);
}

// ---------------------------------------------------------------- capture

internal enum CaptureTargetKind
{
    Display,
    Window,
    Region,
}

/// <param name="Crop">A part of the target to keep, in native input coordinates (an element's bounds, a zoom): the frame is
/// cut to it before scaling, so its pixels are the target's own resolution. The capture's native bounds are the crop.</param>
internal sealed record CaptureTarget(CaptureTargetKind Kind, WindowId? Window = null, Rect? Region = null, string? DisplayId = null, Rect? Crop = null);

/// <summary>
/// A capture and the transform from its pixels to native input coordinates. Its
/// <see cref="CaptureId"/> is what coordinate input names (lessons ledger P8).
/// </summary>
internal sealed record CapturedImage(string CaptureId, string MediaType, ReadOnlyMemory<byte> Bytes, int Width, int Height, Rect NativeBounds, double ScaleX, double ScaleY, bool Quiescent, string? Route = null)
{
    /// <summary>
    /// The parts that look different from the last capture of the same window or display at the same place, in native
    /// coordinates; null when there was none to compare with.
    /// </summary>
    public IReadOnlyList<Rect>? Changed { get; init; }
}

/// <summary>
/// A capture's answer: the image, or why there is none as a refusal token (spec refusals: capture_blank,
/// capture_unavailable, identity_changed, window_minimized, stale_window, permission_missing) with the backend's detail.
/// </summary>
internal sealed record CaptureShot
{
    private CaptureShot(CapturedImage? image, RefusalCode? refusal, string? detail) => (Image, Refusal, Detail) = (image, refusal, detail);

    public CapturedImage? Image { get; }
    public RefusalCode? Refusal { get; }
    public string? Detail { get; }
    public bool Ok => Image is not null;

    public static CaptureShot Taken(CapturedImage image) => new(image ?? throw new ArgumentNullException(nameof(image)), null, null);
    public static CaptureShot Refused(RefusalCode refusal, string? detail = null) => new(null, refusal, detail);

    public override string ToString() => Ok ? $"Taken({Image!.CaptureId})" : $"Refused({RefusalInfo.Token(Refusal!.Value)}: {Detail})";
}

internal interface ICaptureBackend : IAsyncDisposable
{
    IReadOnlyList<InputRoute> AvailableRoutes { get; }

    /// <summary>Every capture's transform, by capture id: coordinate input maps through it (share it with the input backend).</summary>
    CaptureLedger Ledger { get; }

    /// <summary>Captures, with an identity check before and after; a change discards the bytes (identity_changed).</summary>
    ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken cancellationToken = default);
}
