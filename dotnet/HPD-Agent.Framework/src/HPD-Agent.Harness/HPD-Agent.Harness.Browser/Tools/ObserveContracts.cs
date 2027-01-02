using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>What <c>BrowserObserve</c> looks at. Nothing on the page changes.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
[JsonDerivedType(typeof(TreeLook), "tree")]
[JsonDerivedType(typeof(FindLook), "find")]
[JsonDerivedType(typeof(TextLook), "text")]
[JsonDerivedType(typeof(TableLook), "table")]
[JsonDerivedType(typeof(BehindLook), "behind")]
public abstract record BrowserLook
{
    [Description("The tab, e.g. \"t2\"; default the one last worked in. It is not switched to.")] public string? Tab { get; init; }
}

[AIFunctionAction("tree")]
[Description("The page, or a part of it in full, in sight or not. Of a single thing everything: its value, options, address, look, why it is refused.")]
public sealed record TreeLook : BrowserLook
{
    [Description("The part or the thing; default the page.")] public On? On { get; init; }
    [Description("How many levels; 1 without on is a table of contents.")] public int? MaxDepth { get; init; }
    [Description("Only what can be used.")] public bool Interactive { get; init; } = false;
    [Description("Only what is different since you last saw it.")] public bool Changes { get; init; } = false;
    [Description("The next of an earlier answer, to go on.")] public int? From { get; init; }
}

[AIFunctionAction("find")]
[Description("Where something is, in the whole page: each with its ref, the words around it and the heading it is under.")]
public sealed record FindLook : BrowserLook
{
    [Description("What to look for, by words.")] public On? On { get; init; }
    [Description("A regular expression the text has to fit, e.g. for prices.")] public string? Pattern { get; init; }
    [Description("At most how many, 1 to 100.")] public int Limit { get; init; } = 20;
    [Description("With the addresses of links.")] public bool Links { get; init; } = false;
}

[AIFunctionAction("text")]
[Description("The text to read, without refs, menus and adverts: an article, a mail, a manual.")]
public sealed record TextLook : BrowserLook
{
    [Description("The part; default the main one. A heading gives what is under it.")] public On? On { get; init; }
    [Description("The next of an earlier answer, to go on.")] public int? From { get; init; }
}

[AIFunctionAction("table")]
[Description("The rows that are there now, of a table or of anything that repeats. To scroll or page for more, use the collect step.")]
public sealed record TableLook : BrowserLook
{
    [Description("The table, the list, or any one item in it.")] public required On On { get; init; }
    [Description("Only these columns, by their headings.")] public IReadOnlyList<string>? Columns { get; init; }
    [Description("The next of an earlier answer, to go on.")] public int? From { get; init; }
    [Description("At most how many rows, 1 to 200.")] public int Limit { get; init; } = 50;
    [Description("With the addresses of links.")] public bool Links { get; init; } = false;
}

[AIFunctionAction("behind")]
[Description("What the page does not show, since the last step: requests that failed or are on their way, and downloads.")]
public sealed record BehindLook : BrowserLook;

/// <summary>One shape for all looks. Nothing found is an empty <see cref="Got"/>, and <see cref="Ok"/>.</summary>
public sealed record BrowserLookResult
{
    /// <summary>False when nothing could be read; <see cref="Error"/> says why.</summary>
    public required bool Ok { get; init; }
    public BrowserError? Error { get; init; }
    public PageState? Page { get; init; }
    /// <summary>The other open tabs.</summary>
    public IReadOnlyList<PageState>? Tabs { get; init; }
    /// <summary>What was asked for: a text for <c>tree</c> and <c>text</c>, <see cref="Match"/>es for <c>find</c>, <see cref="Rows"/> for <c>table</c>, <see cref="Note"/>s for <c>behind</c>.</summary>
    [AIJsonValue] public JsonElement? Got { get; init; }
    /// <summary>How many there are, or how long it is.</summary>
    public int? Total { get; init; }
    /// <summary>Where to go on, as <c>from</c>. Absent: that was the end.</summary>
    public int? Next { get; init; }
    /// <summary>What could not be read, and why. Absent: everything was.</summary>
    public IReadOnlyList<string>? Unread { get; init; }
    public IReadOnlyList<Note>? Notes { get; init; }
}

/// <summary>Something that was found.</summary>
/// <param name="Under">The heading it is under.</param>
/// <param name="Screen">Which screen of the page it is on.</param>
public sealed record Match(On On, string? Text, string? Under, double? Screen, string? Address);

/// <summary>Rows of a table, or of things that repeat.</summary>
/// <param name="Columns">Absent for things that repeat.</param>
/// <param name="Found">How many there are on the page, or were collected.</param>
/// <param name="Ended">For <c>collect</c>, why it ended: <c>nothing_more</c>, <c>limit</c>, <c>time</c> or <c>refused</c>.</param>
public sealed record Rows(IReadOnlyList<string>? Columns, [property: JsonPropertyName("rows")] IReadOnlyList<Row> All, int Found, string? Ended = null);

/// <param name="On">Absent when its page is gone.</param>
public sealed record Row(On? On, IReadOnlyList<string> Cells, string? Address = null);
