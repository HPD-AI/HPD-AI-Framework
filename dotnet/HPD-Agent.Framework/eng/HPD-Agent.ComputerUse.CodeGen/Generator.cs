using System.Globalization;
using System.Text;
using YamlDotNet.RepresentationModel;

namespace HPD.Agent.ComputerUse.CodeGen;

/// <summary>
/// Turns the two vocabulary specs into C#: enums, lookups and
/// native rule tables, per-OS key codes, the route catalog and a capability
/// matrix. Everything emitted is plain data (switches and arrays) so the
/// harness stays trimmable and Native AOT compatible.
/// </summary>
internal sealed partial class Generator(string schemaDir, string header)
{
    private const string PublicNs = "HPD.Agent.ToolHarness.Computer.Vocabulary";
    private const string NativeNs = "HPD.Agent.ToolHarness.Computer.Vocabulary.Native";
    private static readonly string[] AxOs = ["uia", "atspi", "ax"];
    private static readonly string[] PlatformName = ["Uia", "Atspi", "Ax"];

    private readonly YamlMappingNode _a11y = Yaml.Load(Path.Combine(schemaDir, "accessibility-vocabulary.yaml"));
    private readonly YamlMappingNode _phys = Yaml.Load(Path.Combine(schemaDir, "physical-vocabulary.yaml"));
    private readonly YamlMappingNode _window = Yaml.Load(Path.Combine(schemaDir, "window-vocabulary.yaml"));

    public Dictionary<string, string> Generate()
    {
        var roles = _a11y.Map("roles")!.Entries().ToList();
        var states = _a11y.Map("states")!.Entries().ToList();
        var actions = _a11y.Map("actions")!.Entries().ToList();
        var properties = _a11y.Map("properties")!.Entries().ToList();
        var keys = ExpandKeys();
        var modifiers = _phys.Map("modifiers")!.Entries().Where(e => e.Key != "rules").ToList();
        var routes = _phys.Map("routes")!.Entries().Where(e => e.Key != "ladders").ToList();

        return new(StringComparer.Ordinal)
        {
            ["AccessibilityVocabulary.g.cs"] = AccessibilityVocabulary(roles, states, actions),
            ["NativeRoleRules.g.cs"] = RoleRules(roles),
            ["NativeStateRules.g.cs"] = StateRules(states),
            ["NativeActionRoutes.g.cs"] = ActionRoutes(actions),
            ["ActionReadback.g.cs"] = ActionReadback(actions),
            ["NativeErrors.g.cs"] = NativeErrors(),
            ["PropertyVocabulary.g.cs"] = PropertyVocabulary(properties),
            ["NativePropertySources.g.cs"] = PropertySources(properties),
            ["TableVocabulary.g.cs"] = TableVocabulary(),
            ["TextVocabulary.g.cs"] = TextVocabulary(),
            ["VirtualizationRules.g.cs"] = VirtualizationRules(),
            ["NativeReferences.g.cs"] = NativeReferences(roles, states, actions, properties),
            ["EventVocabulary.g.cs"] = EventVocabulary(),
            ["AtspiNumbers.g.cs"] = AtspiNumbers(),
            ["UiaEnums.g.cs"] = UiaEnums(roles),
            ["PhysicalVocabulary.g.cs"] = PhysicalVocabulary(keys, modifiers),
            ["NativeKeyCodes.g.cs"] = KeyCodes(keys, modifiers),
            ["InputRoutes.g.cs"] = InputRoutes(routes),
            ["ResultVocabulary.g.cs"] = ResultVocabulary(),
            ["ActRules.g.cs"] = ActVocabulary(),
            ["NativeMenus.g.cs"] = MenusAndSearch(),
            ["ProjectionRules.g.cs"] = Projection(),
            ["ResolutionRules.g.cs"] = Resolution(),
            ["WindowVocabulary.g.cs"] = WindowVocabulary(),
            ["WaylandProtocol.g.cs"] = WaylandProtocol(),
            ["ComputerVocabularyMatrix.g.md"] = Matrix(roles, actions, keys, routes),
        };
    }

    // ---------------------------------------------------------------- accessibility

