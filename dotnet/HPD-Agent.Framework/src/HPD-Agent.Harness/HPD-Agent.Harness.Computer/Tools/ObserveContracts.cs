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
public abstract record ObserveRequest;

/// <summary>The open windows, each with its ref.</summary>
[AIFunctionAction("windows")]
public sealed record ObserveWindows : ObserveRequest;

/// <summary>A window's accessibility tree, as an outline of refs.</summary>
[AIFunctionAction("tree")]
public sealed record ObserveTree(
    [property: Description("Window ref from the windows action, e.g. \"w1\".")] string Window,
    [property: Description("Most elements to read (default from settings, at most 2000). A larger window is cut off and says so.")] int? MaxNodes = null)
    : ObserveRequest;

/// <summary>Elements of a window that match, as structured rows.</summary>
[AIFunctionAction("find")]
public sealed record ObserveFind(
    [property: Description("Window ref, e.g. \"w1\".")] string Window,
    [property: Description("Role to match, e.g. \"button\", \"textbox\", \"checkbox\".")] string? Role = null,
    [property: Description("Text the element's name contains (case-insensitive).")] string? Name = null,
    [property: Description("Text the name, value or description contains (case-insensitive).")] string? Text = null,
    [property: Description("A state the element must have, e.g. \"focused\", \"checked\", \"disabled\".")] string? State = null,
    [property: Description("Most matches to return (default 20, at most 100).")] int Limit = 20)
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
    [property: Description("0-based row, for cell_at.")] int Row = 0,
    [property: Description("0-based column, for cell_at.")] int Column = 0)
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
/// A window's tree: an outline to read (one line per element: ref, role, name, states, value), and the elements as
/// structured rows, which are stored aside (a content reference) when tool outputs are offloaded.
/// </summary>
public sealed record TreeView
{
    public required string Window { get; init; }
    /// <summary>False when the walk was cut short; elements it did not reach are unknown, not absent.</summary>
    public required bool Complete { get; init; }
    public string? IncompleteReason { get; init; }
    public required int Count { get; init; }
    public required string Outline { get; init; }
    [Offload]
    public required IReadOnlyList<ElementView> Elements { get; init; }
}

/// <summary>A property read: <c>known</c> with its value, <c>absent</c> (the element has none) or <c>unknown</c> (the read failed).</summary>
public sealed record PropertyView(string Name, string Kind, string? Value, string? Reason);

/// <summary>A page of text, with the total length and where the next page starts (absent at the end).</summary>
public sealed record TextView(string Text, int Start, int Total, int? Next);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ObserveResult))]
[JsonSerializable(typeof(ComputerError))]
internal sealed partial class ComputerToolHarnessJsonContext : JsonSerializerContext;
