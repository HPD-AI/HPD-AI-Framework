using System.ComponentModel;
using System.Text.Json.Serialization;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>What <c>Observe</c> reads. Every action only reads: nothing on the desktop changes.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
[JsonDerivedType(typeof(ObserveWindows), "windows")]
[JsonDerivedType(typeof(ObserveTree), "tree")]
[JsonDerivedType(typeof(ObserveFind), "find")]
[JsonDerivedType(typeof(ObserveRead), "read")]
[JsonDerivedType(typeof(ObserveText), "text")]
[JsonDerivedType(typeof(ObserveTable), "table")]
[JsonDerivedType(typeof(ObserveWait), "wait")]
[JsonDerivedType(typeof(ObserveClipboard), "clipboard")]
public abstract record ObserveRequest;

/// <summary>The open windows, each with its ref.</summary>
[AIFunctionAction("windows")]
public sealed record ObserveWindows : ObserveRequest;

/// <summary>
/// A window's tree as an outline of refs, distilled: wrappers folded, closed menus and long runs summarized, each omission
/// counted with the read that shows it; narrowed to a subtree, a filter, a depth or a page; or only what changed.
/// </summary>
[AIFunctionAction("tree")]
public sealed record ObserveTree(
    [property: Description("Window ref from the windows action, e.g. \"w1\".")] string Window,
    [property: Description("Read only the subtree under this element ref (e.g. \"e12\"), or \"focused\" for the subtree of the element that has keyboard focus.")] string? Root = null,
    [property: Description("Keep only elements whose name, value or description contains this text (case-insensitive), with their ancestors for context.")] string? Query = null,
    [property: Description("Keep only interactive elements (buttons, fields, links, menu items, ...), with their ancestors.")] bool Interactive = false,
    [property: Description("Levels below the root to include, counting only meaningful ones (wrappers do not count); deeper parts are counted where they are cut. maxDepth 2 is an overview.")] int? MaxDepth = null,
    [property: Description("With root: start at this index of the root's children (as a summary marker's [tree root=e20 from=3] says).")] int? From = null,
    [property: Description("Default true. false shows the view without folds or summaries, for comparison; keep the default.")] bool Fold = true,
    [property: Description("Return only what changed since this session's last tree read of the same window with the same root and filters: added, changed and removed elements.")] bool Changes = false)
    : ObserveRequest;

/// <summary>Elements of a window that match, as structured rows.</summary>
[AIFunctionAction("find")]
public sealed record ObserveFind(
    [property: Description("Window ref, e.g. \"w1\".")] string Window,
    [property: Description("Role to match: button, textbox, checkbox, radio, combobox, link, menuitem, tab, listitem, treeitem, cell, slider, spinbutton, window, dialog, ...")] string? Role = null,
    [property: Description("Text the element's name contains (case-insensitive).")] string? Name = null,
    [property: Description("Text the name, value or description contains (case-insensitive).")] string? Text = null,
    [property: Description("A state the element must have: focused, checked, selected, expanded, collapsed, pressed, disabled, readonly, required, invalid, ...")] string? State = null,
    [property: Description("Most matches to return (default 20, at most 100). total counts every match among the elements read.")] int Limit = 20)
    : ObserveRequest;

/// <summary>Properties of one or more elements, read live.</summary>
[AIFunctionAction("read")]
public sealed record ObserveRead(
    [property: Description("Element refs, e.g. [\"e12\", \"e13\"]: everything you need in one call, at most 100.")] IReadOnlyList<string> Refs,
    [property: Description("Properties to read of each, e.g. [\"value\", \"states\", \"range\", \"url\"]. Default: name, value, description, bounds.")] IReadOnlyList<string>? Properties = null)
    : ObserveRequest;

/// <summary>One page of an element's text.</summary>
[AIFunctionAction("text")]
public sealed record ObserveText(
    [property: Description("Element ref of a text field, or of a document: then all its paragraphs, one line each. Shows how the text looks too.")] string Ref,
    [property: Description("Code-point offset to start at; the result gives the next one when there is more.")] int Start = 0)
    : ObserveRequest;

