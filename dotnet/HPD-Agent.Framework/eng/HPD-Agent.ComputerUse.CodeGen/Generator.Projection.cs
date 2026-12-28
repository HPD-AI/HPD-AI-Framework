using System.Text;
using YamlDotNet.RepresentationModel;

namespace HPD.Agent.ComputerUse.CodeGen;

/// <summary>accessibility-vocabulary.yaml <c>projection</c>: the rules that build what the model is shown of a walked window.</summary>
internal sealed partial class Generator
{
    private static readonly string[] TrimGuards = ["root", "focused_path", "state", "surface", "landmark", "disambiguator"];
    private static readonly string[] EmptyFields = ["name", "description", "value"];

    /// <summary>accessibility-vocabulary.yaml <c>resolution</c>: which live element a ref means.</summary>
    private string Resolution()
    {
        var known = _a11y.Map("roles")!.Entries().Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var rows = (_a11y.Map("resolution") ?? throw new InvalidOperationException("accessibility-vocabulary.yaml needs resolution")).List("row_roles").ToList();
        if (rows.Count == 0 || rows.Any(r => !known.Contains(r))) throw new InvalidOperationException("resolution.row_roles needs canonical roles");
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>Which live element a ref means (accessibility-vocabulary.yaml <c>resolution</c>).</summary>");
        b.AppendLine("internal static class ResolutionRules\n{");
        b.AppendLine("    /// <summary>The containers an element among look-alikes is told apart by.</summary>");
        b.Append("    public static readonly Role[] RowRoles = [").Append(string.Join(", ", rows.Select(r => "Role." + Pascal(r)))).AppendLine("];");
        b.AppendLine("}");
        return b.ToString();
    }

