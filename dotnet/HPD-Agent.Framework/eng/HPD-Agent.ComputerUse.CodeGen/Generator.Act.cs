using System.Globalization;
using System.Text;
using YamlDotNet.RepresentationModel;

namespace HPD.Agent.ComputerUse.CodeGen;

/// <summary>
/// Outcomes, the Act runner's rules, menus, search and the window layer: what
/// physical-vocabulary.yaml (results, text, act), accessibility-vocabulary.yaml
/// (tree, search, menus) and window-vocabulary.yaml declare.
/// </summary>
internal sealed partial class Generator
{
    private static readonly string[] WindowSystems = ["windows", "linux_x11", "linux_wayland", "macos"];

    // Native tokens a window-layer route names, as "kind:token" (the kinds the window validator checks).
    private static readonly string[] WindowNativeKinds =
        ["win32", "win32_const", "uia_method", "x11_request", "x11_atom", "wayland", "dbus", "atspi_member", "appkit", "ax_attr", "ax_action", "ax_function", "cg"];

    // ---------------------------------------------------------------- results

    private string ResultVocabulary()
    {
        var results = _phys.Map("results")!;
        var text = _phys.Map("text")!;
        var b = Begin(PublicNs);
        Enum(b, "Delivery", "Whether input reached the application. An API's return value is never proof (physical-vocabulary.yaml rules.delivery_evidence).", results.Map("delivery")!.Entries().Select(e => (e.Key, Scalar(e.Value))));
        Enum(b, "ActionEffect", "What an action is known to have done.", results.Map("effect")!.Entries().Select(e => (e.Key, Scalar(e.Value))));
        Enum(b, "RetrySafety", results.Map("retry")!.Str("rule")!, results.Map("retry")!.List("values").Select(v => (v, "")));
        Enum(b, "CommitState", results.Map("committed")!.Str("rule")!, results.Map("committed")!.List("values").Select(v => (v, "")));
        Enum(b, "TypingMode", "Where typed text goes.", text.Map("modes")!.Entries().Select(e => (e.Key, Scalar(e.Value))));
        Enum(b, "TypingOutcome", "What a read-back found after typing.", text.Map("outcomes")!.Entries().Select(e => (e.Key, Scalar(e.Value))));

        b.AppendLine("internal static partial class ResultInfo\n{");
        Tokens(b, "Delivery", results.Map("delivery")!.Entries().Select(e => e.Key));
        Tokens(b, "ActionEffect", results.Map("effect")!.Entries().Select(e => e.Key));
        Tokens(b, "RetrySafety", results.Map("retry")!.List("values"));
        Tokens(b, "CommitState", results.Map("committed")!.List("values"));
        Tokens(b, "TypingMode", text.Map("modes")!.Entries().Select(e => e.Key));
        Tokens(b, "TypingOutcome", text.Map("outcomes")!.Entries().Select(e => e.Key));
        var safe = results.Map("retry")!.List("values")[0];
        b.AppendLine("    /// <summary>The retry rule: safe only when nothing was delivered.</summary>");
        b.Append("    public static RetrySafety Retry(Delivery delivery) => delivery == Delivery.NotDelivered ? RetrySafety.").Append(Pascal(safe)).Append(" : RetrySafety.")
         .Append(Pascal(results.Map("retry")!.List("values")[1])).AppendLine(";\n}");
        return b.ToString();
    }

    private static void Enum(StringBuilder b, string name, string summary, IEnumerable<(string Key, string Doc)> members)
    {
        b.Append("/// <summary>").Append(Xml(summary.Trim())).AppendLine("</summary>");
        b.Append("internal enum ").Append(name).AppendLine("\n{");
        foreach (var (k, doc) in members)
        {
            if (doc.Length > 0) b.Append("    /// <summary>").Append(Xml(doc.Trim())).AppendLine("</summary>");
            b.Append("    ").Append(Pascal(k)).AppendLine(",");
        }
        b.AppendLine("}\n");
    }