/// <summary>Part of a table, read without walking it.</summary>
[AIFunctionAction("table")]
public sealed record ObserveTable(
    [property: Description("Element ref of a table or grid.")] string Ref,
    [property: Description("cells (the text of a block of cells), cell_at, column_headers, row_headers, visible_rows, selected_rows or selected_block (row numbers only).")] string Operation,
    [property: Description("The cell for cell_at, the block's first for cells: its own name in a spreadsheet, e.g. \"A12\"; in any other table \"row,column\" from 0, e.g. \"3,1\".")] string? At = null,
    [property: Description("Rows in the block, for cells: 1 to 100, default 20.")] int? Rows = null,
    [property: Description("Columns in the block, for cells: 1 to 50, default 10. At most 1000 cells in all.")] int? Columns = null,
    [property: Description("For cells: also how they look (fill colour as highlight, bold, align, ...), at most 200 cells.")] bool Formatting = false)
    : ObserveRequest;

/// <summary>Waits, reading only, until a condition holds on two reads in a row (the same conditions as Act's wait step).</summary>
[AIFunctionAction("wait")]
public sealed record ObserveWait(
    [property: Description("The condition: exactly one of window, element, ref, text or settle.")] WaitCondition Until,
    [property: Description("Window ref that element and text conditions read, e.g. \"w1\".")] string? Window = null,
    [property: Description("How long to wait (default 5000, at most 60000).")] int? TimeoutMs = null)
    : ObserveRequest;

/// <summary>The clipboard's text, one page at a time (in the result's text). Refused unless the host allows clipboard_read.</summary>
[AIFunctionAction("clipboard")]
public sealed record ObserveClipboard(
    [property: Description("Code-point offset to start at; the result gives the next one when there is more.")] int Start = 0)
    : ObserveRequest;

/// <summary>
/// One shape for every <c>Observe</c> action, so a plan can refer to its fields. The action's part is set and the
/// others are absent. A value that could not be read is never shown as empty: its field name is listed in the
/// element's <c>unknown</c> instead.
/// </summary>
public sealed record ObserveResult
{
    /// <summary>False when nothing could be read; <see cref="Error"/> says why.</summary>
    public required bool Ok { get; init; }
    public ComputerError? Error { get; init; }

    /// <summary>The windows action: the windows found.</summary>
    public IReadOnlyList<WindowView>? Windows { get; init; }
    /// <summary>False when an application did not answer: its windows are missing, which does not mean closed.</summary>
    public bool? Complete { get; init; }
    public IReadOnlyList<string>? Issues { get; init; }

    /// <summary>The tree action.</summary>
    public TreeView? Tree { get; init; }

    /// <summary>The find action: the matches, at most the limit asked.</summary>
    public IReadOnlyList<ElementView>? Matches { get; init; }
    /// <summary>How many elements matched in all (more than <see cref="Matches"/> when the limit cut them).</summary>
    public int? Total { get; init; }

    /// <summary>The read action: each element asked for, in the order asked.</summary>
    public IReadOnlyList<ElementRead>? Read { get; init; }

    /// <summary>The text action.</summary>
    public TextView? Text { get; init; }

    /// <summary>The table action: the cells or headers read.</summary>
    public IReadOnlyList<string>? Cells { get; init; }

    /// <summary>For <c>table</c> cells: the block's rows, without the empty cells a row ends in and without long runs of empty rows.</summary>
    public IReadOnlyList<TableRowView>? Rows { get; init; }
    /// <summary>The table names its cells (A12): the numbers of <see cref="Rows"/> are the sheet's own, from 1.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Named { get; init; }

    /// <summary>For <c>table</c> cells with formatting: what most cells look like, and the cells that differ, each with its text.</summary>
    public string? Format { get; init; }
    public IReadOnlyList<FormattedParts>? Formatting { get; init; }

    /// <summary>For <c>table</c> cells: what the block does not show (empty rows left out, the table's end, a cell that could not be read).</summary>
    public string? Note { get; init; }

