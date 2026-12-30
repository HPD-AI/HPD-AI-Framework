using HPD.Agent.ToolHarness.Computer.Vocabulary;
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What <c>Act</c> runs: a straight line of steps under one input lock, each proven by a read-back, stopping at the first
/// step whose outcome the next one cannot build on (Act.Proposal.md section 3). Conditions, loops and data passed between
/// steps are a plan's job, around Act calls.
/// </summary>
public sealed record ActRequest
{
    [Description("Window ref the batch starts in (e.g. \"w1\"). Steps without a target (keys, type without target) go to it and queries search it. Omit to start in the window you last read, captured or acted in.")]
    public string? Window { get; init; }

    [Description("One or more steps, run in order.")]
    public required IReadOnlyList<ActStep> Steps { get; init; }

    [Description("Return what changed in each window the batch touched, against how it was last seen (default true). False skips the extra reads.")]
    public bool Changes { get; init; } = true;
}

/// <summary>One step, chosen by its <c>step</c> kind.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "step")]
[JsonDerivedType(typeof(ActPress), "press")]
[JsonDerivedType(typeof(ActShowMenu), "showMenu")]
[JsonDerivedType(typeof(ActConfirm), "confirm")]
[JsonDerivedType(typeof(ActCancel), "cancel")]
[JsonDerivedType(typeof(ActToggle), "toggle")]
[JsonDerivedType(typeof(ActCheck), "check")]
[JsonDerivedType(typeof(ActUncheck), "uncheck")]
[JsonDerivedType(typeof(ActExpand), "expand")]
[JsonDerivedType(typeof(ActCollapse), "collapse")]
[JsonDerivedType(typeof(ActSelect), "select")]
[JsonDerivedType(typeof(ActFocus), "focus")]
[JsonDerivedType(typeof(ActSetValue), "setValue")]
[JsonDerivedType(typeof(ActIncrement), "increment")]
[JsonDerivedType(typeof(ActDecrement), "decrement")]
[JsonDerivedType(typeof(ActScroll), "scroll")]
[JsonDerivedType(typeof(ActScrollIntoView), "scrollIntoView")]
[JsonDerivedType(typeof(ActType), "type")]
[JsonDerivedType(typeof(ActSelectText), "selectText")]
[JsonDerivedType(typeof(ActSelectRange), "selectRange")]
[JsonDerivedType(typeof(ActSetCaret), "setCaret")]
[JsonDerivedType(typeof(ActKeys), "keys")]
[JsonDerivedType(typeof(ActMenu), "menu")]
[JsonDerivedType(typeof(ActClick), "click")]
[JsonDerivedType(typeof(ActScrollAt), "scrollAt")]
[JsonDerivedType(typeof(ActDrag), "drag")]
[JsonDerivedType(typeof(ActHover), "hover")]
[JsonDerivedType(typeof(ActActivate), "activate")]
[JsonDerivedType(typeof(ActMinimize), "minimize")]
[JsonDerivedType(typeof(ActMaximize), "maximize")]
[JsonDerivedType(typeof(ActRestore), "restore")]
[JsonDerivedType(typeof(ActClose), "close")]
[JsonDerivedType(typeof(ActPlace), "place")]
[JsonDerivedType(typeof(ActOpen), "open")]
[JsonDerivedType(typeof(ActSetClipboard), "setClipboard")]
[JsonDerivedType(typeof(ActWait), "wait")]
public abstract record ActStep;

/// <summary>A live query: resolved when its step runs, waiting up to 3 s for a match to appear.</summary>
public sealed record ActQuery
{
    [Description("Role: button, textbox, checkbox, radio, combobox, link, menuitem, tab, listitem, treeitem, cell, slider, ...")]
    public string? Role { get; init; }
    [Description("The element's name. An exact match (case-insensitive) beats one that only contains it.")]
    public string? Name { get; init; }
    [Description("Text the name, value or description contains (case-insensitive).")]
    public string? Text { get; init; }
    [Description("A state the element must have: focused, checked, selected, expanded, disabled, ...")]
    public string? State { get; init; }
    [Description("Which match, 0-based. Without it several matches are refused, with the candidates.")]
    public int? Nth { get; init; }
    [Description("Window ref to search; default the batch's current window.")]
    public string? Window { get; init; }
}

