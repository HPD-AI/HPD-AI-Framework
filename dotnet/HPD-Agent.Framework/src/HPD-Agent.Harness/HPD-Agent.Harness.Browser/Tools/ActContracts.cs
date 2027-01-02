using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>
/// One step of <c>BrowserAct</c>. These are all there are, and each has one way of being written: a new need first asks what is wrong with what is here
/// (the contract's rules are in "Browser Harness/HPD_BROWSER_CONTRACT.md" of the internal docs).
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "step")]
[JsonDerivedType(typeof(NavigateStep), "navigate")]
[JsonDerivedType(typeof(ClickStep), "click")]
[JsonDerivedType(typeof(FillStep), "fill")]
[JsonDerivedType(typeof(TypeStep), "type")]
[JsonDerivedType(typeof(HoverStep), "hover")]
[JsonDerivedType(typeof(DragStep), "drag")]
[JsonDerivedType(typeof(ScrollStep), "scroll")]
[JsonDerivedType(typeof(WaitStep), "wait")]
[JsonDerivedType(typeof(CollectStep), "collect")]
[JsonDerivedType(typeof(CloseTabStep), "closeTab")]
[JsonDerivedType(typeof(AnswerDialogStep), "answerDialog")]
[JsonDerivedType(typeof(HandOverStep), "handOver")]
[JsonDerivedType(typeof(ScriptStep), "script")]
[JsonDerivedType(typeof(RawStep), "send")]
public abstract record BrowserStep
{
    [Description("The tab, e.g. \"t2\"; default the one of the step before.")] public string? Tab { get; init; }
}

[Description("Opens an address, or goes back, forward or loads anew. With tab \"new\" in a new tab.")]
public sealed record NavigateStep : BrowserStep
{
    [Description("A whole address (https://...), or back, forward or reload. Left out with size, the page stays as it is.")] public string? To { get; init; }
    [Description("The page's size from now on, e.g. a phone's.")] public PageSize? Size { get; init; }
    [Description("Which browser, for a new tab, when there are several.")] public string? Browser { get; init; }
}

/// <summary>How large a page is shown.</summary>
public sealed record PageSize
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    [Description("As a phone: touch, and the phone's layout.")] public bool Phone { get; init; } = false;
}

[Description("Clicks something. Refused when it is covered, disabled or not what it was.")]
public sealed record ClickStep : BrowserStep
{
    public required On On { get; init; }
    [Description("left (default), right or middle.")] public string? Button { get; init; }
    [Description("2 for a double click.")] public int Count { get; init; } = 1;
    [Description("Keys held meanwhile, e.g. [\"shift\"].")] public IReadOnlyList<string>? Modifiers { get; init; }
}

[Description("Says what the fields of a form shall hold: text, a choice, a tick, a date, a file, a secret. It does not send the form.")]
public sealed record FillStep : BrowserStep
{
    [Description("In the order to be filled in.")] public required IReadOnlyList<FormField> Fields { get; init; }
    [Description("The form or the part they are in, when the page has several alike.")] public On? In { get; init; }
}

/// <summary>A field and what it shall hold. Which member is there says what kind of field it is.</summary>
[AIKeyedUnion]
[JsonDerivedType(typeof(ValueField))]
[JsonDerivedType(typeof(CheckedField))]
[JsonDerivedType(typeof(ChosenField))]
[JsonDerivedType(typeof(FilesField))]
[JsonDerivedType(typeof(SecretField))]
public abstract record FormField
{
    [Description("The field, e.g. {\"name\": \"Email\"}.")] public required On On { get; init; }
}

public sealed record ValueField : FormField
{
    [AIUnionKey, Description("Text, a number, the words of a choice, or a date as 2027-03-14; \"\" clears. Takes the place of what is there.")] public required string Value { get; init; }
}

public sealed record CheckedField : FormField
{
    [AIUnionKey, Description("For a checkbox, a switch or a radio button.")] public required bool Checked { get; init; }
}

public sealed record ChosenField : FormField
{
    [AIUnionKey, Description("For a list that takes several: all that shall be chosen.")] public required IReadOnlyList<string> Values { get; init; }
}

public sealed record FilesField : FormField
{
    [AIUnionKey, Description("Paths of files, for a file field or the button that asks for one.")] public required IReadOnlyList<string> Files { get; init; }
}

public sealed record SecretField : FormField
{
    [AIUnionKey, Description("The name of a secret, e.g. \"shop\". You never see its value.")] public required string Secret { get; init; }
}

