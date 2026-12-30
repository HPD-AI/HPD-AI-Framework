using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>The desktop a live smoke runs on.</summary>
internal enum SmokeOs
{
    Linux,
    Windows,
    MacOS,
}

/// <summary>What an action on the fixture must come back with.</summary>
internal enum Expected
{
    /// <summary>Delivered and proven by a read-back.</summary>
    Confirmed,

    /// <summary>Already in the asked-for state: confirmed without sending anything.</summary>
    AlreadyDone,

    /// <summary>The asked-for state holds, with proof: sent and read back, or already so and not sent.</summary>
    Holds,

    /// <summary>Delivered; nothing on the element can prove it (a press).</summary>
    Unverifiable,

    /// <summary>A secure value: delivered, never read back, never echoed.</summary>
    SecureUnverifiable,

    /// <summary>Refused before sending: no route applies.</summary>
    Refused,
}

/// <summary>A control of the fixture, and what it must map to.</summary>
internal sealed record ControlSpec(string Name, Role Role, SmokeOs[] On, string? Variant = null, State[]? States = null);

/// <summary>A property read through the generated sources. Value null: must be Absent. "$pid": the fixture's process id.</summary>
internal sealed record PropertySpec(string Control, Property Property, string? Value, SmokeOs[] On, string? Why = null);

/// <summary>A table read through the generated steps. Value null: must be Absent; ["*"]: any known answer.</summary>
internal sealed record TableSpec(TableOperation Operation, int Row, int Column, string[]? Value, SmokeOs[] On, string? Why = null);

/// <summary>What a text row does.</summary>
internal enum TextCheck
{
    /// <summary>Read the first page: Expect is its text, or null for Absent.</summary>
    Read,

    /// <summary>Select Arg by its text: Expect is "confirmed" or a refusal token.</summary>
    Select,

    /// <summary>Put the caret at offset Arg: Expect is "confirmed" or a refusal token.</summary>
    Caret,

    /// <summary>The visible range: Expect is "start+length".</summary>
    Visible,

    /// <summary>Bounds of the text Arg: Expect is "inside" (a non-empty rect within the element).</summary>
    Bounds,

    /// <summary>The offset under the centre of the text Arg's bounds: Expect is that offset.</summary>
    OffsetAt,

    /// <summary>Scroll the text Arg into view: Expect is "confirmed" or a refusal token.</summary>
    Scroll,
}

/// <summary>A text operation through the shared executors, in order (selections change the field).</summary>
internal sealed record TextSpec(string What, string Control, TextCheck Check, string Arg, string? Expect, SmokeOs[] On);

/// <summary>How an input row is sent and judged.</summary>
internal enum InputCheck
{
    /// <summary>Type Arg into the entry and read it back: Expect "confirmed" or a refusal token.</summary>
    Type,

    /// <summary>Press chord Arg in the entry: Expect "removes_last" (the field lost its last character) or a refusal token.</summary>
    Key,

    /// <summary>Press chord Arg: Expect a refusal token.</summary>
    Chord,
}

/// <summary>
/// Physical input through the generated ladders, after the actions (the entry is focused first), under an
/// interaction policy: "headed" allows every effect, "headless" none, so only background routes may run.
/// </summary>
internal sealed record InputSpec(string What, InputCheck Check, string Arg, string Expect, SmokeOs[] On, string Policy = "headed");

/// <summary>A click on the checkbox planned from a capture, under a policy: Expect "flips" or a refusal token.</summary>
internal sealed record PointerSpec(string What, string Policy, string Expect, SmokeOs[] On);

/// <summary>One action, in order: actions change the fixture, so later rows see earlier effects.</summary>
internal sealed record ActionSpec(string What, string Control, AccessibleAction Action, Expected Result, SmokeOs[] On, string? Value = null);

/// <summary>
/// The expectations every live smoke checks: the three fixtures (GTK 3, WinForms, AppKit) carry the same
/// control names, and this one table says what each must be on each OS. A difference between OSes is a
/// row here, with the reason, never a separate copy of the test.
/// </summary>
internal static class FixtureSpec
{
    private static readonly SmokeOs[] All = [SmokeOs.Linux, SmokeOs.Windows, SmokeOs.MacOS];
    private static readonly SmokeOs[] Linux = [SmokeOs.Linux];
    private static readonly SmokeOs[] Windows = [SmokeOs.Windows];
    private static readonly SmokeOs[] MacOS = [SmokeOs.MacOS];
    private static readonly SmokeOs[] NotWindows = [SmokeOs.Linux, SmokeOs.MacOS];
    private static readonly SmokeOs[] NotLinux = [SmokeOs.Windows, SmokeOs.MacOS];
    private static readonly SmokeOs[] NotMacOS = [SmokeOs.Linux, SmokeOs.Windows];

    public const string WindowTitle = "HPD A11y Fixture";