/// <summary>A cell of a table, by its place: a table's cells have no refs of their own in the outline.</summary>
public sealed record ActCell
{
    [Description("Element ref of the table or grid, e.g. \"e33\".")] public required string Table { get; init; }
    [Description("The cell's own name in a spreadsheet, e.g. \"A12\"; in any other table \"row,column\" from 0, e.g. \"3,1\".")] public required string At { get; init; }

    /// <summary>The place <see cref="At"/> says; checked before the batch.</summary>
    [JsonIgnore] internal TableCellAddress Place => CellNames.TryParsePlace(At, out var at, out _) ? at : new(-1, -1);
}

/// <summary>A step aimed at one element: a ref from Observe, a live query, or a table's cell.</summary>
public abstract record ActElementStep : ActStep
{
    [Description("Element ref, e.g. \"e12\".")]
    public string? Target { get; init; }
    [Description("A live query instead of a ref.")]
    public ActQuery? Find { get; init; }
    [Description("A table's cell instead of a ref, e.g. to select, focus or type into a spreadsheet's cell.")]
    public ActCell? Cell { get; init; }

    /// <summary>Whether the step names an element at all.</summary>
    internal bool IsAimed() => Target is not null || Find is not null || Cell is not null;
}

/// <summary>A step that can go without an element: then it is for a window.</summary>
public abstract record ActFreeStep : ActElementStep
{
    [Description("Window ref, when no element is given; default the batch's current window.")]
    public string? Window { get; init; }
}

[Description("Presses (invokes) the element, or with keys a key.")]
public sealed record ActPress : ActFreeStep
{
    [Description("Keys to press, as in the keys step.")] public string? Keys { get; init; }
}

[Description("Opens the element's context menu; for a menu, the menu itself.")] public sealed record ActShowMenu : ActElementStep;
[Description("The element's default (OK) action.")] public sealed record ActConfirm : ActElementStep;
[Description("The element's cancel action.")] public sealed record ActCancel : ActElementStep;
[Description("Flips a checkbox or toggle button.")] public sealed record ActToggle : ActElementStep;
[Description("Makes the element checked; nothing is sent when it already is.")] public sealed record ActCheck : ActElementStep;
[Description("Makes the element unchecked; nothing is sent when it already is.")] public sealed record ActUncheck : ActElementStep;
[Description("Expands a tree item, combobox or disclosure.")] public sealed record ActExpand : ActElementStep;
[Description("Collapses a tree item, combobox or disclosure.")] public sealed record ActCollapse : ActElementStep;
[Description("Selects a list item, tab, row or option; or, on the dropdown or list itself, the option you name.")]
public sealed record ActSelect : ActElementStep
{
    [Description("The option's name, when the target is the dropdown or list that holds it.")] public string? Option { get; init; }
}

[Description("Gives the element keyboard focus.")] public sealed record ActFocus : ActElementStep;
[Description("Steps a slider or spin button up.")] public sealed record ActIncrement : ActElementStep;
[Description("Steps a slider or spin button down.")] public sealed record ActDecrement : ActElementStep;
[Description("Scrolls the element's parents until it is in view.")] public sealed record ActScrollIntoView : ActElementStep;

[Description("Sets the element's value: text, a slider, a number; a date or time field as 2027-03-14, 14:30 or 2027-03-14T14:30.")]
public sealed record ActSetValue : ActElementStep
{
    [Description("The value to set.")] public required string Value { get; init; }
}

[Description("Scrolls a scrollable element by pages.")]
public sealed record ActScroll : ActElementStep
{
    [Description("up, down, left or right.")] public required string Direction { get; init; }
    [Description("Pages to scroll, 1 to 20 (default 1).")] public int Amount { get; init; } = 1;
}

[Description("Types text, read back from the field.")]
public sealed record ActType : ActFreeStep
{
    [Description("The text to type.")] public required string Text { get; init; }
    [Description("insert (at the caret; default) or replace (the field's whole content).")] public string? Mode { get; init; }
}

[Description("Selects a unique piece of the element's text.")]
public sealed record ActSelectText : ActElementStep
{
    [Description("The text to select; it must occur once.")] public required string Text { get; init; }
}