[Description("Presses keys: text, keys, or both, the text first. With on, after what is there, or in its place with replace. To say what fields shall hold, use fill; to search or to write a message, this.")]
public sealed record TypeStep : BrowserStep
{
    [Description("A new line in it is a new line, and sends nothing: for that, keys.")] public string? Text { get; init; }
    [Description("One chord, e.g. \"enter\", \"escape\", \"primary+a\" (primary is Command on a Mac, Ctrl elsewhere).")] public string? Keys { get; init; }
    [Description("Where; default what has the keyboard.")] public On? On { get; init; }
    [Description("The text takes the place of what the field holds.")] public bool Replace { get; init; } = false;
}

[Description("Puts the pointer over something and leaves it there, e.g. to open a menu.")]
public sealed record HoverStep : BrowserStep
{
    public required On On { get; init; }
}

[Description("Drags one thing onto another, or chooses words from the first to the last.")]
public sealed record DragStep : BrowserStep
{
    public required On On { get; init; }
    [Description("Where to. When on is a point of a picture, one of the same picture.")] public required On To { get; init; }
    [Description("Keys held meanwhile, e.g. [\"alt\"].")] public IReadOnlyList<string>? Modifiers { get; init; }
}

[Description("Scrolls to something, or by screens. Steps scroll to what they are for by themselves.")]
public sealed record ScrollStep : BrowserStep
{
    [Description("What to bring into sight.")] public On? To { get; init; }
    [Description("Screens down, e.g. 1 or -2.")] public double? Down { get; init; }
    [Description("Screens to the right.")] public double? Right { get; init; }
    [Description("The box that scrolls, or a point of a picture, e.g. of a map; default the page.")] public On? On { get; init; }
    [Description("Keys held meanwhile: [\"ctrl\"] zooms a map.")] public IReadOnlyList<string>? Modifiers { get; init; }
}

[Description("Waits for something to be there, or an address; with neither, until the page has changed and stands still. Seldom needed: every step waits for what it set off.")]
public sealed record WaitStep : BrowserStep
{
    public On? On { get; init; }
    [Description("Wait until nothing fits any more.")] public bool Gone { get; init; } = false;
    [Description("A part of the tab's address.")] public string? Address { get; init; }
    [Description("Default 5000, at most 60000.")] public int? TimeoutMs { get; init; }
}

[Description("Gets all rows of a list in one step, also when more come by scrolling or on other pages. Do not scroll first.")]
public sealed record CollectStep : BrowserStep
{
    [Description("The list, the table, or any one item in it.")] public required On On { get; init; }
    [Description("What brings the next ones, e.g. the \"Next\" button; default scrolling.")] public On? More { get; init; }
    [Description("How many rows at most; default 200.")] public int Limit { get; init; } = 200;
    [Description("With the addresses of links.")] public bool Links { get; init; } = false;
    [Description("The next of an earlier answer, to go on.")] public int? From { get; init; }
}

[Description("Closes the tab.")]
public sealed record CloseTabStep : BrowserStep;

[Description("Answers a question the page asks in a window of the browser's. Nothing else can be done until then.")]
public sealed record AnswerDialogStep : BrowserStep
{
    public required bool Accept { get; init; }
    [Description("What to write, if it asks for something.")] public string? Text { get; init; }
}

[Description("Gives the page to the person: for a captcha, a code from their phone, a payment, or a choice that is theirs. Goes on when they are done.")]
public sealed record HandOverStep : BrowserStep
{
    [Description("What they are to do, and why.")] public required string Why { get; init; }
}

[Description("Runs JavaScript in the page and gives its value. Only where the settings allow scripts, else it is refused.")]
public sealed record ScriptStep : BrowserStep
{
    [Description("await and return are allowed at the top.")] public required string Code { get; init; }
    [Description("A thing the code gets as it, e.g. it.value. With a frame it runs in there.")] public On? On { get; init; }
}

[Description("Sends one command of the browser's own protocol (CDP for Chrome and Edge, WebDriver BiDi for Firefox), for what no step does. Nothing is checked on the page. \"$b7.x\" and \"$b7.y\" are the middle of b7, \"$b7.node\" its handle.")]
public sealed record RawStep : BrowserStep
{
    [Description("E.g. \"Emulation.setGeolocationOverride\".")] public required string Method { get; init; }
    [AIJsonValue, Description("The command's parameters, an object.")] public JsonElement? Params { get; init; }
}

// ---------------------------------------------------------------- what comes out