    private static void Tokens(StringBuilder b, string type, IEnumerable<string> keys)
    {
        b.Append("    public static string Token(").Append(type).AppendLine(" value) => value switch\n    {");
        foreach (var k in keys) b.Append("        ").Append(type).Append('.').Append(Pascal(k)).Append(" => ").Append(Q(k)).AppendLine(",");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(value)),\n    };\n");
    }

    // ---------------------------------------------------------------- act

    private string ActVocabulary()
    {
        var act = _phys.Map("act")!;
        var limits = act.Map("limits")!;
        var stop = act.Map("stop_rule")!;
        var noop = stop.Map("suspected_noop")!;
        var replay = act.Map("replay")!;
        var query = act.Map("query_target")!;
        var wait = act.Map("wait")!;
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>The Act batch runner's limits and stop rule (physical-vocabulary.yaml <c>act</c>).</summary>");
        b.AppendLine("internal static partial class ActRules\n{");
        b.Append("    public const int MaxSteps = ").Append(Int(limits, "max_steps")).AppendLine(";");
        b.Append("    public const int MaxBatchMs = ").Append(Int(limits, "max_batch_ms")).AppendLine(";");
        string Roles(string rule, string key) => "[" + string.Join(", ", act.Map(rule)!.List(key).Select(r => _a11y.Map("roles")!.Entries().Any(e => e.Key == r)
            ? "Role." + Pascal(r) : throw new InvalidOperationException($"act.{rule}.{key}: '{r}' is not a role"))) + "]";
        var click = act.Map("focus_click")!;
        b.AppendLine("    /// <summary>Fields that are clicked to give them the keyboard when their app does not show that they have it.</summary>");
        b.Append("    public static readonly Role[] FocusClickRoles = ").Append(Roles("focus_click", "roles")).AppendLine(";");
        b.AppendLine("    /// <summary>Items that are clicked for the same reason once they are selected.</summary>");
        b.Append("    public static readonly Role[] FocusClickSelectedRoles = ").Append(Roles("focus_click", "selected_roles")).AppendLine(";");
        b.Append("    public const int FocusClickWithinMs = ").Append(Int(click, "within_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>How long nothing may say it is focused after a step that sent input, while the app hands the keyboard over.</summary>");
        b.Append("    public const int FocusMovingWithinMs = ").Append(Int(act.Map("focus_moving")!, "within_ms")).AppendLine(";");
        var instead = act.Map("click_instead")!;
        b.AppendLine("    /// <summary>Controls that are clicked where their toolkit runs an accessibility action without telling the app.</summary>");
        b.Append("    public static readonly Role[] ClickInsteadRoles = ").Append(Roles("click_instead", "roles")).AppendLine(";");
        b.AppendLine("    /// <summary>Whether this toolkit runs the named action without telling the app: the control looks changed and nothing happens.</summary>");
        b.AppendLine("    public static bool ClicksInstead(string toolkit, string action) => (toolkit.ToLowerInvariant(), action.ToLowerInvariant()) is");
        b.Append("        ").Append(string.Join(" or ", instead.Map("toolkits")!.Entries().SelectMany(t => Yaml.Strings(t.Value).Select(a => $"(\"{t.Key.ToLowerInvariant()}\", \"{a.ToLowerInvariant()}\")")))).AppendLine(";\n");
        var space = act.Map("space_instead")!;
        b.AppendLine("    /// <summary>Native roles of controls that get the keyboard and a space where their toolkit runs another action than the one named.</summary>");
        b.Append("    public static readonly string[] SpaceInsteadNativeRoles = [").Append(string.Join(", ", space.List("native_roles").Select(r => $"\"{r}\""))).AppendLine("];");
        b.AppendLine("    /// <summary>Whether this toolkit does something else than the named action says on such a control.</summary>");
        b.AppendLine("    public static bool SpacesInstead(string toolkit, string action) => (toolkit.ToLowerInvariant(), action.ToLowerInvariant()) is");
        b.Append("        ").Append(string.Join(" or ", space.Map("toolkits")!.Entries().SelectMany(t => Yaml.Strings(t.Value).Select(a => $"(\"{t.Key.ToLowerInvariant()}\", \"{a.ToLowerInvariant()}\")")))).AppendLine(";\n");
        b.AppendLine("    /// <summary>Pixels between a click on one of several boxes that cross each other and the next one.</summary>");
        b.Append("    public const int CrossedBoxClear = ").Append(Int(act.Map("crossed_boxes")!, "clear")).AppendLine(";");
        b.AppendLine("    /// <summary>What is pressed where its menu is asked for and the app has no action for that; anything else is right-clicked.</summary>");
        b.Append("    public static readonly Role[] ShowMenuPressRoles = ").Append(Roles("show_menu_instead", "press_roles")).AppendLine(";");
        b.AppendLine("    /// <summary>How deep under a menu that opened inside its window the items sit.</summary>");
        b.Append("    public const int ShownMenuDepth = ").Append(Int(act.Map("show_menu_instead")!, "menu_depth")).AppendLine(";");
        string Codes(string key) => "[" + string.Join(", ", act.Map("nothing_open")!.List(key).Select(c => $"\"{c}\"")) + "]";
        b.AppendLine("    /// <summary>Refusals that ask for a window, a ref or a picture: on a desktop without a window that is said instead.</summary>");
        b.Append("    public static readonly string[] NothingOpenInstead = ").Append(Codes("instead")).AppendLine(";");
        b.AppendLine("    /// <summary>Refusals beside which it is said.</summary>");
        b.Append("    public static readonly string[] NothingOpenBesides = ").Append(Codes("besides")).AppendLine(";");
        var wheel = act.Map("scroll_instead")!;
        b.AppendLine("    /// <summary>What scrolls: any other element is scrolled by the nearest of these around it.</summary>");
        b.Append("    public static readonly Role[] ScrollHolderRoles = ").Append(Roles("scroll_instead", "holders")).AppendLine(";");
        b.AppendLine("    /// <summary>What the wheel changes instead of scrolling.</summary>");
        b.Append("    public static readonly Role[] NeverWheelRoles = ").Append(Roles("scroll_instead", "never_over")).AppendLine(";");
        b.Append("    public const int WheelNotchPx = ").Append(Int(wheel, "notch_px")).AppendLine(";");
        b.Append("    public const int WheelSettleMs = ").Append(Int(wheel, "settle_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>The arrow keys it may take to put a caret or a selection in its place.</summary>");
        b.Append("    public const int TextKeysMax = ").Append(Int(act.Map("text_keys")!, "max_keys")).AppendLine(";");
        b.AppendLine("    /// <summary>What is pressed when it is to be confirmed; anything else is given enter.</summary>");
        b.Append("    public static readonly Role[] ConfirmPressRoles = ").Append(Roles("confirm_instead", "press_roles")).AppendLine(";\n");
        b.AppendLine("    /// <summary>Controls that are pressed when they are clicked but show nowhere.</summary>");
        b.Append("    public static readonly Role[] PressUnseenRoles = ").Append(Roles("press_unseen", "roles")).AppendLine(";");
        b.Append("    public static readonly Role[] DropsDownFromRoles = ").Append(Roles("drops_down", "from")).AppendLine(";");
        var range = act.Map("select_range")!;
        b.AppendLine("    /// <summary>The rows or columns a block of cells may span when it is selected with arrows.</summary>");
        b.Append("    public const int MaxRangeCells = ").Append(Int(range, "max_cells")).AppendLine(";");
        var open = act.Map("open_text")!;
        b.AppendLine("    /// <summary>Texts a double click opens for editing, and the boxes it can select instead.</summary>");
        b.Append("    public static readonly Role[] OpenTextRoles = ").Append(Roles("open_text", "text")).AppendLine(";");
        b.Append("    public static readonly Role[] OpenTextBoxRoles = ").Append(Roles("open_text", "box")).AppendLine(";");
        b.Append("    public const int OpenTextAfterMs = ").Append(Int(open, "after_ms")).AppendLine(";");
        var aim = act.Map("aim_at_words")!;
        b.AppendLine("    /// <summary>Texts a pointer step aims at by a letter, and the boxes it does so for when they hold nothing but texts (<c>act.aim_at_words</c>).</summary>");
        b.Append("    public static readonly Role[] AimAtWordsRoles = ").Append(Roles("aim_at_words", "roles")).AppendLine(";");
        b.Append("    public static readonly Role[] AimAtWordsBoxRoles = ").Append(Roles("aim_at_words", "box")).AppendLine(";");
        b.Append("    public static readonly Role[] AimAtWordsTextRoles = ").Append(Roles("aim_at_words", "texts")).AppendLine(";");
        b.AppendLine("    /// <summary>The letters tried, as a part of the text's length.</summary>");
        b.Append("    public static readonly double[] AimAtWordsAt = [").Append(string.Join(", ", aim.List("at"))).AppendLine("];");
        b.AppendLine("    /// <summary>Whether apps here may only know where they are once the pointer is in their window: it goes there, and the place is read again, before the first press.</summary>");
        b.Append("    public static bool ArrivesFirst(AccessibilityPlatform platform) => ")
         .Append(string.Join(" || ", act.Map("arrive_first")!.List("platforms").Select(p => "platform == AccessibilityPlatform." + Pascal(p)))).AppendLine(";");
        b.Append("    public const int BetweenClicksMs = ").Append(Int(range, "between_clicks_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>What a result shows of the changes in one window that was open before.</summary>");
        b.Append("    public const int ChangesMaxChars = ").Append(Int(act, "changes_max_chars")).AppendLine(";");
        b.Append("    public const int MaxTextChars = ").Append(Int(limits, "max_text_chars")).AppendLine(";\n");

        b.AppendLine("    /// <summary>Whether a step's effect stops the batch. A suspected no-op stops only when the step's read-back proves a state change.</summary>");
        b.AppendLine("    public static bool Stops(Delivery delivery, ActionEffect effect, ReadbackProof proof) => delivery switch\n    {");
        foreach (var d in stop.List("stop_deliveries")) b.Append("        Delivery.").Append(Pascal(d)).AppendLine(" => true,");
        b.AppendLine("        _ => effect switch\n        {");
        foreach (var e in stop.List("continue_effects")) b.Append("            ActionEffect.").Append(Pascal(e)).AppendLine(" => false,");
        foreach (var e in stop.List("stop_effects")) b.Append("            ActionEffect.").Append(Pascal(e)).AppendLine(" => true,");
        b.AppendLine("            ActionEffect.SuspectedNoop => NoopStops(proof),");
        b.AppendLine("            _ => true,\n        },\n    };\n");
        b.AppendLine("    /// <summary>A suspected no-op that does not stop the batch continues with a warning.</summary>");
        b.AppendLine("    public static bool NoopStops(ReadbackProof proof) => proof switch\n    {");
        foreach (var p in noop.List("stops_when_readback")) b.Append("        ReadbackProof.").Append(Pascal(p)).AppendLine(" => true,");
        b.AppendLine("        _ => false,\n    };\n");
        b.AppendLine("    /// <summary>Refusals that stop the batch wherever they occur.</summary>");
        b.AppendLine("    public static bool Stops(RefusalCode refusal) => refusal switch\n    {");
        foreach (var r in stop.List("also_stops")) b.Append("        RefusalCode.").Append(Pascal(r)).AppendLine(" => true,");
        b.AppendLine("        _ => false,\n    };\n");

        b.AppendLine("    /// <summary>Whether a step runs though a window nobody was told of opened in front (steps that send the app nothing).</summary>");
        b.Append("    public static bool PassesNewWindow(string step) => step is ").Append(string.Join(" or ", act.Map("guard")!.List("window_passes").Select(Q))).AppendLine(";\n");
        b.AppendLine("    /// <summary>How long a step's result is kept for replay, keyed by the function call id.</summary>");
        b.Append("    public const int ReplayKeepMs = ").Append(Int(replay, "keep_ms")).AppendLine(";");
        b.Append("    public const RefusalCode ReplayAfterEviction = RefusalCode.").Append(Pascal(replay.Str("after_eviction")!)).AppendLine(";\n");

        b.AppendLine("    /// <summary>A query target waits this long for its element to appear.</summary>");
        b.Append("    public const int QueryAppearWaitMs = ").Append(Int(query, "appear_wait_ms")).AppendLine(";");
        b.Append("    public const int QueryMaxAppearWaitMs = ").Append(Int(query, "max_appear_wait_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>A window that a step of the batch opened has this long to show a match before one in the window behind it stops the batch.</summary>");
        b.Append("    public const int NewWindowFillMs = ").Append(Int(query.Map("new_window")!, "fill_ms")).AppendLine(";");
        b.Append("    public const bool QueryExactNameFirst = ").Append(query.Flag("exact_name_first") ? "true" : "false").AppendLine(";\n");

        b.Append("    public const int WaitDefaultTimeoutMs = ").Append(Int(wait, "default_timeout_ms")).AppendLine(";");
        b.Append("    public const int WaitMaxTimeoutMs = ").Append(Int(wait, "max_timeout_ms")).AppendLine(";");
        b.Append("    public const int WaitPollMs = ").Append(Int(wait, "poll_ms")).AppendLine(";");
        b.Append("    public const int WaitStableSamples = ").Append(Int(wait, "stable_samples")).AppendLine(";");
        b.Append("    public const int WaitSettleQuietMs = ").Append(Int(wait, "settle_quiet_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>A settle wait that saw no change at all fails; one still changing at the deadline passes with a note.</summary>");
        b.Append("    public const bool SettleNoChangeFails = ").Append(wait.Str("settle_no_change") == "fails" ? "true" : "false").AppendLine(";");
        b.Append("    public const bool SettleStillChangingPasses = ").Append(wait.Str("settle_still_changing") == "passes_with_note" ? "true" : "false").AppendLine(";\n}\n");
        CommitRules(b);
        SaveRules(b, act.Map("saves")!);
        ChoiceRules(b, act.Map("choices")!);
        DatePartRules(b, act.Map("date_parts")!.Map("kinds")!);
        return b.ToString();
    }

    private static void SaveRules(StringBuilder b, YamlNode saves)
    {
        b.AppendLine("/// <summary>Which steps save a document, and how a save is looked for (physical-vocabulary.yaml <c>act.saves</c>).</summary>");
        b.AppendLine("internal static partial class SaveRules\n{");
        b.AppendLine("    public static readonly KeyChordInput[] Chords =\n    [");
        foreach (var chord in saves.List("chords")!)
        {
            var parts = chord.Split('+');
            b.Append("        new([").Append(string.Join(", ", parts[..^1].Select(m => "Modifier." + Pascal(m)))).Append("], Key.").Append(Pascal(parts[^1])).AppendLine("),");
        }
        b.AppendLine("    ];\n");
        b.AppendLine("    /// <summary>The first word, lower case, of a button's or menu item's label that saves.</summary>");
        b.Append("    public static readonly string[] LabelWords = [").Append(string.Join(", ", saves.List("label_words").Select(Q))).AppendLine("];\n");
        b.AppendLine("    /// <summary>What a title shows while its document has unsaved changes.</summary>");
        b.Append("    public const string UnsavedMarks = ").Append(Q(string.Concat(saves.List("unsaved_marks")))).AppendLine(";\n");
        foreach (var (key, doc) in new[]
        {
            ("wait_ms", "How long after a saving step its file is looked for."),
            ("poll_ms", "Between two looks."),
            ("mark_ms", "How long the file is still looked for once the title's mark went away."),
            ("search_ms", "The most one walk over the directories takes."),
        })
            b.Append("    /// <summary>").Append(doc).AppendLine("</summary>").Append("    public const int ").Append(Pascal(key)).Append(" = ").Append(Int(saves, key)).AppendLine(";");
        b.AppendLine("}\n");
    }

    private void ChoiceRules(StringBuilder b, YamlNode choices)
    {
        var roles = _a11y.Map("roles")!.Entries().Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        string Set(string key) => string.Join(", ", choices.List(key).Select(r => roles.Contains(r) ? "Role." + Pascal(r) : throw new InvalidOperationException($"act.choices.{key}: '{r}' is not a role")));
        b.AppendLine("/// <summary>How an option is chosen by its name (physical-vocabulary.yaml <c>act.choices</c>).</summary>");
        b.AppendLine("internal static partial class ChoiceRules\n{");
        b.AppendLine("    /// <summary>What an element can hold as its options.</summary>");
        b.Append("    public static readonly HashSet<Role> OptionRoles = [").Append(Set("option_roles")).AppendLine("];\n");
        b.AppendLine("    /// <summary>What counts as an option in a list that opened outside its dropdown.</summary>");
        b.Append("    public static readonly HashSet<Role> PopupRoles = [").Append(Set("popup_roles")).AppendLine("];\n");
        b.AppendLine("    /// <summary>How long an opened list has to show its options, and a dropdown to show the chosen one.</summary>");
        b.Append("    public const int AppearMs = ").Append(Int(choices, "appear_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>How many of the options are named when the wanted one is not there.</summary>");
        b.Append("    public const int NamesShown = ").Append(Int(choices, "names_shown")).AppendLine(";\n");
        b.AppendLine("    /// <summary>What a list puts before an option's name in what it reports.</summary>");
        b.Append("    public const string ListMarks = ").Append(Q(string.Concat(choices.List("list_marks")))).AppendLine(";\n}\n");
    }

    private static void DatePartRules(StringBuilder b, YamlNode kinds)
    {
        var all = kinds.Entries().ToList();
        b.AppendLine("/// <summary>A number part of a date or time field.</summary>");
        b.Append("internal enum DatePart { ").Append(string.Join(", ", all.Select(k => Pascal(k.Key)))).AppendLine(" }\n");
        b.AppendLine("/// <summary>The parts of a date field by the largest value each reports, tried in order (physical-vocabulary.yaml <c>act.date_parts</c>).</summary>");
        b.AppendLine("internal static partial class DatePartRules\n{");
        b.AppendLine("    public static readonly (DatePart Part, double Least, double Most)[] Kinds =\n    [");
        foreach (var kind in all)
            b.Append("        (DatePart.").Append(Pascal(kind.Key)).Append(", ").Append(string.Join(", ", kinds.List(kind.Key)!)).AppendLine("),");
        b.AppendLine("    ];\n}\n");
    }

    private static string Int(YamlNode n, string key) =>
        int.Parse(n.Str(key) ?? throw new InvalidOperationException($"Missing '{key}'."), CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- commit

    /// <summary>physical-vocabulary.yaml <c>commit</c>: the end-of-edit gestures, checked against the roles, actions and keys.</summary>
    private void CommitRules(System.Text.StringBuilder b)
    {
        var commit = _phys.Map("commit") ?? throw new InvalidOperationException("physical-vocabulary.yaml needs commit");
        var roles = _a11y.Map("roles")!.Entries().Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var actions = _a11y.Map("actions")!.Entries().Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var keys = ExpandKeys().ToDictionary(k => k.Token, k => k.Member, StringComparer.Ordinal);
        string Role(string r) => roles.Contains(r) ? "Role." + Pascal(r) : throw new InvalidOperationException($"commit: '{r}' is not a role");
        var editor = _phys.Map("text")!.Get("cell_editor")!.List("roles");
        if (editor.Count == 0) throw new InvalidOperationException("physical-vocabulary.yaml needs text.cell_editor.roles");
        b.AppendLine("/// <summary>How typed text is read back (physical-vocabulary.yaml <c>text</c>).</summary>");
        b.AppendLine("internal static partial class TypingRules\n{");
        b.AppendLine("    /// <summary>Typing into one of these opens an editor over the cell, which takes the keyboard and holds the text until the edit ends.</summary>");
        b.Append("    public static readonly Role[] OpensEditor = [").Append(string.Join(", ", editor.Select(Role))).AppendLine("];");
        b.AppendLine("    /// <summary>What a text can be that keeps the keyboard when another cell is given it (<c>text.cell_editor.editors</c>).</summary>");
        b.Append("    public static readonly Role[] Editors = [").Append(string.Join(", ", _phys.Map("text")!.Get("cell_editor")!.List("editors").Select(Role))).AppendLine("];");
        b.AppendLine("    /// <summary>A line break typed into one of these makes the next one (<c>text.line_per_element</c>).</summary>");
        var lines = _phys.Map("text")!.Get("line_per_element")?.List("roles") ?? throw new InvalidOperationException("physical-vocabulary.yaml needs text.line_per_element.roles");
        b.Append("    public static readonly Role[] LinePerElement = [").Append(string.Join(", ", lines.Select(Role))).AppendLine("];");
        var pace = _phys.Map("text")!.Map("pace") ?? throw new InvalidOperationException("physical-vocabulary.yaml needs text.pace");
        b.AppendLine("    /// <summary>The pause between the keys of a text (<c>text.pace</c>).</summary>");
        b.Append("    public const int X11PaceMs = ").Append(Int(pace, "x11_ms")).AppendLine(";");
        b.Append("    public const int WaylandPaceMs = ").Append(Int(pace, "wayland_ms")).AppendLine(";");
        var windows = pace.Map("windows") ?? throw new InvalidOperationException("physical-vocabulary.yaml needs text.pace.windows");
        b.AppendLine("    /// <summary>On Windows: characters sent at once, the pause between such groups, and how many may be sent before the app has had its time for them.</summary>");
        b.Append("    public const int WindowsGroup = ").Append(Int(windows, "group")).AppendLine(";");
        b.Append("    public const int WindowsGapMs = ").Append(Int(windows, "gap_ms")).AppendLine(";");
        b.Append("    public const int WindowsAhead = ").Append(Int(windows, "ahead")).AppendLine(";");
        b.AppendLine("    /// <summary>How long the slowest app takes for each character.</summary>");
        b.Append("    public const int WindowsThenMs = ").Append(Int(windows, "then_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>A longer text goes in parts of this many characters, each once the field shows the one before.</summary>");
        b.Append("    public const int WindowsPart = ").Append(Int(windows, "part")).AppendLine(";");
        b.AppendLine("    /// <summary>Window classes that get text one character at a time.</summary>");
        b.Append("    public static readonly string[] OneAtATime = [").Append(string.Join(", ", windows.List("one_at_a_time").Select(c => $"\"{c}\""))).AppendLine("];");
        b.AppendLine("    /// <summary>Characters that can move the keyboard or open something: the usual pause between keys follows them.</summary>");
        b.Append("    public const string PauseAfter = \"").Append(string.Concat(pace.List("after_control").Select(c => c switch { "\n" => "\\n", "\t" => "\\t", "\b" => "\\b", _ => throw new InvalidOperationException("text.pace.after_control takes \\n, \\t and \\b") }))).AppendLine("\";");
        b.AppendLine("    /// <summary>How long a spare key keeps the character lent to it after its last use.</summary>");
        b.Append("    public const int LendMs = ").Append(Int(pace, "lend_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>How long an app may take for each character: the read-back waits that long for what is missing, and a lent key gets another character no sooner.</summary>");
        b.Append("    public const int PerCharMs = ").Append(Int(pace, "per_char_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>The longest the read-back goes on for each character, while more of the text shows up.</summary>");
        b.Append("    public const int BehindPerCharMs = ").Append(Int(pace, "behind_per_char_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>Characters a field may show for a typed space (<c>text.same_space</c>).</summary>");
        b.Append("    public const string SameSpace = \"").Append(string.Concat((_phys.Map("text")!.List("same_space")).SelectMany(c => c).Select(c => $"\\u{(int)c:x4}"))).AppendLine("\";");
        var within = _phys.Map("text")!.Map("field_in") ?? throw new InvalidOperationException("physical-vocabulary.yaml needs text.field_in");
        b.AppendLine("    /// <summary>Without text of its own, one of these can pass the keyboard to a field that lies in it (<c>text.field_in</c>).</summary>");
        b.Append("    public static readonly Role[] FieldHolders = [").Append(string.Join(", ", within.List("holders").Select(Role))).AppendLine("];");
        b.Append("    public static readonly Role[] FieldRoles = [").Append(string.Join(", ", within.List("fields").Select(Role))).AppendLine("];");
        b.AppendLine("    /// <summary>How long that field may take to say it has the keyboard.</summary>");
        b.Append("    public const int FieldInWithinMs = ").Append(Int(within, "within_ms")).AppendLine(";");
        b.AppendLine("    /// <summary>Ends a cell's edit and keeps the text: sent to an editor the session typed in, before a step acts on another cell.</summary>");
        b.Append("    public const Key EndEditKey = Key.").Append(Pascal(_phys.Map("text")!.Get("cell_editor")!.Str("end_key") ?? throw new InvalidOperationException("physical-vocabulary.yaml needs text.cell_editor.end_key"))).AppendLine(";");
        var drop = _phys.Map("text")!.Get("cell_editor")!.Map("drop_key") ?? throw new InvalidOperationException("physical-vocabulary.yaml needs text.cell_editor.drop_key");
        b.AppendLine("    /// <summary>Ends a cell's edit and drops the text, the cell staying where the keyboard is: before a replace in the cell that is being edited.</summary>");
        b.Append("    public const Key DropEditKey = Key.").Append(Pascal(drop.Str("key")!)).AppendLine(";");
        b.AppendLine("    /// <summary>How often it is sent at most while the editor stays open: the first can close something over it.</summary>");
        b.Append("    public const int DropEditTimes = ").Append(drop.Str("times")).AppendLine(";\n}\n");
        b.AppendLine("/// <summary>One step of an end-of-edit gesture: an accessibility action, or a key sent to the focused field.</summary>");
        b.AppendLine("internal readonly record struct CommitStep(AccessibleAction? Action, Key? Key);\n");
        b.AppendLine("/// <summary>The gesture that ends an edit of these roles (and variant), tried in order; empty: the field has none.</summary>");
        b.AppendLine("internal sealed record CommitRule(Role[] Roles, string? Variant, CommitStep[] Gesture, string Reason);\n");
        b.AppendLine("/// <summary>How set_value ends an edit and proves the app took the value (physical-vocabulary.yaml <c>commit</c>).</summary>");
        b.AppendLine("internal static partial class CommitRules\n{");
        b.Append("    public const int SettleMs = ").Append(Int(commit, "settle_ms")).AppendLine(";\n");
        var units = commit.Map("units") ?? throw new InvalidOperationException("physical-vocabulary.yaml needs commit.units");
        b.AppendLine("    /// <summary>What a unit measures, and how much of that kind's first unit it is (<c>commit.units</c>); null for one that is not converted.</summary>");
        b.AppendLine("    public static (string Kind, double Size)? Unit(string unit) => unit switch\n    {");
        foreach (var kind in units.Entries())
            foreach (var unit in kind.Value.Entries())
                b.Append("        ").Append(Q(unit.Key)).Append(" => (").Append(Q(kind.Key)).Append(", ").Append(double.Parse(units.Get(kind.Key)!.Str(unit.Key)!, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture)).AppendLine("),");
        b.AppendLine("        _ => null,\n    };\n");
        b.AppendLine("    /// <summary>The unit of a value written as a clock (00:00:05).</summary>");
        b.Append("    public const string ClockUnit = ").Append(Q(commit.Str("clock_unit") ?? throw new InvalidOperationException("physical-vocabulary.yaml needs commit.clock_unit"))).AppendLine(";\n");
        b.AppendLine("    /// <summary>A field under one of these roles gets no gesture (a key can accept a suggestion there).</summary>");
        b.Append("    public static readonly Role[] NoGestureInside = [").Append(string.Join(", ", commit.List("no_gesture_inside").Select(Role))).AppendLine("];\n");
        b.AppendLine("    /// <summary>With one of these anywhere in its window, a field gets no gesture either: a page's field, or a browser's address bar beside it.</summary>");
        b.Append("    public static readonly Role[] NoGestureBeside = [").Append(string.Join(", ", commit.List("no_gesture_beside").Select(Role))).AppendLine("];\n");
        var nudge = commit.Map("nudge") ?? throw new InvalidOperationException("physical-vocabulary.yaml needs commit.nudge");
        b.AppendLine("    /// <summary>Keys that type and take back, after a set_value the app's own editing did not hear of.</summary>");
        b.Append("    public static readonly Key[] Nudge = [").Append(string.Join(", ", nudge.List("keys").Select(k => keys.TryGetValue(k, out var member) ? "Key." + member : throw new InvalidOperationException($"commit: '{k}' is not a key")))).AppendLine("];\n");
        b.AppendLine("    /// <summary>Whether a set_value of this role on this platform needs <see cref=\"Nudge\"/>.</summary>");
        b.Append("    public static bool Nudges(AccessibilityPlatform platform, Role role, string? variant) => ")
         .Append(string.Join(" || ", nudge.List("platforms").Select(p => "platform == AccessibilityPlatform." + Pascal(p)))).Append(" && Array.IndexOf<Role>([")
         .Append(string.Join(", ", nudge.List("roles").Select(Role))).Append("], role) >= 0 && variant == ").Append(Q(nudge.Str("variant")!)).AppendLine(";\n");
        b.AppendLine("    public static readonly CommitRule[] All =\n    [");
        foreach (var rule in commit.Get("gestures").Items())
        {
            var steps = rule.Get("gesture").Items().Select(g =>
                g.Str("action") is { } a ? (actions.Contains(a) ? $"new(AccessibleAction.{Pascal(a)}, null)" : throw new InvalidOperationException($"commit: '{a}' is not an action"))
                : g.Str("key") is { } k ? (keys.TryGetValue(k, out var member) ? $"new(null, Key.{member})" : throw new InvalidOperationException($"commit: '{k}' is not a key"))
                : throw new InvalidOperationException("commit: a gesture step is an action or a key"));
            b.Append("        new([").Append(string.Join(", ", rule.List("roles").Select(Role))).Append("], ")
             .Append(rule.Str("variant") is { } v ? Q(v) : "null").Append(", [").Append(string.Join(", ", steps)).Append("], ")
             .Append(Q(rule.Str("reason") ?? "")).AppendLine("),");
        }
        b.AppendLine("    ];\n");
        b.AppendLine("    /// <summary>The first rule for a role and variant; null: a value of this role needs no end of edit (a slider, a checkbox).</summary>");
        b.AppendLine("    public static CommitRule? For(Role role, string? variant) => Array.Find(All, r => Array.IndexOf(r.Roles, role) >= 0 && (r.Variant is null || r.Variant == variant));\n}");
    }

    // ---------------------------------------------------------------- menus and search

    private string MenusAndSearch()
    {
        var menus = _a11y.Map("menus")!;
        var search = _a11y.Map("search")!.Map("native")!;
        var b = Begin(NativeNs, "using HPD.Agent.ToolHarness.Computer.Vocabulary;");
        b.AppendLine("/// <summary>Where a menu bar is found: on the window or the application element, as a child of a native role or through an attribute.</summary>");
        b.AppendLine("internal sealed record MenuBarSource(AccessibilityPlatform Platform, string From, string Kind, string Token);\n");
        b.AppendLine("/// <summary>How each platform opens, activates and closes a menu item. A null step has no accessibility route (a physical key instead).</summary>");
        b.AppendLine("internal sealed record MenuSteps(AccessibilityPlatform Platform, ActionStep? Open, ActionStep? Leaf, ActionStep? Close);\n");
        b.AppendLine("/// <summary>Native search: which filters run inside the app; the rest run over the results. No methods means the helper filters a walk.</summary>");
        b.AppendLine("internal sealed record NativeSearch(AccessibilityPlatform Platform, string[] Methods, string[] Matches, string? GateInterface);\n");
        b.AppendLine("internal static class NativeMenus\n{");
        b.Append("    public static readonly Role[] ItemRoles = [").Append(string.Join(", ", menus.List("item_roles").Select(r => "Role." + Pascal(r)))).AppendLine("];\n");
        b.AppendLine("    public static readonly MenuBarSource[] Bars =\n    [");
        for (var i = 0; i < AxOs.Length; i++)
            if (menus.Map("bar")!.Get(AxOs[i]) is YamlMappingNode bar)
            {
                var (kind, token) = bar.Entries().First(e => e.Key is not ("from" or "note"));
                b.Append("        new(AccessibilityPlatform.").Append(PlatformName[i]).Append(", ").Append(Q(bar.Str("from")!)).Append(", ").Append(Q(kind)).Append(", ").Append(Q(Scalar(token))).AppendLine("),");
            }
        b.AppendLine("    ];\n");
        b.AppendLine("    public static readonly MenuSteps[] Steps =\n    [");
        for (var i = 0; i < AxOs.Length; i++)
        {
            var open = menus.Map("open")!.Get(AxOs[i]);
            var close = menus.Map("close")!.Get(AxOs[i]);
            b.Append("        new(AccessibilityPlatform.").Append(PlatformName[i]).Append(", ").Append(OptStep(open)).Append(", ")
             .Append(OptStep(open?.Get("leaf") ?? open)).Append(", ").Append(OptStep(close)).AppendLine("),");
        }
        b.AppendLine("    ];\n");
        // The canonical action each menu step is: the action whose first route step it is. The walk runs through the
        // backends' verified actions; a step that is no action's first step is a spec error.
        b.Append("    public const int LevelDepth = ").Append(menus.Str("level_depth") ?? throw new InvalidOperationException("menus.level_depth is required")).AppendLine(";\n");
        foreach (var (part, pick) in new (string, Func<int, YamlNode?>)[]
                 {
                     ("Open", i => menus.Map("open")!.Get(AxOs[i])),
                     ("Leaf", i => menus.Map("open")!.Get(AxOs[i]) is { } o ? o.Get("leaf") ?? o : null),
                     ("Close", i => menus.Map("close")!.Get(AxOs[i])),
                 })
        {
            b.Append("    /// <summary>The action that ").Append(part switch { "Open" => "opens a menu item's menu", "Leaf" => "activates the last item of a path", _ => "closes an opened menu (null: the Escape key)" }).AppendLine(".</summary>");
            b.Append("    public static AccessibleAction? ").Append(part).AppendLine("(AccessibilityPlatform platform) => platform switch\n    {");
            for (var i = 0; i < AxOs.Length; i++)
                if (MenuAction(i, pick(i)) is { } action)
                    b.Append("        AccessibilityPlatform.").Append(PlatformName[i]).Append(" => AccessibleAction.").Append(Pascal(action)).AppendLine(",");
            b.AppendLine("        _ => null,\n    };\n");
        }
        b.AppendLine("    /// <summary>The window layer of an open menu: a menu is closed when its app has no window there (null: the close action's own read-back is the proof).</summary>");
        b.AppendLine("    public static int? OpenLayer(AccessibilityPlatform platform) => platform switch\n    {");
        for (var i = 0; i < AxOs.Length; i++)
            if (menus.Map("close")!.Get(AxOs[i])?.Str("closed_when_no_layer") is { } layer)
                b.Append("        AccessibilityPlatform.").Append(PlatformName[i]).Append(" => ").Append(int.Parse(layer, System.Globalization.CultureInfo.InvariantCulture)).AppendLine(",");
        b.AppendLine("        _ => null,\n    };\n");
        b.AppendLine("    /// <summary>How long after a menu left the screen another can be opened safely, in milliseconds.</summary>");
        b.AppendLine("    public static int SettleMs(AccessibilityPlatform platform) => platform switch\n    {");
        for (var i = 0; i < AxOs.Length; i++)
            if (menus.Map("close")!.Get(AxOs[i])?.Str("settle_ms") is { } settle)
                b.Append("        AccessibilityPlatform.").Append(PlatformName[i]).Append(" => ").Append(int.Parse(settle, System.Globalization.CultureInfo.InvariantCulture)).AppendLine(",");
        b.AppendLine("        _ => 0,\n    };\n");
        b.AppendLine("    /// <summary>Whether a closed menu's items can be read and activated, so a path runs without opening a menu.</summary>");
        var unopened = Enumerable.Range(0, AxOs.Length).Where(i => menus.Map("open")!.Get(AxOs[i])?.Str("unopened") == "true").Select(i => "platform == AccessibilityPlatform." + PlatformName[i]).ToList();
        b.Append("    public static bool Unopened(AccessibilityPlatform platform) => ").Append(unopened.Count == 0 ? "false" : string.Join(" || ", unopened)).AppendLine(";\n");
        var activate = menus.Map("activate_window");
        b.AppendLine("    /// <summary>Whether the window is activated before a walk (the menu bar is the frontmost app's).</summary>");
        var activating = Enumerable.Range(0, AxOs.Length).Where(i => activate?.Get(AxOs[i]) is not null).Select(i => "platform == AccessibilityPlatform." + PlatformName[i]).ToList();
        b.Append("    public static bool ActivateWindow(AccessibilityPlatform platform) => ")
         .Append(activating.Count == 0 ? "false" : string.Join(" || ", activating)).AppendLine(";\n}\n");
        b.AppendLine("internal static class NativeSearches\n{");
        b.AppendLine("    public static readonly NativeSearch[] All =\n    [");
        for (var i = 0; i < AxOs.Length; i++)
            if (search.Get(AxOs[i]) is YamlMappingNode s)
            {
                var methods = s.List("method").Concat(s.List("member"));
                b.Append("        new(AccessibilityPlatform.").Append(PlatformName[i]).Append(", ").Append(Arr(methods)).Append(", ").Append(Arr(s.List("matches"))).Append(", ")
                 .Append(s.Get("gate")?.Str("interface") is { } gi ? Q(gi) : "null").AppendLine("),");
            }
        b.AppendLine("    ];\n}");
        return b.ToString();
    }

    /// <summary>The action whose first route step on this OS is the menu step, or null when the step has no mechanism.</summary>
    private string? MenuAction(int os, YamlNode? step)
    {
        if (step is null || !HasMechanism(step)) return null;
        var key = StepKey(step);
        foreach (var (name, action) in _a11y.Map("actions")!.Entries())
            if (action.Get(AxOs[os])?.Get("route") is { } route && route.Items().FirstOrDefault() is { } first && StepKey(first) == key)
                return name;
        throw new InvalidOperationException($"menus: the {AxOs[os]} step {key} is no action's first route step; name an action's route, or add one.");
    }

    private static string StepKey(YamlNode s)
    {
        var mech = Mechanisms.First(m => s.Get(m) is not null);
        var node = s.Get(mech);
        var target = node is YamlMappingNode m ? m.Entries().First().Key : Scalar(node);
        return $"{mech}:{target}.{s.Str("call")}@{s.Str("child_role")}{s.Str("child_subrole")}{(s.Str("on_screen") is { } shown ? "screen:" + shown : "")}";
    }

    private static string OptStep(YamlNode? n) => n is YamlMappingNode m && HasMechanism(m) ? Step(m) : "null";

    // ---------------------------------------------------------------- window layer

    private sealed record Subject(string Token, string Kind, YamlNode Node, YamlNode? Routes);

    private List<Subject> WindowSubjects()
    {
        var list = new List<Subject>();
        foreach (var (k, v) in _window.Map("operations")!.Entries()) list.Add(new(k, "operation", v, v));
        foreach (var (k, v) in _window.Map("queries")!.Entries()) list.Add(new(k, "query", v, v));
        foreach (var (k, v) in _window.Map("clipboard")!.Entries().Where(e => e.Key != "rules")) list.Add(new("clipboard_" + k, "clipboard", v, v));
        var hover = _window.Map("hover")!;
        list.Add(new("hover", "hover", hover, hover.Get("routes")));
        return list;
    }

    private string WindowVocabulary()
    {
        var subjects = WindowSubjects();
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>The window system a session runs on: routes are chosen by it, not by the OS name.</summary>");
        b.AppendLine("internal enum WindowSystem\n{");
        foreach (var s in WindowSystems) b.Append("    ").Append(SystemMember(s)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("/// <summary>Window operations, queries, clipboard and hover (window-vocabulary.yaml).</summary>");
        b.AppendLine("internal enum WindowSubject\n{");
        foreach (var s in subjects) b.Append("    /// <summary>").Append(Xml(s.Node.Str("meaning") ?? s.Kind)).AppendLine("</summary>").Append("    ").Append(Pascal(s.Token)).AppendLine(",");
        b.AppendLine("}\n");
        var proofs = subjects.Select(s => s.Node.Get("readback")?.Str("proof")).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        b.AppendLine("/// <summary>How a window-layer write is proven.</summary>");
        b.AppendLine("internal enum WindowProof\n{");
        foreach (var p in proofs) b.Append("    ").Append(Pascal(p)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("/// <summary>Why a route is unsupported: the OS has no such thing, or this compositor offers no protocol.</summary>");
        b.AppendLine("internal enum UnsupportedCause\n{\n    None,\n    Os,\n    Compositor,\n}\n");
        b.AppendLine("/// <summary>One window-layer route. <paramref name=\"Native\"/> lists the native calls as <c>kind:token</c>.</summary>");
        b.AppendLine("/// <param name=\"Accessibility\">The route calls only accessibility APIs (UIA, AX, AT-SPI): it runs as the accessibility layer's action on the window's root element.</param>");
        b.AppendLine("internal sealed record WindowRoute(WindowSubject Subject, WindowSystem System, string? Route, string? PhysicalRoute, IReadOnlyList<string> Requires, IReadOnlyList<string> Native, UnsupportedCause Unsupported, bool Unproven, bool Accessibility);\n");
        b.AppendLine("/// <summary>Which part of the window spec a subject is from.</summary>");
        b.AppendLine("internal enum WindowSubjectKind\n{\n    Operation,\n    Query,\n    Clipboard,\n    Hover,\n}\n");
        b.AppendLine("internal static partial class WindowCatalog\n{");
        b.AppendLine("    public static WindowSubjectKind Kind(WindowSubject subject) => subject switch\n    {");
        foreach (var s in subjects) b.Append("        WindowSubject.").Append(Pascal(s.Token)).Append(" => WindowSubjectKind.").Append(Pascal(s.Kind)).AppendLine(",");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(subject)),\n    };\n");
        b.AppendLine("    public static string Token(WindowSubject subject) => subject switch\n    {");
        foreach (var s in subjects) b.Append("        WindowSubject.").Append(Pascal(s.Token)).Append(" => ").Append(Q(s.Token)).AppendLine(",");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(subject)),\n    };\n");
        b.AppendLine("    /// <summary>Side effects the subject has on every route.</summary>");
        b.AppendLine("    public static Effect Effects(WindowSubject subject) => subject switch\n    {");
        foreach (var s in subjects.Where(s => s.Node.List("effects").Count > 0))
            b.Append("        WindowSubject.").Append(Pascal(s.Token)).Append(" => ").Append(string.Join(" | ", s.Node.List("effects").Select(e => "Effect." + Pascal(e)))).AppendLine(",");
        b.AppendLine("        _ => Effect.None,\n    };\n");
        b.AppendLine("    public static WindowProof? Proof(WindowSubject subject) => subject switch\n    {");
        foreach (var s in subjects.Where(s => s.Node.Get("readback")?.Str("proof") is not null))
            b.Append("        WindowSubject.").Append(Pascal(s.Token)).Append(" => WindowProof.").Append(Pascal(s.Node.Get("readback")!.Str("proof")!)).AppendLine(",");
        b.AppendLine("        _ => null,\n    };\n");
        b.AppendLine("    /// <summary>Every route, in ladder order per subject and window system: try in order, first available wins.</summary>");
        b.AppendLine("    public static IReadOnlyList<WindowRoute> All { get; } =\n    [");
        foreach (var s in subjects)
            foreach (var sys in WindowSystems)
                foreach (var r in s.Routes?.Get(sys).Items() ?? [])
                {
                    var native = WindowNativeKinds.SelectMany(k => r.List(k).Select(t => k + ":" + t));
                    var cause = !r.Flag("unsupported") ? "None" : r.Str("cause") switch
                    {
                        "os" => "Os",
                        "compositor" => "Compositor",
                        var c => throw new InvalidOperationException($"Unknown unsupported cause '{c}' on {s.Token}/{sys}."),
                    };
                    var kinds = WindowNativeKinds.Where(k => r.List(k).Count > 0).ToList();
                    var accessibility = kinds.Count > 0 && kinds.All(k => k is "uia_method" or "ax_attr" or "ax_action" or "ax_function" or "atspi_member");
                    b.Append("        new(WindowSubject.").Append(Pascal(s.Token)).Append(", WindowSystem.").Append(SystemMember(sys)).Append(", ")
                     .Append(r.Str("route") is { } id ? Q(id) : "null").Append(", ").Append(r.List("physical_route") is [var pr, ..] ? Q(pr) : "null").Append(", ")
                     .Append(Arr(r.List("requires"))).Append(", ").Append(Arr(native)).Append(", UnsupportedCause.").Append(cause).Append(", ")
                     .Append(r.Flag("verify") ? "true" : "false").Append(", ").Append(accessibility ? "true" : "false").AppendLine("),");
                }
        b.AppendLine("    ];\n");
        b.AppendLine("    public static IEnumerable<WindowRoute> Ladder(WindowSubject subject, WindowSystem system) =>");
        b.AppendLine("        All.Where(r => r.Subject == subject && r.System == system);\n");
        var tol = _window.Map("operations")!.Map("move_resize")!.Map("readback")!.Map("tolerance")!;
        b.AppendLine("    /// <summary>How far a placement read-back may differ from the request (pixels, or points on macOS).</summary>");
        b.AppendLine("    public static double PlacementTolerance(WindowSystem system) => system switch\n    {");
        b.Append("        WindowSystem.Windows => ").Append(Int(tol, "windows_px")).AppendLine(",");
        b.Append("        WindowSystem.MacOS => ").Append(Int(tol, "macos_points")).AppendLine(",");
        b.Append("        _ => ").Append(Int(tol, "linux_px")).AppendLine(",\n    };\n");
        b.AppendLine("    /// <summary>Platform requirements a route can name.</summary>");
        b.AppendLine("    public static string Requirement(string token) => token switch\n    {");
        foreach (var (k, v) in _window.Map("requirements")!.Entries()) b.Append("        ").Append(Q(k)).Append(" => ").Append(Q(Scalar(v))).AppendLine(",");
        b.AppendLine("        _ => \"\",\n    };\n}\n");
        var routeIds = subjects.SelectMany(s => WindowSystems.SelectMany(sys => s.Routes?.Get(sys).Items() ?? []))
            .Select(r => r.Str("route")).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        b.AppendLine("/// <summary>Every window-layer route id the spec names: backends switch on these, never on a string they typed.</summary>");
        b.AppendLine("internal static class WindowRouteIds\n{");
        foreach (var id in routeIds) b.Append("    public const string ").Append(Pascal(id)).Append(" = ").Append(Q(id)).AppendLine(";");
        b.AppendLine("}\n");
        b.AppendLine("/// <summary>The requirement tokens a window-layer route can name.</summary>");
        b.AppendLine("internal static class WindowRequirements\n{");
        foreach (var (k, _) in _window.Map("requirements")!.Entries()) b.Append("    public const string ").Append(Pascal(k)).Append(" = ").Append(Q(k)).AppendLine(";");
        b.AppendLine("}\n");

        var stateTokens = subjects.SelectMany(s => s.Node.Get("readback") is { } rb ? rb.List("state").Concat(rb.List("states")) : []).Distinct(StringComparer.Ordinal).ToList();
        b.AppendLine("/// <summary>Window states a read-back names.</summary>");
        b.AppendLine("internal enum WindowStateName\n{");
        foreach (var t in stateTokens) b.Append("    ").Append(Pascal(t)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("/// <summary>An operation's read-back: what proves it, and the states the proof names.</summary>");
        b.AppendLine("internal sealed record WindowReadback(WindowProof Proof, IReadOnlyList<WindowStateName> States);\n");
        b.AppendLine("internal static partial class WindowCatalog\n{");
        b.AppendLine("    /// <summary>The read-back of each operation (window-vocabulary.yaml operations.*.readback).</summary>");
        b.AppendLine("    public static WindowReadback? Readback(WindowSubject subject) => subject switch\n    {");
        foreach (var s in subjects.Where(s => s.Node.Get("readback")?.Str("proof") is not null))
        {
            var rb = s.Node.Get("readback")!;
            var states = rb.List("state").Concat(rb.List("states")).Select(t => "WindowStateName." + Pascal(t));
            b.Append("        WindowSubject.").Append(Pascal(s.Token)).Append(" => new(WindowProof.").Append(Pascal(rb.Str("proof")!)).Append(", [")
             .Append(string.Join(", ", states)).AppendLine("]),");
        }
        b.AppendLine("        _ => null,\n    };\n");
        b.AppendLine("    /// <summary>The accessibility actions an operation's accessibility routes run, in order (rules.accessibility_action).</summary>");
        b.AppendLine("    public static IReadOnlyList<AccessibleAction> AccessibilityActions(WindowSubject subject) => subject switch\n    {");
        foreach (var s in subjects.Where(s => s.Node.List("accessibility_action").Count > 0))
            b.Append("        WindowSubject.").Append(Pascal(s.Token)).Append(" => [").Append(string.Join(", ", s.Node.List("accessibility_action").Select(a => "AccessibleAction." + Pascal(a)))).AppendLine("],");
        b.AppendLine("        _ => [],\n    };\n}\n");
        b.AppendLine("/// <summary>Read-back budgets for window-layer writes, in milliseconds.</summary>");
        b.AppendLine("internal static partial class WindowTiming\n{");
        foreach (var (k, v) in _window.Map("timing")!.Entries())
            b.Append("    public const int ").Append(Pascal(k)).Append(" = ").Append(Int(v, "default")).AppendLine(";");
        b.AppendLine("}");
        return b.ToString();
    }

    private static string SystemMember(string system) => system switch
    {
        "windows" => "Windows",
        "linux_x11" => "LinuxX11",
        "linux_wayland" => "LinuxWayland",
        "macos" => "MacOS",
        _ => throw new InvalidOperationException($"Unknown window system '{system}'."),
    };

    // ---------------------------------------------------------------- effects and refusals across specs

    /// <summary>Effect tokens: the window spec's declared map, then any a physical route names that it lacks.</summary>
    private List<string> EffectTokens()
    {
        var list = _window.Map("effects")!.Entries().Select(e => e.Key).ToList();
        foreach (var (_, r) in _phys.Map("routes")!.Entries().Where(e => e.Key != "ladders"))
            foreach (var e in r.List("effects"))
                if (!list.Contains(e)) list.Add(e);
        return list;
    }

    /// <summary>Refusals from the physical spec, then the window spec's; a code declared twice is an error.</summary>
    private List<(string Key, string Meaning)> Refusals()
    {
        var list = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in new[] { _phys, _window })
            foreach (var (k, v) in spec.Map("refusals")!.Entries())
            {
                if (!seen.Add(k)) throw new InvalidOperationException($"Refusal '{k}' is declared in more than one spec.");
                list.Add((k, v.Str("meaning") ?? ""));
            }
        return list;
    }

    private void WindowMatrix(StringBuilder b)
    {
        b.AppendLine("\n## Window layer\n\nRoutes per window system; `✗` is unsupported (`os` or `compositor`).\n\n| Subject | Windows | Linux X11 | Linux Wayland | macOS |\n|---|---|---|---|---|");
        foreach (var s in WindowSubjects())
        {
            b.Append("| `").Append(s.Token).Append("` |");
            foreach (var sys in WindowSystems)
            {
                var routes = s.Routes?.Get(sys).Items().ToList() ?? [];
                var cells = routes.Select(r => r.Flag("unsupported") ? "✗ " + r.Str("cause") : (r.Str("route") ?? r.Str("physical_route")) + (r.Flag("verify") ? "*" : ""));
                b.Append(' ').Append(routes.Count == 0 ? "—" : string.Join(", ", cells)).Append(" |");
            }
            b.AppendLine();
        }
        var search = _a11y.Map("search")!.Map("native")!;
        var menus = _a11y.Map("menus")!;
        b.AppendLine("\n## Search and menus\n\n| | UIA | AT-SPI | AX |\n|---|---|---|---|");
        b.Append("| native search |");
        foreach (var os in AxOs)
        {
            var s = search.Get(os);
            var m = s is null ? [] : s.List("method").Concat(s.List("member")).ToList();
            b.Append(' ').Append(m.Count == 0 ? "walk" : string.Join(", ", s!.List("matches"))).Append(" |");
        }
        b.Append("\n| menu bar |");
        foreach (var os in AxOs) b.Append(' ').Append(menus.Map("bar")!.Get(os)?.Str("from") ?? "—").Append(" |");
        b.Append("\n| menu close |");
        foreach (var os in AxOs) b.Append(' ').Append(menus.Map("close")!.Get(os) is YamlMappingNode c && HasMechanism(c) ? "accessibility" : "key").Append(" |");
        b.AppendLine();
    }
}