/// <summary>Where a range ends.</summary>
public sealed record ActRangeEnd
{
    [Description("Element ref of the last row, paragraph or item.")] public string? Target { get; init; }
    [Description("The last cell, in the same table.")] public ActCell? Cell { get; init; }
    [Description("In text: the words the selection ends after; default the element's end.")] public string? Text { get; init; }
}

[Description("Selects from the target to another element of the same window: a block of a spreadsheet's cells (cell and to.cell are its corners), rows of a list, or text across paragraphs.")]
public sealed record ActSelectRange : ActElementStep
{
    [Description("The last element, selected too.")] public required ActRangeEnd To { get; init; }
    [Description("In text: the words the selection starts with; default the element's start.")] public string? Text { get; init; }
}

[Description("Puts the caret at a code-point offset of the element's text.")]
public sealed record ActSetCaret : ActElementStep
{
    [Description("Code-point offset, 0 for the start.")] public required int Offset { get; init; }
}

[Description("Sends one key chord, e.g. \"ctrl+s\", \"enter\", \"primary+shift+z\" (primary is Command on macOS, Ctrl elsewhere).")]
public sealed record ActKeys : ActFreeStep
{
    [Description("The chord: modifiers and one key joined by +.")] public required string Keys { get; init; }
}

[Description("Runs a menu command by its labels, e.g. [\"File\", \"Export\", \"PDF…\"]: the current window's menu bar, or with a target the element's context menu. An ellipsis at the end may be left out. A missing, ambiguous or disabled label runs nothing.")]
public sealed record ActMenu : ActFreeStep
{
    [Description("1 to 8 labels, from the menu bar (or the context menu) down.")] public required IReadOnlyList<string> Path { get; init; }
}

/// <summary>A point planned on a capture.</summary>
public sealed record ActPoint
{
    [Description("The capture id the point was read from, e.g. \"cap-7f3a12-4\".")] public required string Capture { get; init; }
    [Description("In that image's pixels, from its left edge.")] public required double X { get; init; }
    [Description("In that image's pixels, from its top edge.")] public required double Y { get; init; }
}

[Description("Clicks an element with the pointer: a double or right click, a click with a key held, on words in a text, or what press does not do. Without a ref: a point of a capture.")]
public sealed record ActClick : ActElementStep
{
    [Description("Words in the element to click, instead of its middle; they must occur once.")] public string? Text { get; init; }
    [Description("A point instead of an element.")] public ActPoint? At { get; init; }
    [Description("left (default), right, middle, back or forward.")] public string? Button { get; init; }
    [Description("1 to 3 (default 1): 2 opens an item or selects a word, 3 selects a line.")] public int Count { get; init; } = 1;
    [Description("Modifiers held during the click, e.g. [\"shift\"].")] public IReadOnlyList<string>? Modifiers { get; init; }
}

[Description("Scrolls with the wheel over an element or a point of a capture.")]
public sealed record ActScrollAt : ActElementStep
{
    [Description("A point instead of an element.")] public ActPoint? At { get; init; }
    [Description("Horizontal notches (at most 50 either way).")] public int Dx { get; init; } = 0;
    [Description("Vertical notches, positive down (at most 50 either way).")] public int Dy { get; init; } = 0;
    [Description("Modifiers held while scrolling, e.g. [\"ctrl\"] to zoom.")] public IReadOnlyList<string>? Modifiers { get; init; }
}

/// <summary>Where a drag from an element ends: on another element, or this far away.</summary>
public sealed record ActDragEnd
{
    [Description("Element ref to drop on.")] public string? Target { get; init; }
    [Description("A table's cell to drop on.")] public ActCell? Cell { get; init; }
    [Description("Without an element: pixels to the right (negative: left).")] public int Dx { get; init; } = 0;
    [Description("Without an element: pixels down (negative: up).")] public int Dy { get; init; } = 0;
}

[Description("Drags an element onto another or by a distance (target and to), or along points of one capture (path).")]
public sealed record ActDrag : ActElementStep
{
    [Description("Where it is dropped, in the same window.")] public ActDragEnd? To { get; init; }
    [Description("Instead of target and to: 2 or more points of one capture, from the press to the release.")] public IReadOnlyList<ActPoint>? Path { get; init; }
    [Description("left (default), right, middle, back or forward.")] public string? Button { get; init; }
    [Description("How long the drag takes (default 300 ms).")] public int? DurationMs { get; init; }
    [Description("Modifiers held from the press to the release, e.g. [\"ctrl\"] to copy.")] public IReadOnlyList<string>? Modifiers { get; init; }
}