/// <summary>What one call of <c>BrowserAct</c> came to: an answer for each step that was given, in order, where things stand, and what the page shows.</summary>
public sealed record BrowserActResult
{
    /// <summary>No step has an error and none was left out.</summary>
    public required bool Ok { get; init; }
    public required IReadOnlyList<StepAnswer> Steps { get; init; }
    /// <summary>Why no step was looked at: a person's message is waiting, or there is no browser.</summary>
    public BrowserError? Error { get; init; }
    public PageState? Page { get; init; }
    /// <summary>The other open tabs.</summary>
    public IReadOnlyList<PageState>? Tabs { get; init; }
    public IReadOnlyList<Note>? Notes { get; init; }
    /// <summary>The picture that came along, when text does not say enough.</summary>
    public Picture? Picture { get; init; }
    /// <summary>A page that is new to the agent in full, and after that what changed.</summary>
    public string? View { get; init; }
    /// <summary>The picture itself, which goes beside the text.</summary>
    [JsonIgnore] internal Capturing? Taken { get; init; }

    /// <summary>How many steps were done, for programs: the model reads it from the steps.</summary>
    [JsonIgnore] public int Completed => Steps.Count(static s => s.Error is null && s.Effect != Effects.NotRun);
    /// <summary>Whether anything was sent to the page.</summary>
    [JsonIgnore] public bool InputEmitted => Steps.Any(static s => s.Effect is not (Effects.Refused or Effects.NotRun));
}

/// <summary>Whether a step did what it is for.</summary>
public static class Effects
{
    /// <summary>It is seen on the page, or was so already.</summary>
    public const string Confirmed = "confirmed";
    /// <summary>It was sent, and what should have changed did not.</summary>
    public const string SuspectedNoop = "suspected_noop";
    /// <summary>It was sent, and nothing can confirm it.</summary>
    public const string Unverifiable = "unverifiable";
    /// <summary>Some of it was done: <c>got</c> says what, and <c>error</c> why not all of it.</summary>
    public const string Partial = "partial";
    /// <summary>Nothing was sent, so it can be tried again.</summary>
    public const string Refused = "refused";
    /// <summary>A step before it ended the list.</summary>
    public const string NotRun = "not_run";
}

/// <summary>The answer of a step, and of a field of <c>fill</c>.</summary>
public sealed record StepAnswer
{
    /// <summary>The step; absent for a field.</summary>
    public string? Step { get; init; }
    /// <summary>What was really used, with its words, also when it was asked for by name or by a point.</summary>
    public On? On { get; init; }
    public required string Effect { get; init; }
    /// <summary>What the step found out. What is new goes in here, and never into a member of its own.</summary>
    [AIJsonValue] public JsonElement? Got { get; init; }
    /// <summary>For what gives a list: how many there are, when the page says.</summary>
    public int? Total { get; init; }
    /// <summary>Where to go on, as <c>from</c>. Absent: that was the end.</summary>
    public int? Next { get; init; }
    /// <summary>For programs: all rows that <c>collect</c> has, from <c>from</c> on. <see cref="Got"/> has as many of them as a model is shown.</summary>
    [JsonIgnore] public Rows? Collected { get; init; }
    /// <summary>The rows that are in <see cref="Got"/>, which the view then leaves out.</summary>
    [JsonIgnore] internal IReadOnlyList<Row>? Told { get; init; }
    /// <summary>Why the list ended here. Only the step that ended it has one.</summary>
    public BrowserError? Error { get; init; }
}

/// <summary>Why something was not done. The code does not change; the rest is for reading.</summary>
/// <param name="Things">What it is about: what covers it, which ones it could have been, what is there now.</param>
public sealed record BrowserError(string Code, string Message, string? Hint = null, IReadOnlyList<On>? Things = null);

/// <summary>Where a tab is.</summary>
/// <param name="Screen">Which screen of the page is in sight, and of how many.</param>
public sealed record PageState(string Tab, string Address, string Title, double? Screen = null, double? Screens = null, string? Browser = null);

/// <summary>Something else that happened.</summary>
/// <param name="Kind">One of <see cref="NoteKinds"/>.</param>
/// <param name="File">Where a file was saved, as the agent's other tools name it.</param>
public sealed record Note(string Kind, string Text, string? File = null);

/// <summary>What a <see cref="Note"/> can be about.</summary>
public static class NoteKinds
{
    public const string RequestFailed = "request_failed", RequestPending = "request_pending", StillLoading = "still_loading", DialogAnswered = "dialog_answered", TabOpened = "tab_opened",
        TabClosed = "tab_closed", PageAsks = "page_asks", Download = "download", BrowserAsked = "browser_asked", PersonNeeded = "person_needed", PageHasTools = "page_has_tools", Repeated = "repeated", Secret = "secret", Warning = "warning";
}

/// <summary>A picture that came along: a step can point into it by its name.</summary>
/// <param name="Labels">The things in it, each with the point that hits it, when they were asked for.</param>
public sealed record Picture(string Capture, int Width, int Height, bool Quiescent, On? On = null, IReadOnlyList<On>? Labels = null);