    private string Projection()
    {
        var p = _a11y.Map("projection") ?? throw new InvalidOperationException("accessibility-vocabulary.yaml needs projection");
        var roles = _a11y.Map("roles")!.Entries().Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var states = _a11y.Map("states")!.Entries().Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        string Roles(YamlNode? n, string where) => "[" + string.Join(", ", (n is null ? [] : Yaml.Strings(n)).Select(r =>
            roles.Contains(r) ? "Role." + Pascal(r) : throw new InvalidOperationException($"projection.{where}: '{r}' is not a role"))) + "]";
        string States(YamlNode? n, string where) => "[" + string.Join(", ", (n is null ? [] : Yaml.Strings(n)).Select(s =>
            states.Contains(s) ? "State." + Pascal(s) : throw new InvalidOperationException($"projection.{where}: '{s}' is not a state"))) + "]";
        string Fields(YamlNode? n, string where) => Arr((n is null ? [] : Yaml.Strings(n)).Select(f =>
            EmptyFields.Contains(f) ? f : throw new InvalidOperationException($"projection.{where}: '{f}' is not one of {string.Join(", ", EmptyFields)}")));
        int Num(YamlMappingNode m, string key, string where) => int.Parse(m.Str(key) ?? throw new InvalidOperationException($"projection.{where}.{key} is required"), System.Globalization.CultureInfo.InvariantCulture);

        var fold = p.Map("fold")!;
        var deco = p.Map("decorative")!;
        var closed = p.Map("closed_menus")!;
        var runs = p.Map("runs")!;
        var budget = p.Map("budget")!;
        var priority = budget.Map("priority")!;
        var routed = new List<(string, SortedSet<string>)>();
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>What the structural budget never trims (projection.budget.never_trim).</summary>");
        b.AppendLine("internal enum TrimGuard\n{");
        foreach (var t in TrimGuards) b.Append("    ").Append(Pascal(t)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("/// <summary>Per OS, the actions every element has: they neither block a fold nor make an element actionable.</summary>");
        b.AppendLine("/// <param name=\"Detail\">The native detail key the actions are listed under; absent means they could not be read.</param>");
        b.AppendLine("/// <param name=\"UnderWeb\">Tokens that are ubiquitous only inside web content (a webarea or document ancestor).</param>");
        b.AppendLine("internal sealed record UbiquitousActions(string Detail, string[] Tokens, string[] UnderWeb);\n");
        b.AppendLine("/// <summary>The presentation rules (accessibility-vocabulary.yaml <c>projection</c>; TreeDistillation.Proposal.md).</summary>");
        b.AppendLine("internal static partial class ProjectionRules\n{");
        foreach (var rule in p.List("rules")) b.Append("    // ").AppendLine(rule);
        b.AppendLine();
        b.Append("    public static readonly Role[] FoldRoles = ").Append(Roles(fold.Get("roles"), "fold.roles")).AppendLine(";");
        b.Append("    public static readonly string[] FoldRequiresEmpty = ").Append(Fields(fold.Get("requires_empty"), "fold.requires_empty")).AppendLine(";");
        b.Append("    public const bool FoldRequiresNoStates = ").Append(fold.Flag("requires_no_states") ? "true" : "false").AppendLine(";");
        b.AppendLine("    /// <summary>States a fold, a run and the budget do not count as an element's own: where it is, not what it is.</summary>");
        b.Append("    public static readonly State[] VisibilityStates = ").Append(States(fold.Get("ignore_states"), "fold.ignore_states")).AppendLine(";\n");
        b.Append("    public static readonly Role[] DecorativeRoles = ").Append(Roles(deco.Get("roles"), "decorative.roles")).AppendLine(";");
        b.Append("    public static readonly string[] DecorativeRequiresEmpty = ").Append(Fields(deco.Get("requires_empty"), "decorative.requires_empty")).AppendLine(";\n");
        b.AppendLine("    public static UbiquitousActions Ubiquitous(AccessibilityPlatform platform) => platform switch\n    {");
        for (var i = 0; i < AxOs.Length; i++)
        {
            var u = p.Map("ubiquitous_actions")!.Map(AxOs[i]) ?? throw new InvalidOperationException($"projection.ubiquitous_actions.{AxOs[i]} is required");
            b.Append("        AccessibilityPlatform.").Append(PlatformName[i]).Append(" => new(").Append(Q(u.Str("detail")!)).Append(", ")
             .Append(Arr(u.List("tokens"))).Append(", ").Append(Arr(u.List("under_web"))).AppendLine("),");
        }
        b.AppendLine("        _ => new(\"actions\", [], []),\n    };\n");
        // The native action names the canonical routes use, per OS: with unrouted, any other action is ubiquitous.
        b.Append("    public const bool UnroutedActionsAreUbiquitous = ").Append(p.Map("ubiquitous_actions")!.Flag("unrouted") ? "true" : "false").AppendLine(";\n");
        b.AppendLine("    /// <summary>The native action (or pattern) names the canonical action routes use on an OS.</summary>");
        b.AppendLine("    public static IReadOnlySet<string> RoutedActions(AccessibilityPlatform platform) => platform switch\n    {");
        for (var i = 0; i < AxOs.Length; i++)
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var (_, action) in _a11y.Map("actions")!.Entries())
                foreach (var step in action.Get(AxOs[i])?.Get("route")?.Items() ?? [])
                {
                    if (step.Get("action") is YamlScalarNode a) names.Add(a.Value!);
                    if (step.Get("pattern") is YamlScalarNode pt) names.Add(pt.Value!);
                    foreach (var n in step.List("action_name")) names.Add(n);
                }
            b.Append("        AccessibilityPlatform.").Append(PlatformName[i]).Append(" => Routed").Append(PlatformName[i]).AppendLine(",");
            routed.Add((PlatformName[i], names));
        }
        b.AppendLine("        _ => new HashSet<string>(),\n    };\n");
        foreach (var (name, names) in routed)
            b.Append("    private static readonly HashSet<string> Routed").Append(name).Append(" = new(").Append(Arr(names)).AppendLine(", StringComparer.Ordinal);");
        b.AppendLine();
        b.Append("    public static readonly RoleKind[] DisambiguateKinds = [").Append(string.Join(", ", p.Map("disambiguate")!.List("kinds").Select(k => "RoleKind." + Pascal(k)))).AppendLine("];\n");
        b.Append("    public static readonly Role[] ClosedMenuRoles = ").Append(Roles(closed.Get("roles"), "closed_menus.roles")).AppendLine(";");
        b.AppendLine("    /// <summary>A menu is closed when every item under it has one of these states, or the menu has one of <see cref=\"ClosedStates\"/>.</summary>");
        b.Append("    public static readonly State[] ClosedWhenItems = ").Append(States(closed.Get("closed_when_items"), "closed_menus.closed_when_items")).AppendLine(";");
        b.Append("    public static readonly State[] ClosedStates = ").Append(States(closed.Get("or_states"), "closed_menus.or_states")).AppendLine(";\n");
        var skip = closed.Map("walk_skip") ?? throw new InvalidOperationException("projection.closed_menus.walk_skip is required");
        b.Append("    public static readonly Role[] WalkSkipRoles = ").Append(Roles(skip.Get("roles"), "closed_menus.walk_skip.roles")).AppendLine(";");
        b.Append("    public static readonly State[] WalkSkipStates = ").Append(States(skip.Get("when_states"), "closed_menus.walk_skip.when_states")).AppendLine(";\n");
        b.Append("    public static readonly Role[] WalkSkipNotUnder = ").Append(Roles(skip.Get("not_under"), "closed_menus.walk_skip.not_under")).AppendLine(";");
        b.Append("    /// <summary>A closed menu names its selected entries.</summary>\n    public const bool ClosedMenuNamesSelected = ").Append(closed.Flag("name_selected") ? "true" : "false").AppendLine(";\n");
        b.AppendLine("    /// <summary>Whether a walk reads only the child count of this node (a closed menu); never the walk's root, never under <see cref=\"WalkSkipNotUnder\"/>.</summary>");
        b.AppendLine("    public static bool WalkSkips(Role role, StateResolution states, bool root, Role? parent) =>");
        b.AppendLine("        !root && Array.IndexOf(WalkSkipRoles, role) >= 0 && Array.Exists(WalkSkipStates, states.Present.Contains)");
        b.AppendLine("        && !(parent is { } up && Array.IndexOf(WalkSkipNotUnder, up) >= 0);\n");
        var notRendered = p.Map("hidden") ?? throw new InvalidOperationException("projection.hidden is required");
        b.AppendLine("    /// <summary>An element in one of these states is not rendered: it and what it holds are counted at its parent.</summary>");
        b.Append("    public static readonly State[] HiddenStates = ").Append(States(notRendered.Get("states"), "hidden.states")).AppendLine(";");
        b.AppendLine("    /// <summary>These are not rendered when they have no width or no height.</summary>");
        b.Append("    public static readonly Role[] HiddenWhenZeroSize = ").Append(Roles(notRendered.Get("zero_size_roles"), "hidden.zero_size_roles")).AppendLine(";\n");
        var hidden = p.Map("hidden_documents") ?? throw new InvalidOperationException("projection.hidden_documents is required");
        b.AppendLine("    /// <summary>A document out of view outside the focused path is one line (a background tab).</summary>");
        b.Append("    public static readonly Role[] HiddenDocumentRoles = ").Append(Roles(hidden.Get("roles"), "hidden_documents.roles")).AppendLine(";");
        b.Append("    public static readonly State[] HiddenDocumentStates = ").Append(States(hidden.Get("when_states"), "hidden_documents.when_states")).AppendLine(";\n");
        var tabs = p.Map("closed_tabs") ?? throw new InvalidOperationException("projection.closed_tabs is required");
        b.AppendLine("    /// <summary>What such an element holds, all of it in one of these states, is one line while another beside it is the open one.</summary>");
        b.Append("    public static readonly Role[] ClosedTabRoles = ").Append(Roles(tabs.Get("roles"), "closed_tabs.roles")).AppendLine(";");
        b.Append("    public static readonly State[] ClosedTabInside = ").Append(States(tabs.Get("inside_states"), "closed_tabs.inside_states")).Append(", ClosedTabOpen = ").Append(States(tabs.Get("open_state"), "closed_tabs.open_state")).AppendLine(";\n");
        b.AppendLine("    /// <summary>What a tab that is not the open one holds is walked after everything else: the walk's limit then leaves out what the window does not show.</summary>");
        b.Append("    public static bool WalksLast(Role role, StateResolution states) => ").Append(tabs.Flag("walk_last") ? "Array.IndexOf(ClosedTabRoles, role) >= 0 && !Array.Exists(ClosedTabOpen, states.Present.Contains)" : "false").AppendLine(";\n");
        b.AppendLine("    /// <summary>A name that is exactly one control's and one of these elements' too is the control's.</summary>");
        b.Append("    public static readonly Role[] SearchYields = ").Append(Roles(_a11y.Map("search")!.Get("yields"), "search.yields")).AppendLine(";\n");
        b.Append("    public static readonly Role[] EchoRoles = ").Append(Roles(p.Map("echo")!.Get("roles"), "echo.roles")).AppendLine(";");
        b.AppendLine("    /// <summary>A button in one of these that repeats its name is the same control.</summary>");
        b.Append("    public static readonly Role[] EchoButtonIn = ").Append(Roles(p.Map("echo")!.Get("button_in"), "echo.button_in")).AppendLine(";");
        b.AppendLine("    /// <summary>A leaf in its parent's own role repeating the parent's name is an echo too.</summary>");
        b.Append("    public const bool EchoSameRoleAsParent = ").Append(p.Map("echo")!.Flag("same_role_as_parent") ? "true" : "false").AppendLine(";\n");
        b.Append("    public static readonly Role[] RunRoles = ").Append(Roles(runs.Get("roles"), "runs.roles")).AppendLine(";");
        b.Append("    public static readonly Role[] RunCollections = ").Append(Roles(runs.Get("in_collections"), "runs.in_collections")).AppendLine(";");
        b.Append("    public const int RunMin = ").Append(Num(runs, "min", "runs")).AppendLine(";");
        b.Append("    public const int RunHead = ").Append(Num(runs, "head", "runs")).AppendLine(";");
        b.Append("    public const int RunTail = ").Append(Num(runs, "tail", "runs")).AppendLine(";");
        b.Append("    public const int GivenRefResults = ").Append(Num(runs, "given_ref_results", "runs")).AppendLine(";\n");
        b.Append("    public const int OutlineMaxChars = ").Append(Num(budget, "outline_max_chars", "budget")).AppendLine(";");
        b.Append("    public const int BudgetChunk = ").Append(Num(budget, "chunk", "budget")).AppendLine(";");
        foreach (var k in new[] { "plain", "named", "actionable", "given_ref", "state" })
            b.Append("    public const int Priority").Append(Pascal(k)).Append(" = ").Append(Num(priority, k, "budget.priority")).AppendLine(";");
        b.Append("    public static readonly TrimGuard[] NeverTrim = [").Append(string.Join(", ", budget.List("never_trim").Select(t =>
            TrimGuards.Contains(t) ? "TrimGuard." + Pascal(t) : throw new InvalidOperationException($"projection.budget.never_trim: '{t}' is not a guard")))).AppendLine("];\n");
        AutomaticView(b, p.Map("automatic_view") ?? throw new InvalidOperationException("projection.automatic_view is required"), Roles, Num);
        b.Append("    public const int WalkMaxNodes = ").Append(Num(p.Map("walk")!, "max_nodes", "walk")).AppendLine(";");
        b.AppendLine("    /// <summary>An element in one of these states shows its description on its line, unless that repeats its name.</summary>");
        b.Append("    public static readonly State[] DescribeStates = ").Append(States((p.Map("describe") ?? throw new InvalidOperationException("projection.describe is required")).Get("when_states"), "describe.when_states")).AppendLine(";");
        b.AppendLine("    /// <summary>An interactive element without a name shows its description whatever its state.</summary>");
        b.Append("    public const bool DescribeUnnamed = ").Append(p.Map("describe")!.Flag("when_unnamed") ? "true" : "false").AppendLine(";\n");
        b.AppendLine("    /// <summary>Claims of the keyboard in this many separate children of one element: none is believed.</summary>");
        b.Append("    public const int OneFocusApart = ").Append(Num(p.Map("one_focus")!, "apart", "one_focus")).AppendLine(";");
        b.AppendLine("    /// <summary>What claims the keyboard right in one of these may only be its current item.</summary>");
        b.Append("    public static readonly Role[] CurrentItemIn = ").Append(Roles(p.Map("one_focus")!.Get("current_in"), "one_focus.current_in")).AppendLine(";");
        var near = p.Map("near_label")!;
        b.AppendLine("    /// <summary>Fields without a name get words to tell them apart when a window has this many.</summary>");
        b.Append("    public const int NearLabelMinFields = ").Append(Num(near, "min_fields", "near_label")).AppendLine(";");
        b.AppendLine("    /// <summary>Fields that get such words when they have no name.</summary>");
        b.Append("    public static readonly Role[] NearLabelFields = ").Append(Roles(near.Get("fields"), "near_label.fields")).AppendLine(";");
        b.AppendLine("    /// <summary>Elements whose name can say what an unnamed field beside them is.</summary>");
        b.Append("    public static readonly Role[] NearLabelSources = ").Append(Roles(near.Get("sources"), "near_label.sources")).AppendLine(";");
        b.AppendLine("    /// <summary>Fields whose words follow them; every other field's are before or above it.</summary>");
        b.AppendLine("    /// <summary>Without a word of their own or in them these are told apart by where they are.</summary>");
        b.Append("    public static readonly Role[] NearLabelPlaceOnly = ").Append(Roles(near.Get("place_only"), "near_label.place_only")).AppendLine(";");
        b.Append("    public static readonly Role[] NearLabelAfterRoles = ").Append(Roles(near.Get("after_roles"), "near_label.after_roles")).AppendLine(";");
        var row = near.Map("row")!;
        b.AppendLine("    /// <summary>What holds the parts of a row beside each other, and the parts whose name says what a box in the row is.</summary>");
        b.Append("    public static readonly Role[] NearLabelRowIn = ").Append(Roles(row.Get("in"), "near_label.row.in")).Append(", NearLabelRowWords = ").Append(Roles(row.Get("words"), "near_label.row.words")).AppendLine(";");
        b.AppendLine("    /// <summary>How far a label may be, in heights of the field.</summary>");
        b.Append("    public const int NearLabelAboveHeights = ").Append(Num(near, "above_heights", "near_label")).Append(", NearLabelBesideHeights = ").Append(Num(near, "beside_heights", "near_label")).AppendLine(";");
        b.Append("    public const int NearLabelMaxTextChars = ").Append(Num(near, "max_text_chars", "near_label")).AppendLine(";\n");
        var words = p.Map("query_text") ?? throw new InvalidOperationException("projection.query_text is required");
        b.AppendLine("    /// <summary>What a query finds in these roles is shown with the words right in it, in these, at most so many.</summary>");
        b.Append("    public static readonly Role[] QueryTextIn = ").Append(Roles(words.Get("in"), "query_text.in")).Append(", QueryTextRoles = ").Append(Roles(words.Get("roles"), "query_text.roles")).AppendLine(";");
        b.Append("    public const int QueryTextMax = ").Append(Num(words, "max", "query_text")).AppendLine(";\n");
        b.Append("    public const int ClipChars = ").Append(p.Str("clip_chars") ?? throw new InvalidOperationException("projection.clip_chars is required")).AppendLine(";\n}");
        return b.ToString();
    }

    private static readonly string[] PictureSigns = ["window_closed", "point", "scroll", "unread", "unsaid", "changed", "window_opened"];

    /// <summary>projection <c>automatic_view</c>: what an action's answer shows without being asked.</summary>
    private static void AutomaticView(StringBuilder b, YamlMappingNode auto, Func<YamlNode?, string, string> roles, Func<YamlMappingNode, string, string, int> num)
    {
        const string at = "automatic_view";
        var picture = auto.Map("picture") ?? throw new InvalidOperationException("projection.automatic_view.picture is required");
        string Signs(string key) => "[" + string.Join(", ", picture.List(key).Select(t => PictureSigns.Contains(t)
            ? "PictureSign." + Pascal(t) : throw new InvalidOperationException($"projection.automatic_view.picture.{key}: '{t}' is not one of {string.Join(", ", PictureSigns)}"))) + "]";
        void Number(string name, YamlMappingNode of, string key, string says)
        {
            b.Append("    /// <summary>").Append(says).AppendLine("</summary>");
            b.Append("    public const int ").Append(name).Append(" = ").Append(num(of, key, at)).AppendLine(";");
        }
        b.AppendLine("    /// <summary>What can be a reason for an action's answer to bring a picture, or not to.</summary>");
        b.Append("    public enum PictureSign { ").Append(string.Join(", ", PictureSigns.Select(Pascal))).AppendLine(" }");
        b.AppendLine("    /// <summary>The places an element can belong to, and what the rest of a window is told in lines of.</summary>");
        b.Append("    public static readonly Role[] ViewAreas = ").Append(roles(auto.Get("areas"), at + ".areas")).AppendLine(";");
        b.AppendLine("    /// <summary>Worked in, these are shown with the areas in them.</summary>");
        b.Append("    public static readonly Role[] ViewWholeAreas = ").Append(roles(auto.Get("whole_areas"), at + ".whole_areas")).AppendLine(";");
        Number("ViewAreaMinLines", auto, "area_min_lines", "A smaller area is shown with the one around it.");
        Number("ViewAround", auto, "around", "Items of a long run shown on each side of one worked on.");
        var priority = auto.Map("priority")!;
        Number("PriorityAt", priority, "at", "What was acted on, changed, or has the keyboard.");
        Number("PriorityNear", priority, "near", "What is in the same area, less one for each step away.");
        Number("PriorityBefore", priority, "before", "What was worked on earlier.");
        Number("ViewMaxChars", auto, "max_chars", "The window worked in.");
        var text = auto.Map("text_chars")!;
        Number("ViewTextCharsAt", text, "at", "How much of a text that was worked on is shown, in place of <see cref=\"ClipChars\"/>.");
        Number("ViewTextCharsNear", text, "near", "The same for one beside it.");
        Number("ViewNamesChars", auto, "names_chars", "The names of what an area told in a line holds.");
        Number("ViewBeforeKept", auto, "before_kept", "Elements worked on earlier that are still shown.");
        Number("ViewOtherWindowChars", auto, "other_window_chars", "Each window worked in before.");
        Number("ViewOtherWindows", auto, "other_windows", "Windows worked in before that are shown.");
        var table = auto.Map("table")!;
        Number("ViewTableRows", table, "rows", "Rows read around the cell worked on.");
        Number("ViewTableColumns", table, "columns", "Columns read around the cell worked on.");
        Number("ViewTableAbove", table, "above", "Rows of those above it, once it is too far down to read from the top.");
        b.Append("    public static readonly PictureSign[] PictureAfter = ").Append(Signs("after")).Append(", PictureNeverWhen = ").Append(Signs("never_when")).AppendLine(";");
        Number("PictureChangedTiles", picture, "changed_tiles", "Parts of the picture that look different, away from every change that was told.");
        Number("PictureCanvasTiles", picture, "canvas_tiles", "The same where a drawing fills much of the window.");
        b.Append("    public static readonly Role[] CanvasRoles = ").Append(roles(picture.Get("canvas_roles"), at + ".picture.canvas_roles")).AppendLine(";");
        Number("CanvasShare", picture, "canvas_share", "How much of its window such a drawing fills, in percent.");
        b.AppendLine();
    }
}