[Description("Moves the pointer over an element or a point of a capture and leaves it there.")]
public sealed record ActHover : ActElementStep
{
    [Description("A point instead of an element.")] public ActPoint? At { get; init; }
}

/// <summary>A step aimed at a window.</summary>
public abstract record ActWindowStep : ActStep
{
    [Description("Window ref; default the batch's current window.")] public string? Window { get; init; }
}

[Description("Brings the window to the front, not minimized.")] public sealed record ActActivate : ActWindowStep;
[Description("Minimizes the window.")] public sealed record ActMinimize : ActWindowStep;
[Description("Maximizes the window.")] public sealed record ActMaximize : ActWindowStep;
[Description("Restores the window from minimized or maximized.")] public sealed record ActRestore : ActWindowStep;
[Description("Asks the window to close; never kills it. A save prompt is reported as close_pending.")] public sealed record ActClose : ActWindowStep;

[Description("Moves and resizes the window's visible frame.")]
public sealed record ActPlace : ActWindowStep
{
    public required double X { get; init; }
    public required double Y { get; init; }
    public required double Width { get; init; }
    public required double Height { get; init; }
}

[Description("Opens an app the host declared, by name, and waits for its window.")]
public sealed record ActOpen : ActStep
{
    [Description("The declared app's name.")] public required string App { get; init; }
}

[Description("Puts text on the clipboard (paste it with keys primary+v).")]
public sealed record ActSetClipboard : ActStep
{
    public required string Text { get; init; }
}

[Description("Waits until a condition holds on two reads in a row.")]
public sealed record ActWait : ActStep
{
    [Description("The condition: exactly one of window, element, ref, text or settle.")] public required WaitCondition Until { get; init; }
    [Description("How long to wait (default 5000; the whole call has 60 s).")] public int? TimeoutMs { get; init; }
}

/// <summary>What a wait waits for: exactly one condition.</summary>
public sealed record WaitCondition
{
    [Description("A window with this title exists (or, with gone, no longer does).")] public WaitWindow? Window { get; init; }
    [Description("An element matching the query exists (or, with gone, no longer does).")] public WaitElement? Element { get; init; }
    [Description("An element has (or lacks) a state, or its value contains text.")] public WaitRef? Ref { get; init; }
    [Description("The window shows this text in some element's name, value or description (or no longer does).")] public WaitText? Text { get; init; }
    [Description("The UI changed after the previous step, then stayed quiet for 400 ms. Fails when nothing changed.")] public bool Settle { get; init; } = false;
    [Description("As beside until.")] public int? TimeoutMs { get; init; }
}

public sealed record WaitWindow
{
    [Description("Text the title contains (case-insensitive).")] public required string TitleContains { get; init; }
    [Description("Wait for it to be gone instead.")] public bool Gone { get; init; } = false;
}

public sealed record WaitElement
{
    public required ActQuery Find { get; init; }
    public bool Gone { get; init; } = false;
}

public sealed record WaitRef
{
    [Description("Element ref, e.g. \"e12\".")] public required string Ref { get; init; }
    [Description("A state the element must have (or lack, with absent): checked, expanded, disabled, focused, ...")] public string? State { get; init; }
    [Description("Wait for the state to be absent instead.")] public bool Absent { get; init; } = false;
    [Description("Text the element's value contains.")] public string? ValueContains { get; init; }
}

public sealed record WaitText
{
    public required string Contains { get; init; }
    public bool Gone { get; init; } = false;
}