    public static readonly ControlSpec[] Controls =
    [
        new("Fixture button", Role.Button, All),
        new("Fixture checkbox", Role.Checkbox, All, States: [State.Checked]),
        new("Fixture radio B", Role.Radio, All, States: [State.Checked]),
        new("Fixture toggle", Role.Button, NotWindows, States: [State.Pressed]),           // WinForms: a CheckBox with Appearance.Button
        new("Fixture switch", Role.Switch, NotWindows),                                     // WinForms has no switch
        new("Fixture entry", Role.TextBox, All),
        new("Fixture password", Role.TextBox, All, States: [State.Secure]),
        new("Fixture combo", Role.ComboBox, All),
        new("Fixture spin", Role.SpinButton, All),
        new("Fixture slider", Role.Slider, All),
        new("Fixture progress", Role.ProgressBar, All),
        new("Fixture link", Role.Link, NotMacOS),                                            // the AppKit fixture has no link
        new("Fixture expander", Role.Button, NotWindows, Variant: "disclosure", States: [State.Collapsed]),
        new("Fixture expander", Role.TreeItem, Windows, States: [State.Collapsed]),        // WinForms: a TreeView node
        new("Fixture table", Role.Table, NotWindows),
        new("Fixture tabs", Role.TabList, All),
        new("Tab two", Role.Tab, All),
        new("Fixture static text", Role.Text, All),
    ];

    public static readonly PropertySpec[] Properties =
    [
        new("Fixture entry", Property.Value, "hello", All),
        new("Fixture password", Property.Value, null, All, "a secure value is never read"),
        new("Fixture slider", Property.Value, "40", All),
        new("Fixture slider", Property.Range, "0..100", NotWindows, "WinForms TrackBar has no RangeValue"),
        new("Fixture table", Property.RowCount, "3", All),
        new("Fixture table", Property.ColumnCount, "2", All),
        new("Fixture button", Property.ProcessId, "$pid", All),
        new("Fixture link", Property.Url, "https://example.invalid", Linux),
        new("Fixture link", Property.Url, null, Windows, "UIA exposes no URL: the spec lists no source"),
    ];

    /// <summary>The fixture table: columns Name and Value; rows ("Row one", 1), ("Row two", 2), ("Row three", 3).</summary>
    public static readonly TableSpec[] Tables =
    [
        new(TableOperation.CellAt, 1, 0, ["Row two"], All),
        new(TableOperation.CellAt, 2, 1, ["3"], All),
        new(TableOperation.CellAt, 9, 0, null, All, "outside the table"),
        new(TableOperation.ColumnHeaders, 0, 0, ["Name", "Value"], All),
        new(TableOperation.VisibleRows, 0, 0, ["0", "1", "2"], All, "all three rows are on screen"),
        new(TableOperation.SelectedRows, 0, 0, ["*"], NotWindows, "whatever the toolkit selected first"),
        new(TableOperation.SelectedRows, 0, 0, null, Windows, "WinForms DataGridView offers no UIA Selection pattern"),
    ];

    /// <summary>Text of the entry ("hello") and the password field, before any action changes them.</summary>
    public static readonly TextSpec[] Texts =
    [
        new("read the entry", "Fixture entry", TextCheck.Read, "", "hello", All),
        new("select a unique piece", "Fixture entry", TextCheck.Select, "ell", "confirmed", All),
        new("a repeated piece is refused", "Fixture entry", TextCheck.Select, "l", "text_ambiguous", All),
        new("an absent piece is refused", "Fixture entry", TextCheck.Select, "xyz", "text_not_found", All),
        new("caret to the end", "Fixture entry", TextCheck.Caret, "5", "confirmed", All),
        new("caret to the start", "Fixture entry", TextCheck.Caret, "0", "confirmed", All),
        new("the whole short text is visible", "Fixture entry", TextCheck.Visible, "", "0+5", All),
        new("bounds of a piece lie inside the field", "Fixture entry", TextCheck.Bounds, "ell", "inside", All),
        new("the offset under a character is that character", "Fixture entry", TextCheck.OffsetAt, "e", "1", All),
        new("a visible piece is already in view: nothing sent", "Fixture entry", TextCheck.Scroll, "llo", "confirmed", All),
        new("a secure field is never read", "Fixture password", TextCheck.Read, "", null, All),
        new("a secure field is never searched", "Fixture password", TextCheck.Select, "s3cret", "secure_text", All),
    ];

