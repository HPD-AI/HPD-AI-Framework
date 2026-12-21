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

/// <summary>A window's accessibility tree, as an outline of refs; narrowed to a subtree, a filter or what changed.</summary>
[AIFunctionAction("tree")]
public sealed record ObserveTree(
    [property: Description("Window ref from the windows action, e.g. \"w1\".")] string Window,
    [property: Description("Read only the subtree under this element ref (e.g. \"e12\"), or \"focused\" for the subtree of the element that has keyboard focus.")] string? Root = null,
    [property: Description("Keep only elements whose name, value or description contains this text (case-insensitive), with their ancestors for context.")] string? Query = null,
    [property: Description("Keep only interactive elements (buttons, fields, links, menu items, ...), with their ancestors.")] bool Interactive = false,
    [property: Description("Levels below the root to include (default all).")] int? MaxDepth = null,
    [property: Description("Most elements to return (default from settings, at most 2000). The outline is also cut at a character budget; both say so when they cut.")] int? MaxNodes = null,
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

/// <summary>Properties of one element, read live.</summary>
[AIFunctionAction("read")]
public sealed record ObserveRead(
    [property: Description("Element ref, e.g. \"e12\".")] string Ref,
    [property: Description("Properties to read, e.g. [\"value\", \"range\", \"url\"]. Default: name, value, description, bounds.")] IReadOnlyList<string>? Properties = null)
    : ObserveRequest;

/// <summary>One page of an element's text.</summary>
[AIFunctionAction("text")]
public sealed record ObserveText(
    [property: Description("Element ref of a text field or document.")] string Ref,
    [property: Description("Code-point offset to start at; the result gives the next one when there is more.")] int Start = 0)
    : ObserveRequest;

/// <summary>Part of a table, read without walking it.</summary>
[AIFunctionAction("table")]
public sealed record ObserveTable(
    [property: Description("Element ref of a table or grid.")] string Ref,
    [property: Description("cell_at, column_headers, row_headers, visible_rows or selected_rows.")] string Operation,
    [property: Description("0-based row; required for cell_at.")] int? Row = null,
    [property: Description("0-based column; required for cell_at.")] int? Column = null)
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

    /// <summary>The read action.</summary>
    public IReadOnlyList<PropertyView>? Properties { get; init; }

    /// <summary>The text action.</summary>
    public TextView? Text { get; init; }

    /// <summary>The table action: the cells or headers read.</summary>
    public IReadOnlyList<string>? Cells { get; init; }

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
    IReadOnlyList<string>? Unknown);

/// <summary>
/// A window's tree: an outline to read (one line per element: ref, role, name, states, value), and the same elements as
/// structured rows, which are stored aside (a content reference) when tool outputs are offloaded. With
/// <c>changes</c>, the outline and rows hold only what changed: <c>+</c> added, <c>~</c> changed, <c>-</c> removed.
/// </summary>
public sealed record TreeView
{
    public required string Window { get; init; }
    /// <summary>The root asked for (an element ref, or the focused element's ref), when the read was rooted.</summary>
    public string? Root { get; init; }
    /// <summary>False when the native walk was cut short; elements it did not reach are unknown, not absent.</summary>
    public required bool Complete { get; init; }
    public string? IncompleteReason { get; init; }
    /// <summary>Elements that matched the root and filters.</summary>
    public required int Count { get; init; }
    /// <summary>Elements in the outline and rows; fewer than <see cref="Count"/> when the node or character budget cut it.</summary>
    public required int Shown { get; init; }
    public bool Truncated { get; init; }
    public required string Outline { get; init; }
    [Offload]
    public required IReadOnlyList<ElementView> Elements { get; init; }
    /// <summary>With <c>changes</c>: what changed since the last read of the same view.</summary>
    public TreeChanges? Changes { get; init; }
}

/// <summary>
/// What changed since the last read of the same view. <see cref="Baseline"/> is <c>none</c> when there was no earlier
/// read to compare with (the whole tree is then returned). Removed elements are listed only when both reads were
/// complete and not cut; otherwise <see cref="RemovedKnown"/> is false and a missing element proves nothing.
/// </summary>
public sealed record TreeChanges(string Baseline, IReadOnlyList<string> Added, IReadOnlyList<string> Changed, IReadOnlyList<string> Removed, bool RemovedKnown);

/// <summary>A property read: <c>known</c> with its value, <c>absent</c> (the element has none) or <c>unknown</c> (the read failed).</summary>
public sealed record PropertyView(string Name, string Kind, string? Value, string? Reason);

/// <summary>How a wait ended: satisfied or not (a timeout, or a settle that saw nothing change), with the ref of what matched.</summary>
public sealed record WaitView(bool Satisfied, string? Matched, string? Window, string Detail, int ElapsedMs, string? Note);

/// <summary>A page of text, with the total length and where the next page starts (absent at the end).</summary>
public sealed record TextView(string Text, int Start, int Total, int? Next);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ObserveResult))]
[JsonSerializable(typeof(ComputerError))]
[JsonSerializable(typeof(TreeChanges))]
[JsonSerializable(typeof(DesktopApp))]
[JsonSerializable(typeof(ActRequest))]
[JsonSerializable(typeof(ActResult))]
internal sealed partial class ComputerToolHarnessJsonContext : JsonSerializerContext;