    /// <summary>The wait action.</summary>
    public WaitView? Wait { get; init; }

    internal static ObserveResult Fail(string code, string message, string? hint = null) =>
        new() { Ok = false, Error = new ComputerError(code, message, hint) };
}

/// <summary>Why a computer tool did nothing. <c>code</c> is stable; <c>message</c> and <c>hint</c> are for reading.</summary>
public sealed record ComputerError(string Code, string Message, string? Hint = null);

public sealed record RectView(double X, double Y, double Width, double Height);

/// <summary>A window. <c>unknown</c> lists the fields its application did not answer for.</summary>
public sealed record WindowView(string Ref, string? Title, int ProcessId, RectView? Bounds, bool? Focused, IReadOnlyList<string>? Unknown);

/// <summary>An element. <c>unknown</c> lists the fields that could not be read (never shown as empty).</summary>
public sealed record ElementView(
    string Ref,
    string Role,
    string? Name,
    string? Value,
    string? Description,
    IReadOnlyList<string> States,
    RectView? Bounds,
    string? Parent,
    int Depth,
    IReadOnlyList<string>? Unknown)
{
    /// <summary>For a field without a name: the words beside it, read from the layout.</summary>
    public string? Near { get; init; }
}

/// <summary>
/// A window's tree: an outline to read (a header, then one line per shown element: ref, role, name, states, value, and
/// markers such as <c>(closed: 12 items)</c>; marker lines <c>… 294 more listitem [tree root=e20 from=3]</c> stand for
/// elements not shown). Every omission is in <see cref="Omissions"/> with the read that shows it. With <c>changes</c>, the
/// outline and rows hold only what changed: <c>+</c> added, <c>~</c> changed, <c>-</c> removed. The counts, the rows and
/// the omissions are for the program that holds this object; the model gets the outline, which says the same.
/// </summary>
public sealed record TreeView
{
    public required string Window { get; init; }
    /// <summary>The root asked for (an element ref, or the focused element's ref), when the read was rooted.</summary>
    public string? Root { get; init; }
    /// <summary>False when the walk was cut short; elements it did not reach are unknown, not absent.</summary>
    public required bool Complete { get; init; }
    public string? IncompleteReason { get; init; }
    /// <summary>Elements the walk read. This and the counts below are in the outline's first line.</summary>
    [JsonIgnore] public int Walked { get; init; }
    /// <summary>Elements the root and filters selected (what changes compares).</summary>
    [JsonIgnore] public int Viewed { get; init; }
    /// <summary>Element lines in the outline and rows.</summary>
    [JsonIgnore] public int Shown { get; init; }
    /// <summary>Wrappers with nothing of their own, folded away (their children shown one level up).</summary>
    [JsonIgnore] public int Folded { get; init; }
    /// <summary>Elements the outline stands for without a line (summaries, closed menus, echo text, budget trims).</summary>
    [JsonIgnore] public int Omitted { get; init; }
    /// <summary>True only when the character budget trimmed something.</summary>
    public required bool Truncated { get; init; }
    public required string Outline { get; init; }
    /// <summary>The outline's elements as rows, for code (a middleware, a host): the model reads the outline, and a plan uses find.</summary>
    [JsonIgnore] public IReadOnlyList<ElementView> Elements { get; init; } = [];
    /// <summary>Each omission, for code: what it hid, where, and the read that shows it. The outline's markers say the same.</summary>
    [JsonIgnore] public IReadOnlyList<OmissionView> Omissions { get; init; } = [];
    /// <summary>With <c>changes</c>: what changed since the last read of the same view.</summary>
    public TreeChanges? Changes { get; init; }
    /// <summary>With <c>changes</c>: how many of them are more than the keyboard focus moving.</summary>
    internal int BeyondFocus { get; init; }

    /// <summary>With <c>changes</c>: refs of what is ticked, pressed or named otherwise now, where nobody can see it (an item of a closed menu).</summary>
    internal IReadOnlyList<string> TurnedOutOfSight { get; init; } = [];