    private string AccessibilityVocabulary(List<(string Key, YamlNode Value)> roles, List<(string Key, YamlNode Value)> states, List<(string Key, YamlNode Value)> actions)
    {
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>Canonical accessibility roles (ARIA names where ARIA has one).</summary>");
        b.AppendLine("internal enum Role\n{");
        foreach (var (k, v) in roles) b.Append("    /// <summary>").Append(Xml(v.Str("kind") ?? "")).Append(" role <c>").Append(k).AppendLine("</c>.</summary>").Append("    ").Append(Pascal(k)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("/// <summary>What a role is for: interactive roles get refs.</summary>");
        b.AppendLine("internal enum RoleKind\n{");
        foreach (var kind in roles.Select(r => r.Value.Str("kind") ?? "content").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) b.Append("    ").Append(Pascal(kind)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("internal static partial class RoleInfo\n{");
        b.AppendLine("    public static RoleKind Kind(Role role) => role switch\n    {");
        foreach (var (k, v) in roles) b.Append("        Role.").Append(Pascal(k)).Append(" => RoleKind.").Append(Pascal(v.Str("kind") ?? "content")).AppendLine(",");
        b.AppendLine("        _ => RoleKind.Content,\n    };\n");
        b.AppendLine("    public static string Token(Role role) => role switch\n    {");
        foreach (var (k, _) in roles) b.Append("        Role.").Append(Pascal(k)).Append(" => ").Append(Q(k)).AppendLine(",");
        b.AppendLine("        _ => \"unknown\",\n    };\n");
        b.AppendLine("    /// <summary>Parses a canonical token or alias, case-insensitively.</summary>");
        b.AppendLine("    public static bool TryParse(string? token, out Role role)\n    {\n        switch (token?.Trim().ToLowerInvariant())\n        {");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (k, v) in roles)
            foreach (var n in new[] { k }.Concat(v.List("aliases")).Where(n => seen.Add(n.ToLowerInvariant())))
                b.Append("            case ").Append(Q(n.ToLowerInvariant())).Append(": role = Role.").Append(Pascal(k)).AppendLine("; return true;");
        b.AppendLine("            default: role = Role.Unknown; return false;\n        }\n    }\n");
        b.AppendLine("    /// <summary>Roles that get a ref: an agent can act on them.</summary>");
        b.AppendLine("    public static bool IsInteractive(Role role) => Kind(role) == RoleKind.Interactive;\n}\n");

        b.AppendLine("/// <summary>Canonical state tokens; a state is reported only on positive native evidence.</summary>");
        b.AppendLine("internal enum State\n{");
        foreach (var (k, _) in states) b.Append("    ").Append(Pascal(k)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("internal static partial class StateInfo\n{");
        b.AppendLine("    public static string Token(State state) => state switch\n    {");
        foreach (var (k, _) in states) b.Append("        State.").Append(Pascal(k)).Append(" => ").Append(Q(k)).AppendLine(",");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(state)),\n    };\n");
        b.AppendLine("    public static bool TryParse(string? token, out State state)\n    {\n        switch (token?.Trim().ToLowerInvariant())\n        {");
        seen.Clear();
        foreach (var (k, v) in states)
            foreach (var n in new[] { k }.Concat(v.List("aliases")).Where(n => seen.Add(n.ToLowerInvariant())))
                b.Append("            case ").Append(Q(n)).Append(": state = State.").Append(Pascal(k)).AppendLine("; return true;");
        b.AppendLine("            default: state = default; return false;\n        }\n    }\n}\n");

        b.AppendLine("/// <summary>Semantic accessibility actions (no physical input).</summary>");
        b.AppendLine("internal enum AccessibleAction\n{");
        foreach (var (k, _) in actions) b.Append("    ").Append(Pascal(k)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("internal static partial class AccessibleActionInfo\n{");
        b.AppendLine("    public static string Token(AccessibleAction action) => action switch\n    {");
        foreach (var (k, _) in actions) b.Append("        AccessibleAction.").Append(Pascal(k)).Append(" => ").Append(Q(k)).AppendLine(",");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(action)),\n    };\n");
        b.AppendLine("    public static bool TryParse(string? token, out AccessibleAction action)\n    {\n        switch (token?.Trim().ToLowerInvariant())\n        {");
        seen.Clear();
        foreach (var (k, v) in actions)
            foreach (var n in new[] { k }.Concat(v.List("aliases")).Where(n => seen.Add(n.ToLowerInvariant())))
                b.Append("            case ").Append(Q(n)).Append(": action = AccessibleAction.").Append(Pascal(k)).AppendLine("; return true;");
        b.AppendLine("            default: action = default; return false;\n        }\n    }\n");
        b.AppendLine("    /// <summary>Actions defined as a sequence of other steps (read state, act, verify).</summary>");
        b.AppendLine("    public static bool IsComposite(AccessibleAction action) => action switch\n    {");
        foreach (var (k, v) in actions.Where(a => a.Value.Get("composite") is not null)) b.Append("        AccessibleAction.").Append(Pascal(k)).AppendLine(" => true,");
        b.AppendLine("        _ => false,\n    };\n}");
        return b.ToString();
    }

    private string RoleRules(List<(string Key, YamlNode Value)> roles)
    {
        var b = Begin(NativeNs, "using HPD.Agent.ToolHarness.Computer.Vocabulary;");
        b.AppendLine("/// <summary>Native role -> canonical role rules, in spec order. See <see cref=\"RoleResolver\"/>.</summary>");
        b.AppendLine("internal static class NativeRoleRules\n{");
        for (var i = 0; i < AxOs.Length; i++)
        {
            var os = AxOs[i];
            b.Append("    public static readonly RoleRule[] ").Append(PlatformName[i]).AppendLine(" =\n    [");
            foreach (var (role, v) in roles)
                foreach (var rule in v.Get(os).Items())
                {
                    var native = rule.Str(os == "uia" ? "control_type" : "role")!;
                    var when = Conditions(rule.Get("when").Items());
                    var unless = Conditions(rule.Get("unless").Items());
                    b.Append("        new(").Append(Q(native)).Append(", ").Append(Arr(rule.List("subrole"))).Append(", ")
                     .Append(CondArr(when)).Append(", ").Append(CondArr(unless)).Append(", Role.").Append(Pascal(role)).Append(", ")
                     .Append(rule.Str("variant") is { } var ? Q(var) : "null").Append(", ").Append(rule.Flag("verify") ? "true" : "false").AppendLine("),");
                }
            b.AppendLine("    ];\n");
        }
        b.AppendLine("    public static RoleRule[] For(AccessibilityPlatform platform) => platform switch\n    {");
        for (var i = 0; i < AxOs.Length; i++) b.Append("        AccessibilityPlatform.").Append(PlatformName[i]).Append(" => ").Append(PlatformName[i]).AppendLine(",");
        b.AppendLine("        _ => [],\n    };\n}");
        return b.ToString();
    }

    private string StateRules(List<(string Key, YamlNode Value)> states)
    {
        var b = Begin(NativeNs, "using HPD.Agent.ToolHarness.Computer.Vocabulary;");
        b.AppendLine("/// <summary>Native evidence -> canonical state rules. A state needs positive evidence; see <see cref=\"StateResolver\"/>.</summary>");
        b.AppendLine("internal static class NativeStateRules\n{");
        for (var i = 0; i < AxOs.Length; i++)
        {
            var os = AxOs[i];
            b.Append("    public static readonly StateRule[] ").Append(PlatformName[i]).AppendLine(" =\n    [");
            foreach (var (state, v) in states)
            foreach (var src in v.Get(os) is YamlSequenceNode rows ? rows.Children.OfType<YamlMappingNode>() : v.Get(os) is YamlMappingNode one ? [one] : [])
            {
                var all = new List<string>(); var any = new List<string>(); var natives = new List<string>(); var hooks = new List<string>(); var unsaid = new List<string>();
                foreach (var (k, val) in src.Entries())
                {
                    switch (k)
                    {
                        case "gate": all.AddRange(Conditions([val])); break;
                        case "property_true": all.Add(Cond("PropertyTrue", Scalar(val))); break;
                        case "property_equals": all.AddRange(val.Entries().Select(e => Cond("PropertyEquals", e.Key, Scalar(e.Value)))); break;
                        case "property_has_bit": all.AddRange(val.Entries().Select(e => Cond("PropertyHasBit", e.Key, LegacyStateBit(Scalar(e.Value))))); break;
                        case "state": all.AddRange(Yaml.Strings(val).Select(s => Cond("State", s))); break;
                        case "states": all.AddRange(Yaml.Strings(val).Select(s => Cond("State", s))); break;
                        case "not_states": all.AddRange(Yaml.Strings(val).Select(s => Cond("State", s, null, true))); break;
                        case "any_states": any.AddRange(Yaml.Strings(val).Select(s => Cond("State", s))); break;
                        case "role_is": natives.AddRange(Yaml.Strings(val)); break;
                        case "applies_to_roles": natives.AddRange(Yaml.Strings(val)); break;
                        case "attribute_equals": all.AddRange(val.Entries().Select(e => Cond("AttributeEquals", e.Key, Scalar(e.Value)))); break;
                        case "or": any.AddRange(val.Entries().Select(e => Cond("AttributeEquals", e.Key, Scalar(e.Value)))); break;
                        case "subrole": all.Add(Cond("Subrole", Scalar(val))); break;
                        case "not_settable": all.Add(Cond("AttributeSettable", Scalar(val), null, true)); break;
                        case "listed": all.Add(Cond("AttributeListed", Scalar(val))); break;
                        case "settable": all.Add(Cond("AttributeSettable", Scalar(val))); break;
                        // Known not to be told: every one of these holding makes the state unknown, not absent.
                        case "unsaid":
                            unsaid.AddRange(Yaml.Strings(val.Get("applies_to_roles")).Select(r => Cond("NativeRole", r)));
                            unsaid.AddRange(Yaml.Strings(val.Get("without_interface")).Select(n => Cond("Interface", n, null, true)));
                            if (unsaid.Count != 2) throw new InvalidOperationException($"states.{state}.{os}.unsaid: needs one native role and one interface.");
                            break;
                        case "computed": case "also": hooks.Add(Scalar(val)); break;
                    }
                }
                // `or` offers an alternative to the last attribute test (AX expanded: AXExpanded or AXDisclosing).
                if (src.Get("or") is not null && all.Count > 0) { any.Insert(0, all[^1]); all.RemoveAt(all.Count - 1); }
                // A row's applies_to narrows the state's (the radio row of checked applies to radio only).
                var rowRoles = src.List("applies_to");
                var stateRoles = v.List("applies_to");
                if (rowRoles.Count > 0 && stateRoles.Count > 0 && rowRoles.Any(r => !stateRoles.Contains(r)))
                    throw new InvalidOperationException($"states.{state}.{os}: a row's applies_to must be within the state's ({string.Join(", ", stateRoles)}).");
                var appliesTo = (rowRoles.Count > 0 ? rowRoles : stateRoles).Select(r => "Role." + Pascal(r));
                b.Append("        new(State.").Append(Pascal(state)).Append(", ").Append(CondArr(all)).Append(", ").Append(CondArr(any)).Append(", ")
                 .Append(Arr(natives)).Append(", [").Append(string.Join(", ", appliesTo)).Append("], ")
                 .Append(hooks.Count > 0 ? Q(string.Join("; ", hooks)) : "null").Append(", ").Append(src.Flag("verify") ? "true" : "false")
                 .Append(unsaid.Count > 0 ? $", Unsaid: {CondArr(unsaid)}" : "").AppendLine("),");
            }
            b.AppendLine("    ];\n");
        }
        b.AppendLine("    public static StateRule[] For(AccessibilityPlatform platform) => platform switch\n    {");
        for (var i = 0; i < AxOs.Length; i++) b.Append("        AccessibilityPlatform.").Append(PlatformName[i]).Append(" => ").Append(PlatformName[i]).AppendLine(",");
        b.AppendLine("        _ => [],\n    };\n}");
        return b.ToString();
    }

    private string ActionRoutes(List<(string Key, YamlNode Value)> actions)
    {
        var b = Begin(NativeNs, "using HPD.Agent.ToolHarness.Computer.Vocabulary;");
        b.AppendLine("/// <summary>Per-OS route ladders for each semantic action: try in order, first applicable wins.</summary>");
        b.AppendLine("internal static class NativeActionRoutes\n{");
        b.AppendLine("    public static readonly ActionRoute[] All =\n    [");
        foreach (var (action, v) in actions)
            for (var i = 0; i < AxOs.Length; i++)
            {
                if (v.Get(AxOs[i]) is not YamlMappingNode blk) continue;
                var steps = blk.Get("route").Items().Select(Step).ToList();
                var fg = blk.Str("foreground") switch { "yes" => "Yes", "may" => "May", _ => "No" };
                b.Append("        new(AccessibleAction.").Append(Pascal(action)).Append(", AccessibilityPlatform.").Append(PlatformName[i])
                 .Append(", [").Append(string.Join(", ", steps)).Append("], ForegroundEffect.").Append(fg).Append(blk.Str("selects_in") is { } within ? ", SelectsIn: Role." + Pascal(within) : "").Append(blk.Str("focus_first") is { } keyboard ? ", FocusFirst: Role." + Pascal(keyboard) : "").AppendLine("),");
            }
        b.AppendLine("    ];\n}");
        return b.ToString();
    }

    private static readonly string[] ReadbackProofs =
        ["none", "state_flips", "state_present", "state_absent", "value_equals", "value_increases", "value_decreases", "scroll_position_changes", "window_absent", "bounds_match"];

    private string ActionReadback(List<(string Key, YamlNode Value)> actions)
    {
        var stateNames = _a11y.Map("states")!.Entries().Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>How each action's effect is proven, from the spec's <c>readback</c> blocks; applied by <see cref=\"Readback\"/>.</summary>");
        b.AppendLine("internal static partial class ActionReadback\n{");
        b.AppendLine("    public static readonly ReadbackRule[] All =\n    [");
        foreach (var (action, v) in actions)
        {
            if (v.Get("composite") is not null) continue; // verified by its own steps
            var rb = v.Get("readback") as YamlMappingNode ?? throw new InvalidOperationException($"actions.{action}: needs a structured readback.");
            var proof = rb.Str("proof") ?? "";
            if (!ReadbackProofs.Contains(proof)) throw new InvalidOperationException($"actions.{action}.readback: unknown proof '{proof}'.");
            var states = rb.List("states").Concat(rb.Str("state") is { } one ? [one] : []).ToList();
            foreach (var st in states)
                if (!stateNames.Contains(st)) throw new InvalidOperationException($"actions.{action}.readback: '{st}' is not a canonical state.");
            b.Append("        new(AccessibleAction.").Append(Pascal(action)).Append(", ReadbackProof.").Append(Pascal(proof)).Append(", [")
             .Append(string.Join(", ", states.Select(st => "State." + Pascal(st)))).Append("], ")
             .Append(rb.Str("secure") == "unverifiable" ? "true" : "false").Append(", ")
             .Append(rb.Str("note") is { } note ? Q(note) : "null");
            if (proof == "bounds_match")
            {
                var part = rb.Str("part") is "position" or "size" ? rb.Str("part")! : throw new InvalidOperationException($"actions.{action}.readback: bounds_match needs part: position|size.");
                var tol = double.TryParse(rb.Str("tolerance"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) ? t : throw new InvalidOperationException($"actions.{action}.readback: bounds_match needs a tolerance.");
                b.Append(", Part: ").Append(Q(part)).Append(", Tolerance: ").Append(tol.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            b.AppendLine("),");
        }
        b.AppendLine("    ];\n");
        b.AppendLine("    /// <summary>The read-back rule of an action, or null for a composite action (check, uncheck).</summary>");
        b.AppendLine("    public static ReadbackRule? For(AccessibleAction action) => action switch\n    {");
        var i = 0;
        foreach (var (action, v) in actions)
        {
            if (v.Get("composite") is not null) continue;
            b.Append("        AccessibleAction.").Append(Pascal(action)).Append(" => All[").Append(i++.ToString(System.Globalization.CultureInfo.InvariantCulture)).AppendLine("],");
        }
        b.AppendLine("        _ => null,\n    };\n");

        b.AppendLine("    /// <summary>Whether a disabled element is refused for this action (spec <c>disabled: refuse</c>), unless its enabled state means nothing yet (<c>disabled_unread</c>).</summary>");
        b.AppendLine("    public static bool RefusesDisabled(AccessibleAction action, AccessibilityPlatform platform, Role role) => action switch\n    {");
        foreach (var (action, v) in actions)
        {
            if (v.Str("disabled") is not { } disabled) continue;
            if (disabled != "refuse") throw new InvalidOperationException($"actions.{action}: disabled must be 'refuse'.");
            var unread = new List<string>();
            for (var os = 0; os < AxOs.Length; os++)
                if (v.Get("disabled_unread")?.List(AxOs[os]).ToList() is { Count: > 0 } roles)
                    unread.Add($"platform == AccessibilityPlatform.{PlatformName[os]} && role is {string.Join(" or ", roles.Select(r => "Role." + Pascal(r)))}");
            b.Append("        AccessibleAction.").Append(Pascal(action)).Append(" => ")
             .Append(unread.Count == 0 ? "true" : $"!({string.Join(" || ", unread)})").AppendLine(",");
        }
        b.AppendLine("        _ => false,\n    };\n");

        // Composites (check, uncheck): the shared executor runs them (CompositeAction.RunAsync).
        b.AppendLine("    /// <summary>The composite rule of check/uncheck (spec actions.*.composite), or null for a plain action.</summary>");
        b.AppendLine("    public static CompositeRule? Composite(AccessibleAction action) => action switch\n    {");
        foreach (var (action, v) in actions)
        {
            if (v.Get("composite") is not YamlMappingNode comp) continue;
            var want = comp.Str("want") switch { "on" => "true", "off" => "false", var x => throw new InvalidOperationException($"actions.{action}.composite.want: '{x}' (quote on/off: YAML 1.1 reads them as booleans).") };
            string Acts(IEnumerable<string> names) => "[" + string.Join(", ", names.Select(n => actions.Any(a => a.Key == n && a.Value.Get("composite") is null)
                ? "AccessibleAction." + Pascal(n) : throw new InvalidOperationException($"actions.{action}.composite: '{n}' is not a plain action."))) + "]";
            var radio = comp.Str("radio") == "refuse" ? "null" : Acts(comp.List("radio"));
            b.Append("        AccessibleAction.").Append(Pascal(action)).Append(" => new(AccessibleAction.").Append(Pascal(action)).Append(", ").Append(want)
             .Append(", ").Append(Acts(comp.List("steps"))).Append(", ").Append(radio).AppendLine("),");
        }
        b.AppendLine("        _ => null,\n    };\n}");
        return b.ToString();
    }

    private string NativeErrors()
    {
        var errors = _a11y.Map("errors") ?? throw new InvalidOperationException("errors is required.");
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>How a failed native call reads as evidence (spec errors): absent, gone or unknown. Unlisted = null (the backend reports unknown).</summary>");
        b.AppendLine("internal static class NativeErrors\n{");
        foreach (var (os, method, keyType) in new[] { ("uia", "Uia", "uint"), ("atspi", "Atspi", "string"), ("ax", "Ax", "string") })
        {
            b.Append("    public static (EvidenceKind Kind, string Reason)? ").Append(method).Append('(').Append(keyType).AppendLine(" code) => code switch\n    {");
            foreach (var row in errors.Get(os).Items())
            {
                var code = row.Str("code") ?? throw new InvalidOperationException($"errors.{os}: a row without code.");
                var key = os == "uia" ? code + "u" : Q(code);
                var (kind, reason) = row.Str("means") switch
                {
                    "absent" => ("EvidenceKind.Absent", row.Str("reason") ?? "not supported"),
                    "gone" => ("EvidenceKind.Absent", "gone"),
                    "unknown" => ("EvidenceKind.Unknown", row.Str("reason") ?? "unknown"),
                    var m => throw new InvalidOperationException($"errors.{os}.{code}: unknown means '{m}'."),
                };
                b.Append("        ").Append(key).Append(" => (").Append(kind).Append(", ").Append(Q(reason)).AppendLine("),");
            }
            b.AppendLine("        _ => null,\n    };\n");
        }
        b.AppendLine("}");
        return b.ToString();
    }

    // ---------------------------------------------------------------- events

    private string EventVocabulary()
    {
        var events = _a11y.Map("events")!;
        var kinds = events.Map("kinds")!.Entries().ToList();
        var settle = events.Map("settle") ?? throw new InvalidOperationException("events.settle is required.");
        var awareness = events.Map("awareness") ?? throw new InvalidOperationException("events.awareness is required.");
        int Positive(string key, YamlDotNet.RepresentationModel.YamlMappingNode? of = null) => int.TryParse((of ?? settle).Str(key), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0
            ? n : throw new InvalidOperationException($"events.{(of is null ? "settle" : "awareness")}.{key}: a positive integer is required.");

        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>Canonical change signals. An event is a dirty bit, never data: re-read on it (spec events.rules).</summary>");
        b.AppendLine("internal enum EventKind\n{");
        foreach (var (k, v) in kinds)
            b.Append("    /// <summary><c>").Append(k).Append("</c>").Append(v.Str("note") is { } n ? ": " + Xml(n) : "").AppendLine("</summary>").Append("    ").Append(Pascal(k)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("internal static partial class EventInfo\n{");
        b.AppendLine("    public static readonly EventKind[] All = [" + string.Join(", ", kinds.Select(k => "EventKind." + Pascal(k.Key))) + "];\n");
        b.AppendLine("    public static string Token(EventKind kind) => kind switch\n    {");
        foreach (var (k, _) in kinds) b.Append("        EventKind.").Append(Pascal(k)).Append(" => ").Append(Q(k)).AppendLine(",");
        b.AppendLine("        _ => kind.ToString(),\n    };\n");
        b.AppendLine("    /// <summary>Settled = a change after the input, then this long with no further change (spec events.settle.quiet_ms).</summary>");
        b.Append("    public static readonly TimeSpan SettleQuiet = TimeSpan.FromMilliseconds(").Append(Positive("quiet_ms")).AppendLine(");\n");
        b.AppendLine("    /// <summary>More queued signals than this: every app is marked dirty instead of trusting a partial count (spec events.settle.backlog_limit).</summary>");
        b.Append("    public static readonly int BacklogLimit = ").Append(Positive("backlog_limit")).AppendLine(";\n");
        void Awareness(string doc, string type, string name, string value) =>
            b.Append("    /// <summary>").Append(doc).AppendLine(" (spec events.awareness).</summary>").Append("    public ").Append(type).Append(' ').Append(name).Append(" = ").Append(value).AppendLine(";\n");
        Awareness("The most characters a note about the desktop holds", "const int", "NoteMaxChars", Positive("note_max_chars", awareness).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Awareness("The most lines a note about the desktop holds", "const int", "NoteMaxLines", Positive("note_max_lines", awareness).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Awareness("An element that changed in this many notes in a row is left out until it stops", "const int", "NoteRepeats", Positive("repeats", awareness).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Awareness("Announcements remembered until every conversation was told", "const int", "AnnouncementsKept", Positive("announcements_kept", awareness).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Awareness("A window read this recently is not read again for a note", "static readonly TimeSpan", "ReadGap", $"TimeSpan.FromMilliseconds({Positive("read_gap_ms", awareness)})");
        Awareness("The longest the desktop is watched during one model call", "static readonly TimeSpan", "WatchLimit", $"TimeSpan.FromMilliseconds({Positive("watch_limit_ms", awareness)})");
        b.AppendLine("    /// <summary>The native events behind each kind, per OS.</summary>");
        // AT-SPI: Object:StateChanged -> signal interface org.a11y.atspi.Event.Object, member StateChanged,
        // registry registration object:state-changed (Focus:Focus registers as focus:).
        var atspiNames = kinds.SelectMany(k => Yaml.Strings(k.Value.Get("atspi")?.Get("atspi_event"))).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        b.AppendLine("    /// <summary>An AT-SPI event's D-Bus signal (interface, member) and its registry registration name.</summary>");
        b.AppendLine("    public static (string Interface, string Member, string Registration)? AtspiSignal(string native) => native switch\n    {");
        foreach (var n in atspiNames)
        {
            var colon = n.IndexOf(':', StringComparison.Ordinal);
            if (colon < 1) throw new InvalidOperationException($"events: AT-SPI event '{n}' is not Class:Member.");
            var (cls, member) = (n[..colon], n[(colon + 1)..]);
            var kebab = string.Concat(member.Select((c, i) => char.IsUpper(c) && i > 0 ? "-" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
            var registration = cls == "Focus" ? "focus:" : $"{cls.ToLowerInvariant()}:{kebab}";
            b.Append("        ").Append(Q(n)).Append(" => (").Append(Q("org.a11y.atspi.Event." + cls)).Append(", ").Append(Q(member)).Append(", ").Append(Q(registration)).AppendLine("),");
        }
        b.AppendLine("        _ => null,\n    };\n");
        b.AppendLine("    public static IEnumerable<NativeEventSource> Sources(AccessibilityPlatform platform, EventKind kind) =>");
        b.AppendLine("        NativeEventSources.All.Where(s => s.Platform == platform && s.Kind == kind);\n}");
        b.AppendLine();
        return b.ToString() + NativeEventTable(kinds);
    }

    private static string NativeEventTable(List<(string Key, YamlNode Value)> kinds)
    {
        var b = new System.Text.StringBuilder();
        b.AppendLine("/// <summary>Per-OS native events of each canonical kind.</summary>");
        b.AppendLine("internal static class NativeEventSources\n{");
        b.AppendLine("    public static readonly NativeEventSource[] All =\n    [");
        for (var i = 0; i < AxOs.Length; i++)
            foreach (var (k, v) in kinds)
            {
                if (v.Get(AxOs[i]) is not YamlMappingNode blk) throw new InvalidOperationException($"events.kinds.{k}.{AxOs[i]}: missing.");
                var (mech, names) = AxOs[i] switch
                {
                    "uia" when blk.Str("property") is { } prop => ("UiaPropertyChanged", new List<string> { prop }),
                    "uia" when blk.Str("win32") is not null => ("WinEvent", new List<string> { blk.Str("event") ?? throw new InvalidOperationException($"events.kinds.{k}.uia: win32 needs event.") }),
                    "uia" => ("UiaEvent", Yaml.Strings(blk.Get("uia_event"))),
                    "atspi" => ("AtspiSignal", Yaml.Strings(blk.Get("atspi_event"))),
                    _ => ("AxNotification", Yaml.Strings(blk.Get("ax_notification"))),
                };
                if (names.Count == 0) throw new InvalidOperationException($"events.kinds.{k}.{AxOs[i]}: no native event.");
                // UIA registers focus, structure and any-property events with their own handler types:
                // one source per handler kind, so a backend never special-cases event names.
                var groups = mech == "UiaEvent"
                    ? names.GroupBy(n => n switch { "AutomationFocusChanged" => "UiaFocusChanged", "StructureChanged" => "UiaStructureChanged", "AutomationPropertyChanged" => "UiaAnyPropertyChanged", _ => "UiaEvent" })
                           .Select(gr => (Mech: gr.Key, Names: gr.ToList())).ToList()
                    : [(Mech: mech, Names: names)];
                foreach (var (gm, gn) in groups)
                    b.Append("        new(EventKind.").Append(Pascal(k)).Append(", AccessibilityPlatform.").Append(PlatformName[i]).Append(", EventMechanism.").Append(gm)
                     .Append(", ").Append(Arr(gn)).Append(", ").Append(blk.Flag("verify") ? "true" : "false").AppendLine("),");
            }
        b.AppendLine("    ];\n}");
        return b.ToString();
    }

    // ---------------------------------------------------------------- properties

    /// <summary>The value of an MSAA STATE_SYSTEM_* bit, from the pinned metadata snapshot; unknown names are refused.</summary>
    private string LegacyStateBit(string name) =>
        File.ReadAllLines(Path.Combine(schemaDir, "uia_legacy_state_bits.txt")).Select(l => l.Split(' ', 2)).FirstOrDefault(p => p[0] == name) is { } hit
            ? hit[1].Trim()
            : throw new InvalidOperationException($"'{name}' is not a STATE_SYSTEM_* bit in uia_legacy_state_bits.txt.");

    private static readonly string[] PropertyTypes = ["text", "number", "integer", "rect", "range", "url"];
    private static readonly string[] SourceKinds = ["property", "method", "attribute", "computed", "function"];

    private string PropertyVocabulary(List<(string Key, YamlNode Value)> properties)
    {
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>Canonical element properties, read through the generated per-OS sources.</summary>");
        b.AppendLine("internal enum Property\n{");
        foreach (var (k, v) in properties)
            b.Append("    /// <summary><c>").Append(k).Append("</c> (").Append(v.Str("type")).AppendLine(").</summary>").Append("    ").Append(Pascal(k)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("internal static partial class PropertyInfo\n{");
        b.AppendLine("    public static readonly Property[] All = [" + string.Join(", ", properties.Select(p => "Property." + Pascal(p.Key))) + "];\n");
        b.AppendLine("    public static string Token(Property property) => property switch\n    {");
        foreach (var (k, _) in properties) b.Append("        Property.").Append(Pascal(k)).Append(" => ").Append(Q(k)).AppendLine(",");
        b.AppendLine("        _ => property.ToString(),\n    };\n");
        b.AppendLine("    public static PropertyType Type(Property property) => property switch\n    {");
        foreach (var (k, v) in properties)
        {
            var type = v.Str("type") ?? "";
            if (!PropertyTypes.Contains(type)) throw new InvalidOperationException($"properties.{k}: unknown type '{type}'.");
            b.Append("        Property.").Append(Pascal(k)).Append(" => PropertyType.").Append(Pascal(type)).AppendLine(",");
        }
        b.AppendLine("        _ => PropertyType.Text,\n    };\n");
        b.AppendLine("    /// <summary>Never read for an element with state secure (spec <c>secure: never_read</c>).</summary>");
        b.AppendLine("    public static bool NeverReadWhenSecure(Property property) => property is " +
            (properties.Where(p => p.Value.Str("secure") == "never_read").Select(p => "Property." + Pascal(p.Key)).DefaultIfEmpty("(Property)(-1)").Aggregate((x, y) => x + " or " + y)) + ";\n");
        b.AppendLine("    public static bool TryParse(string token, out Property property)\n    {");
        b.AppendLine("        switch (token)\n        {");
        foreach (var (k, _) in properties) b.Append("            case ").Append(Q(k)).Append(": property = Property.").Append(Pascal(k)).AppendLine("; return true;");
        b.AppendLine("            default: property = default; return false;\n        }\n    }\n}");
        return b.ToString();
    }

    private string PropertySources(List<(string Key, YamlNode Value)> properties)
    {
        var b = Begin(NativeNs, "using HPD.Agent.ToolHarness.Computer.Vocabulary;");
        b.AppendLine("/// <summary>Per-OS sources of each canonical property, in the order they are tried.</summary>");
        b.AppendLine("internal static class NativePropertySources\n{");
        b.AppendLine("    public static readonly PropertySource[] All =\n    [");
        foreach (var (k, v) in properties)
            for (var i = 0; i < AxOs.Length; i++)
                foreach (var src in v.Get(AxOs[i]).Items())
                {
                    var kind = SourceKinds.FirstOrDefault(sk => src.Get(sk) is not null) ?? throw new InvalidOperationException($"properties.{k}.{AxOs[i]}: source without a member.");
                    var members = Yaml.Strings(src.Get(kind));
                    var gate = src.Get("gate") is YamlMappingNode gm && gm.Entries().FirstOrDefault() is var ge && ge.Key is not null
                        ? Cond(ge.Key switch { "pattern" => "Pattern", "interface" => "Interface", "native_role" => "NativeRole", "state" => "State", _ => throw new InvalidOperationException($"properties.{k}: unknown gate '{ge.Key}'.") }, Scalar(ge.Value))
                        : "null";
                    b.Append("        new(Property.").Append(Pascal(k)).Append(", AccessibilityPlatform.").Append(PlatformName[i])
                     .Append(", PropertySourceKind.").Append(Pascal(kind)).Append(", ").Append(Arr(members)).Append(", ")
                     .Append(src.Str("key") is { } key ? Q(key) : "null").Append(", ").Append(gate).Append(", ")
                     .Append(src.Str("decode") is { } dec ? Q(dec) : "null").Append(", ")
                     .Append(src.Flag("count") ? "true" : "false").Append(", ").Append(src.Flag("verify") ? "true" : "false")
                     .Append(src.Get("not_native_roles") is { } except ? ", " + Arr(Yaml.Strings(except)) : "").AppendLine("),");
                }
        b.AppendLine("    ];\n");
        b.AppendLine("    public static IEnumerable<PropertySource> For(AccessibilityPlatform platform, Property property) =>");
        b.AppendLine("        All.Where(s => s.Platform == platform && s.Property == property);\n}");
        return b.ToString();
    }

    // ---------------------------------------------------------------- tables

    private static readonly string[] TableResults = ["text", "texts", "indexes"];

    private string TableVocabulary()
    {
        var ops = _a11y.Map("tables")!.Map("operations")!.Entries().ToList();
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>Operations that read a table without walking it.</summary>");
        b.AppendLine("internal enum TableOperation\n{");
        foreach (var (k, v) in ops)
            b.Append("    /// <summary><c>").Append(k).Append("</c>").Append(v.Str("note") is { } n ? ": " + Xml(n) : "").AppendLine("</summary>").Append("    ").Append(Pascal(k)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("internal static partial class TableOperationInfo\n{");
        b.AppendLine("    public static readonly TableOperation[] All = [" + string.Join(", ", ops.Select(o => "TableOperation." + Pascal(o.Key))) + "];\n");
        b.AppendLine("    public static string Token(TableOperation operation) => operation switch\n    {");
        foreach (var (k, _) in ops) b.Append("        TableOperation.").Append(Pascal(k)).Append(" => ").Append(Q(k)).AppendLine(",");
        b.AppendLine("        _ => operation.ToString(),\n    };\n");
        b.AppendLine("    public static TableResult Returns(TableOperation operation) => operation switch\n    {");
        foreach (var (k, v) in ops)
        {
            var r = v.Str("returns") ?? "";
            if (!TableResults.Contains(r)) throw new InvalidOperationException($"tables.operations.{k}: unknown returns '{r}'.");
            b.Append("        TableOperation.").Append(Pascal(k)).Append(" => TableResult.").Append(Pascal(r)).AppendLine(",");
        }
        b.AppendLine("        _ => TableResult.Texts,\n    };\n");
        b.AppendLine("    public static bool TryParse(string token, out TableOperation operation)\n    {");
        b.AppendLine("        switch (token)\n        {");
        foreach (var (k, _) in ops) b.Append("            case ").Append(Q(k)).Append(": operation = TableOperation.").Append(Pascal(k)).AppendLine("; return true;");
        b.AppendLine("            default: operation = default; return false;\n        }\n    }\n}\n");

        b.AppendLine("/// <summary>Per-OS steps of each table operation, in the order they are tried.</summary>");
        b.AppendLine("internal static class NativeTableRoutes\n{");
        b.AppendLine("    public static readonly TableRoute[] All =\n    [");
        string Axis(YamlNode st, string key) => st.Str(key) switch
        {
            null => "null",
            "row" => "TableAxis.Row",
            "column" => "TableAxis.Column",
            var x => throw new InvalidOperationException($"tables: '{key}: {x}' must be row or column."),
        };
        foreach (var (k, v) in ops)
            for (var i = 0; i < AxOs.Length; i++)
                foreach (var st in v.Get(AxOs[i]).Items())
                {
                    var (kind, member) = st.Str("call") is { } c ? ("Call", c)
                        : st.Str("parameterized_attribute") is { } pa ? ("ParameterizedAttribute", pa)
                        : st.Str("attribute") is { } at ? ("Attribute", at)
                        : throw new InvalidOperationException($"tables.operations.{k}.{AxOs[i]}: a step names no member.");
                    var owner = st.Str("pattern") ?? st.Str("interface");
                    if (kind == "Call" && owner is null) throw new InvalidOperationException($"tables.operations.{k}.{AxOs[i]}: a call needs its pattern or interface.");
                    b.Append("        new(TableOperation.").Append(Pascal(k)).Append(", AccessibilityPlatform.").Append(PlatformName[i])
                     .Append(", TableMemberKind.").Append(kind).Append(", ").Append(owner is null ? "null" : Q(owner)).Append(", ").Append(Q(member))
                     .Append(", ").Append(Axis(st, "per")).Append(", ").Append(Axis(st, "at")).Append(", ")
                     .Append(st.Str("then") is { } th ? Q(th) : "null").Append(", ").Append(Axis(st, "then_at")).Append(", ")
                     .Append(st.Flag("verify") ? "true" : "false").AppendLine("),");
                }
        b.AppendLine("    ];\n");
        b.AppendLine("    public static IEnumerable<TableRoute> For(AccessibilityPlatform platform, TableOperation operation) =>");
        b.AppendLine("        All.Where(r => r.Platform == platform && r.Operation == operation);\n}");
        var borders = _a11y.Map("tables")!.Map("borders")?.Map("atspi") ?? throw new InvalidOperationException("tables.borders.atspi is required.");
        string Border(string key) => Q(borders.Str(key) ?? throw new InvalidOperationException($"tables.borders.atspi.{key} is required."));
        b.AppendLine("\n/// <summary>The attributes of a cell that say what lines are around it (spec <c>tables.borders</c>).</summary>");
        b.AppendLine("internal static class AtspiCellBorders\n{");
        b.Append("    public static readonly (string Side, string Attribute)[] Sides = [").Append(string.Join(", ", new[] { "left", "right", "top", "bottom" }.Select(s => $"({Q(s)}, {Border(s)})"))).AppendLine("];");
        b.Append("    public const string Width = ").Append(Border("width")).Append(", Inner = ").Append(Border("inner")).Append(", Color = ").Append(Border("color")).AppendLine(";\n}");
        return b.ToString();
    }

    // ---------------------------------------------------------------- virtualization

    private string VirtualizationRules()
    {
        var v = _a11y.Map("virtualization")!;
        var probe = int.Parse(v.Str("max_probe") ?? throw new InvalidOperationException("virtualization.max_probe missing."), CultureInfo.InvariantCulture);
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>Bounds on virtualized containers (spec <c>virtualization</c>).</summary>");
        b.AppendLine("internal static partial class VirtualizationInfo\n{");
        b.AppendLine("    /// <summary>The most children read from a virtualized container (spec <c>max_probe</c>).</summary>");
        b.Append("    public const int MaxProbe = ").Append(probe.ToString(CultureInfo.InvariantCulture)).AppendLine(";\n");
        var collections = v.List("collections");
        if (collections.Count == 0) throw new InvalidOperationException("virtualization.collections missing.");
        b.AppendLine("    /// <summary>The roles that can be virtualized (spec <c>collections</c>): detection is never asked of any other.</summary>");
        b.Append("    public static readonly Role[] Collections = [").Append(string.Join(", ", collections.Select(r => "Role." + Pascal(r)))).AppendLine("];\n}\n");
        b.AppendLine("/// <summary>Per-OS conditions that mark a container virtualized; any one holding is enough.</summary>");
        b.AppendLine("internal static class NativeVirtualization\n{");
        b.AppendLine("    public static NativeCondition[] Detect(AccessibilityPlatform platform) => platform switch\n    {");
        for (var i = 0; i < AxOs.Length; i++)
        {
            var conds = Conditions(v.Map("detect")!.Get(AxOs[i]).Items());
            if (conds.Count == 0) throw new InvalidOperationException($"virtualization.detect.{AxOs[i]}: no conditions.");
            b.Append("        AccessibilityPlatform.").Append(PlatformName[i]).Append(" => ").Append(CondArr(conds)).AppendLine(",");
        }
        b.AppendLine("        _ => [],\n    };\n}");
        return b.ToString();
    }

    // ---------------------------------------------------------------- text

    private static readonly string[] TextResults = ["count", "text", "range", "offset", "rect", "pieces", "none"];
    private static readonly (string Key, string Kind)[] TextMembers =
        [("call", "Call"), ("property", "Property"), ("parameterized_attribute", "ParameterizedAttribute"), ("write_attribute", "WriteAttribute"), ("attribute", "Attribute")];

    private string TextVocabulary()
    {
        var ops = _a11y.Map("text")!.Map("operations")!.Entries().ToList();
        var names = ops.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>Text operations; offsets and lengths are code points (spec <c>text.units</c>).</summary>");
        b.AppendLine("internal enum TextOperation\n{");
        foreach (var (k, v) in ops) b.Append("    /// <summary><c>").Append(k).AppendLine("</c></summary>").Append("    ").Append(Pascal(k)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("internal static partial class TextOperationInfo\n{");
        b.AppendLine("    public static readonly TextOperation[] All = [" + string.Join(", ", ops.Select(o => "TextOperation." + Pascal(o.Key))) + "];\n");
        b.AppendLine("    public static string Token(TextOperation operation) => operation switch\n    {");
        foreach (var (k, _) in ops) b.Append("        TextOperation.").Append(Pascal(k)).Append(" => ").Append(Q(k)).AppendLine(",");
        b.AppendLine("        _ => operation.ToString(),\n    };\n");
        b.AppendLine("    public static TextResult Returns(TextOperation operation) => operation switch\n    {");
        foreach (var (k, v) in ops)
        {
            var r = v.Str("returns") ?? "";
            if (!TextResults.Contains(r)) throw new InvalidOperationException($"text.operations.{k}: unknown returns '{r}'.");
            b.Append("        TextOperation.").Append(Pascal(k)).Append(" => TextResult.").Append(Pascal(r)).AppendLine(",");
        }
        b.AppendLine("        _ => TextResult.Text,\n    };\n");
        b.AppendLine("    /// <summary>The reading operation that proves a write (spec <c>proof</c>); null for a read.</summary>");
        b.AppendLine("    public static TextOperation? Proof(TextOperation operation) => operation switch\n    {");
        foreach (var (k, v) in ops)
            if (v.Str("proof") is { } pr)
            {
                if (!names.Contains(pr)) throw new InvalidOperationException($"text.operations.{k}: proof '{pr}' is not an operation.");
                b.Append("        TextOperation.").Append(Pascal(k)).Append(" => TextOperation.").Append(Pascal(pr)).AppendLine(",");
            }
        b.AppendLine("        _ => null,\n    };\n}\n");

        b.AppendLine("/// <summary>Per-OS steps of each text operation, in the order they are tried.</summary>");
        b.AppendLine("internal static class NativeTextRoutes\n{");
        b.AppendLine("    public static readonly TextRoute[] All =\n    [");
        foreach (var (k, v) in ops)
            for (var i = 0; i < AxOs.Length; i++)
                foreach (var st in v.Get(AxOs[i]).Items())
                {
                    var hit = TextMembers.Where(m => st.Str(m.Key) is not null).ToList();
                    if (hit.Count != 1) throw new InvalidOperationException($"text.operations.{k}.{AxOs[i]}: a step names exactly one member.");
                    var owner = st.Str("pattern") ?? st.Str("interface");
                    b.Append("        new(TextOperation.").Append(Pascal(k)).Append(", AccessibilityPlatform.").Append(PlatformName[i])
                     .Append(", TextMemberKind.").Append(hit[0].Kind).Append(", ").Append(owner is null ? "null" : Q(owner)).Append(", ").Append(Q(st.Str(hit[0].Key)!))
                     .Append(", ").Append(st.Str("then") is { } th ? Q(th) : "null").Append(", ").Append(st.Flag("verify") ? "true" : "false").AppendLine("),");
                }
        b.AppendLine("    ];\n");
        b.AppendLine("    public static IEnumerable<TextRoute> For(AccessibilityPlatform platform, TextOperation operation) =>");
        b.AppendLine("        All.Where(r => r.Platform == platform && r.Operation == operation);\n}\n");
        TextFormats(b);
        TextFlow(b);
        return b.ToString();
    }

    /// <summary>text.flow: how a document's text goes on past what is on the screen.</summary>
    private void TextFlow(StringBuilder b)
    {
        var flow = _a11y.Map("text")!.Map("flow") ?? throw new InvalidOperationException("text.flow is required.");
        var known = _a11y.Map("roles")!.Entries().Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        string Need(YamlNode n, string key) => n.Str(key) ?? throw new InvalidOperationException($"text.flow.{key} is required.");
        b.AppendLine("\n/// <summary>A document's text past what is on the screen (spec <c>text.flow</c>).</summary>");
        b.AppendLine("internal static class TextFlowRules\n{");
        b.AppendLine("    /// <summary>The parts of a document's text, one line each.</summary>");
        b.Append("    public static readonly Role[] Roles = [").Append(string.Join(", ", flow.List("roles").Select(r => known.Contains(r) ? "Role." + Pascal(r) : throw new InvalidOperationException($"text.flow.roles: '{r}' is not a role")))).AppendLine("];");
        b.Append("    public const int MaxParts = ").Append(Need(flow, "max_parts")).AppendLine(";");
        b.AppendLine("    /// <summary>So many parts beside each other, out of view and without text, were not read rather than empty.</summary>");
        b.Append("    public const int BlankRun = ").Append(Need(flow, "blank_run")).AppendLine(";");
        b.AppendLine("    /// <summary>The relations to the part before and the part after.</summary>");
        b.Append("    public const string AtspiBack = ").Append(Q(Need(flow.Map("atspi")!, "back"))).Append(", AtspiOn = ").Append(Q(Need(flow.Map("atspi")!, "on"))).AppendLine(";\n}");
    }

    /// <summary>text.formats: how each platform's text attributes read in canonical terms.</summary>
    private void TextFormats(StringBuilder b)
    {
        b.AppendLine("/// <summary>Per OS, the text attributes that make a canonical format (spec <c>text.formats</c>), in the order they are listed.</summary>");
        b.AppendLine("internal static class TextFormatRules\n{");
        var paragraph = _a11y.Map("text")!.Map("formats")!.Entries().Where(e => (e.Value as YamlMappingNode)?.Str("of") is { } of && (of == "paragraph" ? true : throw new InvalidOperationException($"text.formats.{e.Key}.of: unknown '{of}'."))).Select(e => e.Key).ToList();
        b.AppendLine("    /// <summary>The formats a paragraph has as a whole, not a run of its letters.</summary>");
        b.Append("    public static readonly string[] OfParagraph = ").Append(Arr(paragraph)).AppendLine(";\n");
        b.AppendLine("    public static readonly TextFormatRule[] All =\n    [");
        foreach (var (k, v) in _a11y.Map("text")!.Map("formats")!.Entries())
            for (var i = 0; i < AxOs.Length; i++)
            {
                if (v.Get(AxOs[i]) is not { } f) continue;
                var where = $"text.formats.{k}.{AxOs[i]}";
                var names = f.List("attribute").ToList();
                if (names.Count == 0) throw new InvalidOperationException($"{where} names no attribute.");
                var value = f.Str("value");
                if (value is not (null or "text" or "color")) throw new InvalidOperationException($"{where}: unknown value '{value}'.");
                var sign = f.Str("sign") switch { null => 0, "below" => -1, "above" => 1, var s => throw new InvalidOperationException($"{where}: unknown sign '{s}'.") };
                var least = f.Str("at_least");
                if (value is null && sign == 0 && least is null && f.Get("in") is null && f.Get("not_in") is null) throw new InvalidOperationException($"{where} has no test.");
                b.Append("        new(").Append(Q(k)).Append(", AccessibilityPlatform.").Append(PlatformName[i]).Append(", ").Append(Arr(names)).Append(", ")
                 .Append(value is null ? "TextFormatValue.None" : "TextFormatValue." + Pascal(value)).Append(", ").Append(least ?? "null").Append(", ").Append(sign).Append(", ")
                 .Append(Arr(f.List("in"))).Append(", ").Append(Arr(f.List("not_in"))).AppendLine("),");
            }
        b.AppendLine("    ];\n}");
    }

    /// <summary>
    /// Every native token the generated tables name, per OS: what a backend must be able to read.
    /// A UIA backend caches exactly these properties (plus its own), so a new rule is read without a code change.
    /// </summary>
    private string NativeReferences(List<(string Key, YamlNode Value)> roles, List<(string Key, YamlNode Value)> states,
        List<(string Key, YamlNode Value)> actions, List<(string Key, YamlNode Value)> properties)
    {
        var uiaProps = new SortedSet<string>(StringComparer.Ordinal);
        var uiaPatterns = new SortedSet<string>(StringComparer.Ordinal);
        var uiaMethods = new SortedSet<string>(StringComparer.Ordinal);
        void FromConditions(IEnumerable<YamlNode> conds)
        {
            foreach (var c in conds)
                foreach (var (k, v) in c.Entries())
                    switch (k)
                    {
                        case "pattern": uiaPatterns.Add(Scalar(v)); break;
                        case "property_true": uiaProps.Add(Scalar(v)); break;
                        case "property_equals": case "property_in": case "property_has_bit": foreach (var (pk, _) in v.Entries()) uiaProps.Add(pk); break;
                    }
        }
        foreach (var (_, v) in roles)
            foreach (var rule in v.Get("uia").Items()) { FromConditions(rule.Get("when").Items()); FromConditions(rule.Get("unless").Items()); }
        foreach (var (_, v) in states)
            foreach (var st in v.Get("uia") is YamlMappingNode one ? [one] : v.Get("uia").Items())
            {
                FromConditions([st]);
                FromConditions(st.Get("gate") is { } gate ? [gate] : []);
            }
        FromConditions(_a11y.Map("virtualization")!.Map("detect")!.Get("uia").Items());
        foreach (var (_, v) in actions)
            if (v.Get("uia") is YamlMappingNode blk)
                foreach (var step in blk.Get("route").Items())
                {
                    if (step.Str("pattern") is { } pat) uiaPatterns.Add(pat);
                    if (step.Str("method") is { } method) uiaMethods.Add(method);
                    FromConditions(step.Get("when").Items());
                }
        foreach (var (_, v) in properties)
            foreach (var src in v.Get("uia").Items())
            {
                foreach (var m in Yaml.Strings(src.Get("property"))) uiaProps.Add(m);
                if (src.Get("gate")?.Str("pattern") is { } gp) uiaPatterns.Add(gp);
            }

        foreach (var m in _a11y.Map("tree")!.Map("walk")!.Get("uia")!.List("method")) uiaMethods.Add(m);
        foreach (var m in _a11y.Map("search")!.Map("native")!.Get("uia")!.List("method")) uiaMethods.Add(m);
        foreach (var os in new[] { "open", "close" })
            if (_a11y.Map("menus")!.Map(os)!.Get("uia") is { } mu) { if (mu.Str("pattern") is { } mp) uiaPatterns.Add(mp); if (mu.Get("leaf")?.Str("pattern") is { } lp) uiaPatterns.Add(lp); }
        foreach (var s in WindowSubjects())
            foreach (var r in s.Routes?.Get("windows").Items() ?? [])
                foreach (var m in r.List("uia_method")) uiaMethods.Add(m);

        var b = Begin(NativeNs);
        b.AppendLine("/// <summary>Native tokens the generated tables name, per OS.</summary>");
        b.AppendLine("internal static class NativeReferences\n{");
        b.AppendLine("    /// <summary>UIA property names (UIA_{name}PropertyId) the rules and property sources read.</summary>");
        b.Append("    public static readonly string[] UiaProperties = ").Append(Arr(uiaProps)).AppendLine(";\n");
        b.AppendLine("    /// <summary>UIA patterns the rules, routes and property gates test (UIA_Is{name}PatternAvailablePropertyId).</summary>");
        b.Append("    public static readonly string[] UiaPatterns = ").Append(Arr(uiaPatterns)).AppendLine(";\n");
        b.AppendLine("    /// <summary>UIA methods (Interface.Method) the routes, walk, search and window layer call.</summary>");
        b.Append("    public static readonly string[] UiaMethods = ").Append(Arr(uiaMethods)).AppendLine(";\n}");
        return b.ToString();
    }

    // "method" is an element method that is not a pattern (UIA IUIAutomationElement3.ShowContextMenu).
    private static readonly string[] Mechanisms = ["pattern", "interface", "action", "set_attribute", "parent_interface", "owner_interface", "parent_set_attribute", "element_call", "win32", "method"];

    private static bool HasMechanism(YamlNode s) => Mechanisms.Any(m => s.Get(m) is not null);

    private static string Step(YamlNode s)
    {
        // A step acts through one mechanism, optionally on a child of the element (child_role / child_subrole) or the app's menu on screen (on_screen):
        // { child_subrole: AXCloseButton, action: AXPress } presses the close button, not the window.
        var child = s.Str("child_role") is { } cr ? "role:" + cr : s.Str("child_subrole") is { } cs ? "subrole:" + cs : s.Str("on_screen") is { } shown ? "screen:" + shown : null;
        var mech = Mechanisms.FirstOrDefault(m => s.Get(m) is not null) ?? throw new InvalidOperationException("A route step needs a mechanism.");
        var node = s.Get(mech);
        string target; var args = new List<string>();
        if (node is YamlMappingNode m) { var e = m.Entries().First(); target = e.Key; args.Add(Scalar(e.Value)); }
        else target = Scalar(node);
        args.AddRange(s.List("action_name"));
        if (s.Map("action_by_direction") is { } directions) args.AddRange(directions.Entries().Select(d => $"{d.Key}={Scalar(d.Value)}"));
        if (s.Str("value") is { } val) args.Add(val);
        if (s.Str("by") is { } by) args.Add(by);
        args.AddRange(s.List("flags"));
        var when = s.Get("when") is { } w ? CondArr(Conditions(w.Items())) : "null";
        var onlyRole = s.Str("only_role") is { } or ? "Role." + Pascal(or) : "null";
        var onlyNative = s.Str("only_native_role") is { } onr ? Q(onr) : "null";
        var owner = s.Str("owner_role") is { } wr ? ", Owner: Role." + Pascal(wr) : "";
        var repeat = "";
        if (s.Map("repeat") is { } rep)
        {
            if (mech != "set_attribute") throw new InvalidOperationException("Only a set_attribute step may repeat.");
            repeat = $", Repeat: new({int.Parse(rep.Str("every_ms")!, System.Globalization.CultureInfo.InvariantCulture)}, {int.Parse(rep.Str("for_ms")!, System.Globalization.CultureInfo.InvariantCulture)})";
        }
        var focus = s.Str("focus_first") is null ? "" : ", FocusFirstInPage: true";
        var toolkit = s.Str("parent_toolkit") is { } tk ? ", ParentToolkit: " + Q(tk) : "";
        var readsBack = s.Str("reads_back") is { } rb ? ", ReadsBack: State." + Pascal(rb) : "";
        var parentState = s.Str("parent_state") is { } ps ? ", ParentState: " + Q(ps) + (s.Str("parent_offers") is { } po ? ", ParentOffers: " + Q(po) : "") : "";
        var clears = s.Flag("clears_selection") ? ", ClearsSelection: true" : "";
        return $"new({Q(mech)}, {Q(target)}, {(s.Str("call") is { } call ? Q(call) : "null")}, {Arr(args)}, {(s.Flag("verify") ? "true" : "false")}, {(child is null ? "null" : Q(child))}, {onlyRole}, {onlyNative}, {when}{owner}{repeat}{focus}{toolkit}{parentState}{readsBack}{clears})";
    }

    private string AtspiNumbers()
    {
        var b = Begin(NativeNs);
        b.AppendLine("/// <summary>AT-SPI reports roles as numbers and states as bit indices; these are the AtspiRole / AtspiStateType names.</summary>");
        b.AppendLine("internal static class AtspiNumbers\n{");
        foreach (var (name, file) in new[] { ("RoleName", "atspi_role_numbers.txt"), ("StateName", "atspi_state_numbers.txt") })
        {
            b.Append("    public static string? ").Append(name).AppendLine("(uint value) => value switch\n    {");
            foreach (var line in File.ReadAllLines(Path.Combine(schemaDir, file)).Where(l => l.Trim().Length > 0))
            {
                var p = line.Split(' ', 2);
                b.Append("        ").Append(p[0]).Append(" => ").Append(Q(p[1].Trim())).AppendLine(",");
            }
            b.AppendLine("        _ => null,\n    };\n");
        }
        b.AppendLine("    /// <summary>A relation's number (AtspiRelationType), as GetRelationSet reports it.</summary>");
        b.AppendLine("    public static uint? Relation(string name) => name switch\n    {");
        foreach (var line in File.ReadAllLines(Path.Combine(schemaDir, "atspi_relation_numbers.txt")).Where(l => l.Trim().Length > 0))
        {
            var p = line.Split(' ', 2);
            b.Append("        ").Append(Q(p[1].Trim())).Append(" => ").Append(p[0]).AppendLine(",");
        }
        b.AppendLine("        _ => null,\n    };");
        b.AppendLine("}");
        return b.ToString();
    }

    // UIA enum-valued properties: property name -> pinned snapshot of the enum's names and values.
    private static readonly (string Property, string File)[] UiaPropertyEnums = [("HeadingLevel", "uia_heading_levels.txt")];

    private List<(string Name, int Value)> UiaEnum(string file) =>
        File.ReadAllLines(Path.Combine(schemaDir, file)).Where(l => l.Trim().Length > 0)
            .Select(l => l.Split(' ', 2)).Select(p => (p[0], int.Parse(p[1].Trim(), System.Globalization.CultureInfo.InvariantCulture))).ToList();

    private string UiaEnums(List<(string Key, YamlNode Value)> roles)
    {
        // Every property_in value must be a name the metadata declares (lessons ledger O9).
        foreach (var (role, v) in roles)
            foreach (var rule in v.Get("uia") is YamlSequenceNode seq ? seq.Children : [])
                foreach (var cond in rule.Get("when") is YamlSequenceNode w ? w.Children : [])
                    if (cond.Get("property_in") is YamlMappingNode pin)
                        foreach (var (prop, values) in pin.Entries())
                        {
                            var file = UiaPropertyEnums.FirstOrDefault(e => e.Property == prop).File
                                ?? throw new InvalidOperationException($"roles.{role}.uia: property_in on '{prop}', which has no pinned enum snapshot.");
                            var known = UiaEnum(file).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
                            foreach (var value in Yaml.Strings(values))
                                if (!known.Contains(value)) throw new InvalidOperationException($"roles.{role}.uia: '{value}' is not a {prop} value in {file}.");
                        }

        var b = Begin(NativeNs);
        b.AppendLine("/// <summary>UIA reports enum-valued properties as numbers; these are the metadata names the rules test.</summary>");
        b.AppendLine("internal static class UiaEnums\n{");
        foreach (var (prop, file) in UiaPropertyEnums)
        {
            var values = UiaEnum(file);
            b.Append("    public static string? ").Append(prop).AppendLine("Name(int value) => value switch\n    {");
            foreach (var (name, value) in values) b.Append("        ").Append(value.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(" => ").Append(Q(name)).AppendLine(",");
            b.AppendLine("        _ => null,\n    };\n");
        }
        // Enum-valued properties (spec native_enums.uia): member names without the enum prefix, from the metadata snapshot.
        var enums = File.ReadAllLines(Path.Combine(schemaDir, "uia_property_enums.txt")).Where(l => l.Trim().Length > 0)
            .Select(l => l.Split(' ')).Select(p => (Enum: p[0], Member: p[1], Value: p[2])).ToList();
        var byProperty = (_a11y.Map("native_enums")?.Get("uia")).Entries().Select(e => (Property: e.Key, Enum: Scalar(e.Value))).ToList();
        foreach (var (prop, en) in byProperty)
            if (!enums.Any(x => x.Enum == en)) throw new InvalidOperationException($"native_enums.uia.{prop}: enum '{en}' is not in uia_property_enums.txt.");
        b.AppendLine("    /// <summary>The member name (without the enum prefix) of an enum-valued UIA property's value, or null (spec native_enums.uia).</summary>");
        b.AppendLine("    public static string? ValueName(string property, int value) => (property, value) switch\n    {");
        foreach (var (prop, en) in byProperty)
            foreach (var x in enums.Where(x => x.Enum == en))
                b.Append("        (").Append(Q(prop)).Append(", ").Append(x.Value).Append(") => ").Append(Q(x.Member)).AppendLine(",");
        b.AppendLine("        _ => null,\n    };\n");
        b.AppendLine("    /// <summary>Whether a UIA property's values are an enum this table names.</summary>");
        b.AppendLine("    public static bool IsEnumProperty(string property) => property is " + string.Join(" or ", byProperty.Select(p => Q(p.Property)).DefaultIfEmpty("\"\"")) + ";\n");
        // properties.level: HeadingLevelN -> N; HeadingLevel_None -> no level.
        b.AppendLine("    /// <summary>The heading level (1-9) of a UIA HeadingLevel value, or null for HeadingLevel_None or an unknown value.</summary>");
        b.AppendLine("    public static int? HeadingLevelNumber(int value) => value switch\n    {");
        foreach (var (name, value) in UiaEnum("uia_heading_levels.txt"))
            if (name.StartsWith("HeadingLevel", StringComparison.Ordinal) && int.TryParse(name.AsSpan("HeadingLevel".Length), out var n))
                b.Append("        ").Append(value.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(" => ").Append(n.ToString(System.Globalization.CultureInfo.InvariantCulture)).AppendLine(",");
        b.AppendLine("        _ => null,\n    };");
        b.AppendLine("}");
        return b.ToString();
    }

    // ---------------------------------------------------------------- physical

    private sealed record KeyDef(string Token, string Member, List<string> Aliases, Dictionary<string, string> Native, string? Only, bool Ambiguous, List<string> AmbiguousWith, bool Unproven = false, bool Extended = false);

    private List<KeyDef> ExpandKeys()
    {
        var keys = new List<KeyDef>();
        var section = _phys.Map("keys")!;
        foreach (var (fname, fam) in section.Map("families").Entries())
        {
            var range = fam.Str("range")!.Split('-');
            IEnumerable<string> xs = char.IsDigit(range[0][0])
                ? Enumerable.Range(int.Parse(range[0], CultureInfo.InvariantCulture), int.Parse(range[1], CultureInfo.InvariantCulture) - int.Parse(range[0], CultureInfo.InvariantCulture) + 1).Select(i => i.ToString(CultureInfo.InvariantCulture))
                : Enumerable.Range(range[0][0], range[1][0] - range[0][0] + 1).Select(c => ((char)c).ToString());
            foreach (var x in xs)
            {
                string F(string t) => t.Replace("{x}", x).Replace("{X}", x.ToUpperInvariant());
                var token = F(fam.Str("token") ?? "{x}");
                var native = new Dictionary<string, string>();
                foreach (var kind in new[] { "vk", "keysym", "evdev", "kvk" }) if (fam.Str(kind) is { } t) native[kind] = F(t);
                keys.Add(new(token, KeyMember(token), [], native, null, false, [], fam.Flag("verify")));
            }
        }
        foreach (var (k, v) in section.Entries())
        {
            if (k is "families" or "windows_rules" or "linux_rules" or "wayland_rules" || v is not YamlMappingNode) continue;
            var native = new Dictionary<string, string>();
            foreach (var kind in new[] { "vk", "keysym", "evdev", "kvk" }) if (v.Str(kind) is { } t) native[kind] = t;
            var amb = v.List("ambiguous");
            keys.Add(new(k, KeyMember(k), v.List("aliases"), native, null, amb.Count > 0, amb, v.Flag("verify"), v.Flag("extended")));
        }
        return keys;
    }

    private string PhysicalVocabulary(List<KeyDef> keys, List<(string Key, YamlNode Value)> modifiers)
    {
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>Canonical keys. Characters are typed as text; keys are for keystrokes and shortcuts.</summary>");
        b.AppendLine("internal enum Key\n{");
        foreach (var k in keys.Where(k => !k.Ambiguous)) b.Append("    ").Append(k.Member).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("/// <summary>Modifiers. <see cref=\"Meta\"/> is Win / Super / Command; <see cref=\"Primary\"/> is Command on macOS and Ctrl elsewhere.</summary>");
        b.AppendLine("internal enum Modifier\n{");
        foreach (var (k, _) in modifiers) b.Append("    ").Append(ModMember(k)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("internal enum KeyParseResult { Key, Modifier, Ambiguous, Unknown }\n");
        b.AppendLine("internal static partial class KeyInfo\n{");
        b.AppendLine("    public static string Token(Key key) => key switch\n    {");
        foreach (var k in keys.Where(k => !k.Ambiguous)) b.Append("        Key.").Append(k.Member).Append(" => ").Append(Q(k.Token)).AppendLine(",");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(key)),\n    };\n");
        b.AppendLine("    /// <summary>Parses one key or modifier name. Ambiguous names (e.g. <c>delete</c>) are reported, never guessed.</summary>");
        b.AppendLine("    public static KeyParseResult Parse(string? token, out Key key, out Modifier modifier, out string[] candidates)\n    {");
        b.AppendLine("        key = default; modifier = default; candidates = [];\n        switch (token?.Trim().ToLowerInvariant())\n        {");
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (k, v) in modifiers)
            foreach (var n in new[] { k }.Concat(v.List("aliases")).Select(x => x.ToLowerInvariant()).Where(used.Add))
                b.Append("            case ").Append(Q(n)).Append(": modifier = Modifier.").Append(ModMember(k)).AppendLine("; return KeyParseResult.Modifier;");
        foreach (var k in keys)
            foreach (var n in new[] { k.Token }.Concat(k.Aliases).Select(x => x.ToLowerInvariant()).Where(used.Add))
                b.Append("            case ").Append(Q(n)).Append(k.Ambiguous ? $": candidates = {Arr(k.AmbiguousWith)}; return KeyParseResult.Ambiguous;" : $": key = Key.{k.Member}; return KeyParseResult.Key;").AppendLine();
        b.AppendLine("            default: return KeyParseResult.Unknown;\n        }\n    }\n");
        b.AppendLine("    /// <summary><see cref=\"Parse\"/> on one OS (windows, macos, linux): a name that OS's own keyboard settles is not ambiguous there.</summary>");
        b.AppendLine("    public static KeyParseResult ParseOn(string os, string? token, out Key key, out Modifier modifier, out string[] candidates)\n    {");
        b.AppendLine("        var result = Parse(token, out key, out modifier, out candidates);\n        if (result != KeyParseResult.Ambiguous) return result;\n        switch (os, token!.Trim().ToLowerInvariant())\n        {");
        foreach (var k in keys.Where(k => k.Ambiguous))
            foreach (var (os, value) in _phys.Map("keys")!.Map(k.Token)!.Get("on").Entries())
            {
                var means = value.ToString();
                if (!k.AmbiguousWith.Contains(means)) throw new InvalidOperationException($"keys.{k.Token}.on.{os}: '{means}' is not one of its candidates");
                b.Append("            case (").Append(Q(os)).Append(", ").Append(Q(k.Token)).Append("): key = Key.").Append(KeyMember(means)).AppendLine("; candidates = []; return KeyParseResult.Key;");
            }
        b.AppendLine("            default: return result;\n        }\n    }\n}");
        return b.ToString();
    }

    private string KeyCodes(List<KeyDef> keys, List<(string Key, YamlNode Value)> modifiers)
    {
        var values = new Dictionary<string, Dictionary<string, string>>
        {
            ["vk"] = Values("win32_virtual_keys.txt"), ["keysym"] = Values("x11_keysyms.txt"),
            ["evdev"] = Values("linux_evdev_codes.txt"), ["kvk"] = Values("macos_virtual_keys.txt"),
        };
        var b = Begin(NativeNs, "using HPD.Agent.ToolHarness.Computer.Vocabulary;");
        b.AppendLine("/// <summary>Native key codes per OS, resolved from the OS metadata at generation time. Null: no such key on that OS.</summary>");
        b.AppendLine("internal static class NativeKeyCodes\n{");
        foreach (var (kind, method, type) in new[] { ("vk", "WindowsVirtualKey", "ushort"), ("keysym", "X11Keysym", "uint"), ("evdev", "Evdev", "ushort"), ("kvk", "MacVirtualKey", "ushort") })
        {
            b.Append("    /// <summary>").Append(kind).AppendLine(" code of a key.</summary>");
            b.Append("    public static ").Append(type).Append("? ").Append(method).AppendLine("(Key key) => key switch\n    {");
            foreach (var k in keys.Where(k => !k.Ambiguous && k.Native.ContainsKey(kind)))
            {
                // An unproven entry whose code is not in this OS's metadata is left out, so the key is refused there.
                if (TryResolve(values[kind], k.Native[kind]) is not { } code)
                {
                    if (!k.Unproven) throw new InvalidOperationException($"No native value for '{k.Native[kind]}' ({k.Token}).");
                    b.Append("        // Key.").Append(k.Member).Append(": ").Append(k.Native[kind]).AppendLine(" is not in this OS's metadata (unproven); refused.");
                    continue;
                }
                b.Append("        Key.").Append(k.Member).Append(" => ").Append(code).Append(", // ").AppendLine(k.Native[kind]);
            }
            b.AppendLine("        _ => null,\n    };\n");
            b.Append("    public static ").Append(type).Append("? ").Append(method).AppendLine("(Modifier modifier) => modifier switch\n    {");
            foreach (var (m, v) in modifiers)
                if (v.Str(kind) is { } n) b.Append("        Modifier.").Append(ModMember(m)).Append(" => ").Append(Resolve(values[kind], n)).Append(", // ").AppendLine(n);
            b.AppendLine("        _ => null,\n    };\n");
        }
        // Windows: keys sent with KEYEVENTF_EXTENDEDKEY (keys.windows_rules.extended_flag, or a key's own extended: true).
        var extendedVk = Yaml.Strings(_phys.Map("keys")!.Map("windows_rules")!.Get("extended_flag")).ToHashSet(StringComparer.Ordinal);
        var extendedModifiers = modifiers.Where(m => m.Value.Str("vk") is { } n && extendedVk.Contains(n)).Select(m => "Modifier." + ModMember(m.Key)).ToList();
        var extendedKeys = keys.Where(k => !k.Ambiguous && k.Native.TryGetValue("vk", out var vk) && (k.Extended || extendedVk.Contains(vk))).Select(k => "Key." + k.Member).ToList();
        b.AppendLine("    /// <summary>Windows: sent with KEYEVENTF_EXTENDEDKEY (without it NumLock turns navigation keys into keypad digits).</summary>");
        b.AppendLine("    public static bool WindowsExtended(Key key) => " + (extendedKeys.Count == 0 ? "false" : "key is " + string.Join(" or ", extendedKeys)) + ";\n");
        b.AppendLine("    public static bool WindowsExtended(Modifier modifier) => " + (extendedModifiers.Count == 0 ? "false" : "modifier is " + string.Join(" or ", extendedModifiers)) + ";\n");
        b.AppendLine("    /// <summary>The modifier <see cref=\"Modifier.Primary\"/> resolves to per OS.</summary>");
        var res = modifiers.First(m => m.Key == "primary").Value.Map("resolves")!;
        b.Append("    public static Modifier Primary(bool macOS) => macOS ? Modifier.").Append(ModMember(res.Str("macos")!)).Append(" : Modifier.").Append(ModMember(res.Str("windows")!)).AppendLine(";");
        b.AppendLine("}");
        return b.ToString();
    }

    private Dictionary<string, string> Values(string file)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadAllLines(Path.Combine(schemaDir, file)))
        {
            var p = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 2) d[p[0]] = p[1].Trim();
        }
        return d;
    }

    private static string Resolve(Dictionary<string, string> values, string name) =>
        TryResolve(values, name) ?? throw new InvalidOperationException($"No numeric value for native key '{name}'.");

    private static string? TryResolve(Dictionary<string, string> values, string name)
    {
        var seen = new HashSet<string>();
        var v = name;
        while (values.TryGetValue(v, out var next) && seen.Add(v)) v = next; // aliases such as KEY_MIN_INTERESTING KEY_MUTE
        if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return "0x" + v[2..].ToUpperInvariant();
        if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) return v;
        return null;
    }

    private string InputRoutes(List<(string Key, YamlNode Value)> routes)
    {
        var b = Begin(PublicNs);
        b.AppendLine("/// <summary>Side effects a physical route can have; the permission layer allows or refuses them per call.</summary>");
        b.AppendLine("[Flags]\ninternal enum Effect\n{\n    None = 0,");
        var bit = 1;
        foreach (var e in EffectTokens()) { b.Append("    ").Append(Pascal(e)).Append(" = ").Append(bit.ToString(CultureInfo.InvariantCulture)).AppendLine(","); bit <<= 1; }
        b.AppendLine("}\n");
        b.AppendLine("/// <summary>Effect names, as hosts and results write them.</summary>");
        b.AppendLine("internal static partial class EffectInfo\n{");
        b.Append("    public static readonly Effect[] All = [").Append(string.Join(", ", EffectTokens().Select(e => "Effect." + Pascal(e)))).AppendLine("];\n");
        b.AppendLine("    public static string Token(Effect effect) => effect switch\n    {");
        foreach (var e in EffectTokens()) b.Append("        Effect.").Append(Pascal(e)).Append(" => ").Append(Q(e)).AppendLine(",");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(effect)),\n    };\n");
        b.AppendLine("    public static bool TryParse(string? token, out Effect effect)\n    {");
        b.AppendLine("        effect = token?.Trim().ToLowerInvariant() switch\n        {");
        foreach (var e in EffectTokens()) b.Append("            ").Append(Q(e)).Append(" => Effect.").Append(Pascal(e)).AppendLine(",");
        b.AppendLine("            _ => Effect.None,\n        };\n        return effect != Effect.None;\n    }\n");
        b.AppendLine("    /// <summary>The names of the effects in a set, in declaration order.</summary>");
        b.AppendLine("    public static IEnumerable<string> Tokens(Effect effects) => All.Where(e => (effects & e) != 0).Select(Token);\n}\n");
        b.AppendLine("/// <summary>One input or capture route, as declared in the physical vocabulary.</summary>");
        b.AppendLine("internal sealed record InputRoute(string Id, string Os, string? DisplayServer, IReadOnlyList<string> Kinds, string? Mechanism, Effect Effects, IReadOnlyList<string> Requires, bool Background, string? Evidence, bool IsPrivate, bool Unproven, IReadOnlyList<string> Compositors);\n");
        b.AppendLine("internal static partial class InputRouteCatalog\n{");
        b.AppendLine("    public static IReadOnlyList<InputRoute> All { get; } =\n    [");
        foreach (var (id, r) in routes)
        {
            var effects = r.List("effects").Select(e => "Effect." + Pascal(e)).DefaultIfEmpty("Effect.None");
            b.Append("        new(").Append(Q(id)).Append(", ").Append(Q(r.Str("os")!)).Append(", ").Append(r.Str("display_server") is { } ds ? Q(ds) : "null").Append(", ")
             .Append(Arr(r.List("kind"))).Append(", ").Append(r.Str("mechanism") is { } mech ? Q(mech) : "null").Append(", ").Append(string.Join(" | ", effects)).Append(", ")
             .Append(Arr(r.List("requires"))).Append(", ").Append(r.Flag("background") ? "true" : "false").Append(", ").Append(r.Str("evidence") is { } ev ? Q(ev) : "null").Append(", ")
             .Append(r.Flag("private") ? "true" : "false").Append(", ").Append(r.Flag("verify") ? "true" : "false").Append(", ").Append(Arr(r.List("compositors"))).AppendLine("),");
        }
        b.AppendLine("    ];\n");
        b.AppendLine("    /// <summary>The preferred order of routes for one platform and input kind (e.g. <c>linux_wayland</c>, <c>keyboard</c>).</summary>");
        b.AppendLine("    public static IReadOnlyList<string> Ladder(string platform, string kind) => (platform, kind) switch\n    {");
        foreach (var (plat, blk) in _phys.Map("routes")!.Map("ladders").Entries())
            foreach (var (kind, list) in blk.Entries())
                b.Append("        (").Append(Q(plat)).Append(", ").Append(Q(kind)).Append(") => ").Append(Arr(Yaml.Strings(list))).AppendLine(",");
        b.AppendLine("        _ => [],\n    };\n");
        b.AppendLine("    /// <summary>Effects an interaction policy allows (<c>headless</c>, <c>focus_fallback</c>, <c>headed</c>).</summary>");
        b.AppendLine("    public static Effect Allowed(string policy) => policy switch\n    {");
        foreach (var (p, v) in _phys.Map("policies").Entries().Where(e => e.Value is YamlMappingNode))
            b.Append("        ").Append(Q(p)).Append(" => ").Append(string.Join(" | ", v.List("allows").Select(e => "Effect." + Pascal(e)).DefaultIfEmpty("Effect.None"))).AppendLine(",");
        b.AppendLine("        _ => Effect.None,\n    };\n");
        var defaultPolicy = _phys.Map("policies")!.Str("default") ?? throw new InvalidOperationException("policies.default is required");
        b.Append("    public static readonly string[] Policies = ").Append(Arr(_phys.Map("policies")!.Entries().Where(e => e.Value is YamlMappingNode).Select(e => e.Key))).AppendLine(";\n");
        b.AppendLine("    /// <summary>The policy a host gets when it names none.</summary>");
        b.Append("    public const string DefaultPolicy = ").Append(Q(defaultPolicy)).AppendLine(";\n}\n");

        b.AppendLine("/// <summary>Every input and capture route id: backends name routes through these.</summary>");
        b.AppendLine("internal static class InputRouteIds\n{");
        foreach (var (id, _) in routes) b.Append("    public const string ").Append(Pascal(id)).Append(" = ").Append(Q(id)).AppendLine(";");
        b.AppendLine("}\n");
        b.AppendLine("/// <summary>Model-facing refusal codes.</summary>");
        b.AppendLine("internal enum RefusalCode\n{");
        var refusals = Refusals();
        foreach (var (k, meaning) in refusals) b.Append("    /// <summary>").Append(Xml(meaning)).AppendLine("</summary>").Append("    ").Append(Pascal(k)).AppendLine(",");
        b.AppendLine("}\n");
        b.AppendLine("internal static partial class RefusalInfo\n{");
        b.AppendLine("    public static string Token(RefusalCode code) => code switch\n    {");
        foreach (var (k, _) in refusals) b.Append("        RefusalCode.").Append(Pascal(k)).Append(" => ").Append(Q(k)).AppendLine(",");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(code)),\n    };\n");
        b.AppendLine("    public static string Meaning(RefusalCode code) => code switch\n    {");
        foreach (var (k, meaning) in refusals) b.Append("        RefusalCode.").Append(Pascal(k)).Append(" => ").Append(Q(meaning)).AppendLine(",");
        b.AppendLine("        _ => \"\",\n    };\n}\n");

        b.AppendLine("/// <summary>Shortcuts refused unless explicitly authorized, per OS (modifier+key tokens).</summary>");
        b.AppendLine("internal static partial class BlockedCombos\n{");
        var bc = _phys.Map("blocked_combos")!;
        foreach (var os in new[] { "windows", "macos", "linux" })
            b.Append("    public static IReadOnlyList<string> ").Append(Pascal(os == "macos" ? "mac_os" : os)).Append(" { get; } = ").Append(Arr(bc.List(os))).AppendLine(";");
        b.AppendLine("}");
        return b.ToString();
    }

    // ---------------------------------------------------------------- matrix

    private string Matrix(List<(string Key, YamlNode Value)> roles, List<(string Key, YamlNode Value)> actions, List<KeyDef> keys, List<(string Key, YamlNode Value)> routes)
    {
        var b = new StringBuilder("# Generated computer harness capability matrix\n\nGenerated from the pinned vocabularies. A count is the number of native rules or route steps; `—` means the OS has none. `*` marks entries still marked `verify`.\n\n");
        b.AppendLine("## Roles\n\n| Role | Kind | UIA | AT-SPI | AX |\n|---|---|---|---|---|");
        foreach (var (k, v) in roles)
        {
            b.Append("| `").Append(k).Append("` | ").Append(v.Str("kind")).Append(" |");
            foreach (var os in AxOs)
            {
                var rules = v.Get(os).Items().ToList();
                b.Append(' ').Append(rules.Count == 0 ? "—" : rules.Count + (rules.Any(r => r.Flag("verify")) ? "*" : "")).Append(" |");
            }
            b.AppendLine();
        }
        b.AppendLine("\n## Semantic actions\n\n| Action | UIA | AT-SPI | AX |\n|---|---|---|---|");
        foreach (var (k, v) in actions)
        {
            b.Append("| `").Append(k).Append("` |");
            foreach (var os in AxOs)
            {
                var steps = v.Get(os)?.Get("route").Items().ToList() ?? [];
                b.Append(' ').Append(v.Get("composite") is not null ? "composite" : steps.Count == 0 ? "—" : steps.Count.ToString(CultureInfo.InvariantCulture)).Append(" |");
            }
            b.AppendLine();
        }
        var usable = keys.Where(k => !k.Ambiguous).ToList();
        b.AppendLine("\n## Keys\n\n| OS | Keys with a native code |\n|---|---|");
        // Counted from the spec; an unproven code missing from the metadata is excluded in the generated tables.
        foreach (var (kind, label) in new[] { ("vk", "Windows"), ("keysym", "Linux X11"), ("evdev", "Linux Wayland / libei"), ("kvk", "macOS") })
            b.Append("| ").Append(label).Append(" | ").Append(usable.Count(k => k.Native.ContainsKey(kind))).Append(" / ").Append(usable.Count).AppendLine(" |");
        b.AppendLine("\n## Input and capture routes\n\n| Route | OS | Kinds | Effects | Requires | Background | Notes |\n|---|---|---|---|---|---|---|");
        foreach (var (id, r) in routes)
            b.Append("| `").Append(id).Append("` | ").Append(r.Str("os")).Append(r.Str("display_server") is { } ds ? "/" + ds : "").Append(" | ")
             .Append(string.Join(", ", r.List("kind"))).Append(" | ").Append(string.Join(", ", r.List("effects")).DefaultIfEmptyText("none")).Append(" | ")
             .Append(string.Join(", ", r.List("requires")).DefaultIfEmptyText("—")).Append(" | ").Append(r.Flag("background") ? "yes" : "no").Append(" | ")
             .Append(r.Flag("private") ? "private SPI" : "").Append(r.Flag("verify") ? " unproven" : "").AppendLine(" |");
        WindowMatrix(b);
        return b.ToString();
    }

    // ---------------------------------------------------------------- helpers

    private StringBuilder Begin(string ns, string? usings = null)
    {
        var b = new StringBuilder(header);
        if (usings is not null) b.AppendLine(usings).AppendLine();
        return b.Append("namespace ").Append(ns).AppendLine(";\n");
    }

    private static List<string> Conditions(IEnumerable<YamlNode> items)
    {
        var list = new List<string>();
        foreach (var item in items)
            foreach (var (k, v) in item.Entries())
                switch (k)
                {
                    case "pattern": list.Add(Cond("Pattern", Scalar(v))); break;
                    case "property_true": list.Add(Cond("PropertyTrue", Scalar(v))); break;
                    case "property_equals": list.AddRange(v.Entries().Select(e => Cond("PropertyEquals", e.Key, Scalar(e.Value)))); break;
                    case "property_in": list.AddRange(v.Entries().Select(e => Cond("PropertyIn", e.Key, string.Join("|", Yaml.Strings(e.Value))))); break;
                    case "state": list.Add(Cond("State", Scalar(v))); break;
                    case "not_state": list.Add(Cond("State", Scalar(v), null, true)); break;
                    case "interface": list.Add(Cond("Interface", Scalar(v))); break;
                    case "toolkit": list.Add(Cond("Toolkit", Scalar(v))); break;
                    case "xml_role": list.Add(Cond("XmlRole", string.Join("|", Yaml.Strings(v)))); break;
                    case "attribute_listed": list.Add(Cond("AttributeListed", Scalar(v))); break;
                    case "attribute_settable": list.Add(Cond("AttributeSettable", Scalar(v))); break;
                    case "attribute_equals": list.AddRange(v.Entries().Select(e => Cond("AttributeEquals", e.Key, Scalar(e.Value)))); break;
                    case "parent_role": list.Add(Cond("ParentRole", Scalar(v))); break;
                    case "action_name": list.Add(Cond("ActionName", Scalar(v))); break;
                    case "named": list.Add(Cond("Named", "")); break;
                    case "native_role": list.Add(Cond("NativeRole", Scalar(v))); break;
                    case "not_native_role": list.Add(Cond("NativeRole", Scalar(v), null, true)); break;
                    case "note": case "verify": break;
                    default: throw new InvalidOperationException($"Unknown condition '{k}'.");
                }
        return list;
    }

    private static string Cond(string kind, string name, string? value = null, bool negate = false) =>
        $"new(ConditionKind.{kind}, {Q(name)}{(value is null ? "" : ", " + Q(value))}{(negate ? (value is null ? ", null, true" : ", true") : "")})";

    private static string CondArr(List<string> c) => c.Count == 0 ? "[]" : "[" + string.Join(", ", c) + "]";
    private static string Arr(IEnumerable<string> s) { var l = s.ToList(); return l.Count == 0 ? "[]" : "[" + string.Join(", ", l.Select(Q)) + "]"; }
    private static string Scalar(YamlNode? n) => (n as YamlScalarNode)?.Value ?? "";
    private static string Q(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    private static string Xml(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").ReplaceLineEndings(" ");

    // Canonical tokens are lowercase run-together words (ARIA style); these splits give readable C# names.
    private static readonly Dictionary<string, string> Words = new(StringComparer.Ordinal)
    {
        ["alertdialog"] = "AlertDialog", ["columnheader"] = "ColumnHeader", ["rowheader"] = "RowHeader", ["menubar"] = "MenuBar",
        ["menubutton"] = "MenuButton", ["menuitem"] = "MenuItem", ["tablist"] = "TabList", ["tabpanel"] = "TabPanel",
        ["radiogroup"] = "RadioGroup", ["listbox"] = "ListBox", ["listitem"] = "ListItem", ["combobox"] = "ComboBox",
        ["scrollarea"] = "ScrollArea", ["scrollbar"] = "ScrollBar", ["progressbar"] = "ProgressBar", ["spinbutton"] = "SpinButton",
        ["treeitem"] = "TreeItem", ["webarea"] = "WebArea", ["checkbox"] = "Checkbox", ["contentinfo"] = "ContentInfo",
        ["textbox"] = "TextBox", ["haspopup"] = "HasPopup", ["multiselectable"] = "MultiSelectable", ["readonly"] = "ReadOnly",
    };

    internal static string Pascal(string token)
    {
        if (Words.TryGetValue(token, out var w)) return w;
        var parts = token.Split(['_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        var s = string.Concat(parts.Select(p => Words.TryGetValue(p, out var pw) ? pw : char.ToUpperInvariant(p[0]) + p[1..]));
        return char.IsDigit(s[0]) ? "_" + s : s;
    }

    private static string KeyMember(string token) => token.Length == 1 && char.IsDigit(token[0]) ? "D" + token : Pascal(token);

    private static string ModMember(string token) => token switch
    {
        "lctrl" => "LeftCtrl", "rctrl" => "RightCtrl", "lshift" => "LeftShift", "rshift" => "RightShift",
        "lalt" => "LeftAlt", "ralt" => "RightAlt", "lmeta" => "LeftMeta", "rmeta" => "RightMeta",
        "fn" => "Fn", _ => Pascal(token),
    };
}

internal static class TextExtensions
{
    public static string DefaultIfEmptyText(this string s, string fallback) => s.Length == 0 ? fallback : s;
}