/// <summary>
/// One shape for every Act result, so a plan can branch on any field (Act.Proposal.md section 6). <c>ok</c> is true only
/// when every step ran and none stopped the batch.
/// </summary>
public sealed record ActResult
{
    public required bool Ok { get; init; }
    /// <summary>Steps that ran to an outcome that let the batch continue.</summary>
    public required int Completed { get; init; }
    public required int Total { get; init; }
    /// <summary>The index of the step that stopped the batch (or failed validation).</summary>
    public int? StoppedAt { get; init; }
    public required int NotAttempted { get; init; }
    /// <summary>Whether anything was sent at all.</summary>
    public required bool InputEmitted { get; init; }
    public required IReadOnlyList<ActStepResult> Steps { get; init; }
    /// <summary>Why the batch did not run (validation, no session, the lock): nothing was sent.</summary>
    public ComputerError? Error { get; init; }
    public ActWindows? Windows { get; init; }
    /// <summary>Menus, popovers, sheets and alerts that appeared inside the touched windows, for code: they are in <see cref="Changes"/> too.</summary>
    [JsonIgnore] public IReadOnlyList<ElementView>? Surfaces { get; init; }
    /// <summary>Per touched window, what changed against the tree last read.</summary>
    public IReadOnlyList<WindowChanges>? Changes { get; init; }
    /// <summary>Text whose formatting changed: the element, the part, and what it has now (<c>subscript</c>, <c>not bold</c>).</summary>
    public IReadOnlyList<FormatChange>? Formatting { get; init; }
    /// <summary>How things stand where the keyboard is, once the batch is done.</summary>
    public NowView? Now { get; init; }
    /// <summary>
    /// With automatic views: where the batch left things, without being asked. The window worked in, ranked by what was worked
    /// on, the cells around that, the windows worked in before in short, and the names of the others.
    /// </summary>
    public string? View { get; init; }
    /// <summary>The picture that comes with it, when text does not say enough: its capture id, window and size.</summary>
    public string? Screenshot { get; init; }
    [JsonIgnore] public CaptureResult? Picture { get; init; }
    /// <summary>On a stop: one safe read to run next. Never an action.</summary>
    public ActNext? Next { get; init; }
    /// <summary>The stored result of this same call; nothing was sent this time.</summary>
    public bool? Replayed { get; init; }
}

/// <summary>How one step ended. <c>Retry</c> is <c>safe</c> only when nothing was sent.</summary>
public sealed record ActStepResult
{
    public required int Index { get; init; }
    public required string Step { get; init; }
    /// <summary>The element ref acted on (a query's match gets one).</summary>
    public string? Target { get; init; }
    /// <summary>For a step on a table's cell: its row, column and the text it had, so that a wrong cell shows.</summary>
    public string? Cell { get; init; }
    /// <summary>The window ref acted in, or a wait's matched window.</summary>
    public string? Window { get; init; }
    /// <summary>How the input was sent, for code: <see cref="Effect"/> and <see cref="Error"/> say what came of it.</summary>
    [JsonIgnore] public string Delivery { get; init; } = "";
    public required string Effect { get; init; }
    /// <summary>For a step with an error.</summary>
    public string? Retry { get; init; }
    /// <summary>The native route taken, for code.</summary>
    [JsonIgnore] public string? Route { get; init; }
    public IReadOnlyList<EvidenceView>? Evidence { get; init; }
    public TypingView? Typing { get; init; }
    public string? Committed { get; init; }
    /// <summary>A satisfied wait: the ref of what matched.</summary>
    public string? Matched { get; init; }
    public string? Warning { get; init; }
    public ComputerError? Error { get; init; }
}

public sealed record EvidenceView(string Kind, string Detail);

/// <summary>What a typing read-back found; <c>arrived</c> and <c>of</c> count code points.</summary>
public sealed record TypingView(string Outcome, int? Arrived, int? Of);

/// <param name="NotAnswering">The windows whose app has stopped answering, and what that means. Said each time while it lasts.</param>
public sealed record ActWindows(IReadOnlyList<string> Opened, IReadOnlyList<string> Closed, string? Focused, bool ClosedKnown, string? NotAnswering = null);

/// <summary>What changed in one window since its tree was last read: the outline (<c>+</c> added, <c>~</c> changed, <c>-</c> removed) and the sets. For a window the batch opened, its whole outline (baseline none).</summary>
public sealed record WindowChanges(string Window, string Outline, [property: JsonIgnore] TreeChanges Changes, bool Truncated);

/// <summary>A part of a text that looks different after the batch, and how.</summary>
public sealed record FormatChange(string Ref, string Text, string Now);

/// <summary>A read to run next: the function and its request.</summary>
public sealed record ActNext(string Call, ObserveRequest Request);