    /// <summary>In an answer of changes: the keys of what came or has other words now.</summary>
    internal IReadOnlyList<string> Worked { get; init; } = [];
}

/// <summary>
/// What the outline left out at one place: <c>run</c>, <c>budget</c>, <c>depth</c>, <c>closed_menu</c>, <c>echo</c>,
/// <c>decorative</c>, <c>virtualized</c>, <c>not_walked</c> or <c>walk_stopped</c>; under which shown element; how many; and
/// the read that shows it.
/// </summary>
public sealed record OmissionView(string Kind, string At, int Count, string Detail, ObserveRequest Next);

/// <summary>
/// What changed since the last read of the same view, on real elements: refs of what was added, changed and removed.
/// <see cref="Baseline"/> is <c>none</c> when there was no earlier read (the whole tree is returned). <see cref="Form"/> is
/// <c>changes</c>, or <c>full</c> when so much changed that the whole outline came back. A removal is claimed only where
/// neither read was cut above it: <see cref="Removals"/> is <c>all</c>, <c>partial</c> (what is under
/// <see cref="UnknownUnder"/> is unknown) or <c>none</c> (a walk stopped early: a missing element proves nothing).
/// </summary>
public sealed record TreeChanges(string Baseline, string Form)
{
    // The sets are for code: the outline says the same to the model.
    [JsonIgnore] public IReadOnlyList<string> Added { get; init; } = [];
    [JsonIgnore] public IReadOnlyList<string> Changed { get; init; } = [];
    [JsonIgnore] public IReadOnlyList<string> Removed { get; init; } = [];
    [JsonIgnore] public string Removals { get; init; } = "none";
    [JsonIgnore] public IReadOnlyList<string> UnknownUnder { get; init; } = [];

    internal static TreeChanges NoBaseline { get; } = new("none", "full");
}

/// <summary>
/// One element of a read: the values read by property, the properties asked for that it does not have (<see cref="None"/>) and
/// those that could not be read, with why (<see cref="Unknown"/>); or why the element itself could not be read.
/// </summary>
public sealed record ElementRead(string Ref, IReadOnlyDictionary<string, string>? Values, ComputerError? Error = null)
{
    public IReadOnlyDictionary<string, string>? None { get; init; }
    public IReadOnlyDictionary<string, string>? Unknown { get; init; }
}

/// <summary>How a wait ended: satisfied or not (a timeout, or a settle that saw nothing change), with the ref of what matched.</summary>
public sealed record WaitView(bool Satisfied, string? Matched, string? Window, string Detail, int ElapsedMs, string? Note);

/// <summary>One row of a table block: its number (0-based, or a spreadsheet's own) and its cells' text from the block's first column on (null: could not be read).</summary>
public sealed record TableRowView(int Row, IReadOnlyList<string?> Cells);

/// <summary>A page of text, with the total length and where the next page starts (absent at the end).</summary>
public sealed record TextView(string Text, int Start, int Total, int? Next)
{
    /// <summary>What most of the page looks like (<c>font Arial, size 12</c>); absent when the app does not say.</summary>
    public string? Format { get; init; }
    /// <summary>How the rest looks (<c>bold</c>, <c>subscript</c>, <c>size 24</c>), each with the parts that look so.</summary>
    public IReadOnlyList<FormattedParts>? Formatting { get; init; }
}

/// <summary>What a formatting has beyond the usual one, and the parts of the text (or the cells, as <c>row,column "text"</c>) that have it, in order.</summary>
public sealed record FormattedParts(string Format, IReadOnlyList<string> Parts);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ObserveResult))]
[JsonSerializable(typeof(ComputerError))]
[JsonSerializable(typeof(TreeChanges))]
[JsonSerializable(typeof(OmissionView))]
[JsonSerializable(typeof(DesktopApp))]
[JsonSerializable(typeof(ActRequest))]
[JsonSerializable(typeof(ActResult))]
[JsonSerializable(typeof(CaptureRequest))]
[JsonSerializable(typeof(CaptureResult))]
internal sealed partial class ComputerToolHarnessJsonContext : JsonSerializerContext;