    public static readonly InputSpec[] Inputs =
    [
        // Background routes: WM_KEYDOWN/WM_CHAR on Windows, post-to-pid on macOS; GTK drops send_event, so X11 has none.
        new("headless typing goes in the background", InputCheck.Type, " bg", "confirmed", NotLinux, "headless"),
        new("headless backspace goes in the background", InputCheck.Key, "backspace", "removes_last", NotLinux, "headless"),
        new("headless typing is refused: GTK drops send_event", InputCheck.Type, " bg", "policy_denied", Linux, "headless"),
        new("headless keys are refused: GTK drops send_event", InputCheck.Key, "backspace", "policy_denied", Linux, "headless"),
        new("a blocked shortcut is refused", InputCheck.Chord, "alt+f4", "blocked_combo", NotMacOS),
        new("a blocked shortcut is refused", InputCheck.Chord, "meta+q", "blocked_combo", MacOS),
        new("type into the entry, read back", InputCheck.Type, " and keys é✓", "confirmed", All),
        new("backspace removes the last character", InputCheck.Key, "backspace", "removes_last", All),
    ];

    public static readonly PointerSpec[] Pointers =
    [
        new("headless click goes in the background", "headless", "flips", Windows),
        new("headless click is refused: AppKit ignores clicks posted to a process", "headless", "policy_denied", MacOS),
        new("headless click is refused: GTK drops send_event", "headless", "policy_denied", Linux),
        new("click the checkbox through a capture: the state flips", "headed", "flips", All),
    ];

    public static readonly ActionSpec[] Actions =
    [
        // The first action is also the event check: it must be heard and then settle.
        new("toggle checkbox (checked -> unchecked)", "Fixture checkbox", AccessibleAction.Toggle, Expected.Confirmed, All),
        new("check checkbox (toggles back on)", "Fixture checkbox", AccessibleAction.Check, Expected.Confirmed, All),
        new("check an already-checked checkbox sends nothing", "Fixture checkbox", AccessibleAction.Check, Expected.AlreadyDone, All),
        new("check radio A", "Fixture radio A", AccessibleAction.Check, Expected.Confirmed, NotLinux),
        new("set_value on entry", "Fixture entry", AccessibleAction.SetValue, Expected.Confirmed, All, "typed by HPD"),
        new("expand", "Fixture expander", AccessibleAction.Expand, Expected.Confirmed, All),
        new("expanding again sends nothing (a disclosure press would collapse it)", "Fixture expander", AccessibleAction.Expand, Expected.AlreadyDone, MacOS),
        new("select second tab", "Tab two", AccessibleAction.Select, Expected.Confirmed, All),
        new("increment spin button", "Fixture spin", AccessibleAction.Increment, Expected.Confirmed, Linux),
        new("increment slider", "Fixture slider", AccessibleAction.Increment, Expected.Confirmed, MacOS),
        new("increment on a slider without RangeValue is refused", "Fixture slider", AccessibleAction.Increment, Expected.Refused, Windows),
        // An earlier step may already have focused it (AppKit focuses a field whose value is set).
        new("focus entry", "Fixture entry", AccessibleAction.Focus, Expected.Holds, All),
        new("toggle switch", "Fixture switch", AccessibleAction.Toggle, Expected.Confirmed, Linux),
        new("press is delivered but unverifiable", "Fixture button", AccessibleAction.Press, Expected.Unverifiable, All),
        new("secure set_value is never read back or echoed", "Fixture password", AccessibleAction.SetValue, Expected.SecureUnverifiable, All, "hunter2"),
        new("unsupported action refused before sending", "Fixture progress", AccessibleAction.Expand, Expected.Refused, All),

        // Window placement on the fixture window itself (last: it moves and hides the window).
        new("move the window", WindowTitle, AccessibleAction.MoveWindow, Expected.Confirmed, NotMacOS, "160,120"),
        // A macOS runner's screen is 1024x768 and the fixture's smallest window (~676 px) fills the whole height under
        // the 30 px menu bar, so AppKit pushes any lower position back up, sometimes before the read-back (160,120
        // read back as 160,30) and a resize then is refused (160,60 kept 674 for 660). Only x can move there.
        new("move the window", WindowTitle, AccessibleAction.MoveWindow, Expected.Confirmed, MacOS, "160,30"),
        // Above both fixtures' minimum (GTK 717,520; AppKit kept 648 for a height of 600) and inside the macOS
        // runner's visible screen (a window is constrained to it: 760,700 became 760,677).
        new("resize the window", WindowTitle, AccessibleAction.ResizeWindow, Expected.Confirmed, All, "780,660"),
        new("minimize the window", WindowTitle, AccessibleAction.MinimizeWindow, Expected.Confirmed, NotLinux),
        new("minimize has no AT-SPI route (a window manager hint)", WindowTitle, AccessibleAction.MinimizeWindow, Expected.Refused, Linux),
        new("restore the window", WindowTitle, AccessibleAction.RestoreWindow, Expected.Confirmed, NotLinux),
        new("maximize the window", WindowTitle, AccessibleAction.MaximizeWindow, Expected.Confirmed, NotLinux),
        // Back to a normal window for capture and input (AppKit's maximize is full screen: its own Space).
        new("restore it again", WindowTitle, AccessibleAction.RestoreWindow, Expected.Confirmed, NotLinux),
    ];
}
