using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ComputerUse.CodeGen;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace HPD.Agent.Browser.CodeGen;

/// <summary>
/// Turns browser-vocabulary.yaml into C#. Everything emitted is plain data (enums, switches, arrays, texts), so the harness stays
/// trimmable and Native AOT compatible. What names something that is not in the vocabulary stops the generation.
/// </summary>
internal sealed class Generator(string schema, string computer)
{
    private readonly YamlMappingNode _v = Yaml.Load(Path.Combine(schema, "browser-vocabulary.yaml"));
    private readonly YamlMappingNode _a11y = Yaml.Load(Path.Combine(computer, "accessibility-vocabulary.yaml"));
    private readonly YamlMappingNode _physical = Yaml.Load(Path.Combine(computer, "physical-vocabulary.yaml"));
    private readonly Dictionary<string, HashSet<string>> _enums = new(StringComparer.Ordinal);

    public Dictionary<string, string> Generate() => new(StringComparer.Ordinal)
    {
        // The words first: the other files may use only these.
        ["BrowserWords.g.cs"] = Words(),
        ["BrowserActions.g.cs"] = Actions(),
        ["BrowserEvents.g.cs"] = Events(),
        ["BrowserKeys.g.cs"] = Keys(),
        ["PageTables.g.cs"] = PageTables(),
        ["CdpCommands.g.cs"] = Commands("Cdp", "CDP", new CommandTables(schema, _v.Map("raw")!).Cdp()),
        ["BidiCommands.g.cs"] = Commands("Bidi", "WebDriver BiDi", new CommandTables(schema, _v.Map("raw")!).Bidi()),
    };

    // ------------------------------------------------------------------ words

    private string Words()
    {
        var b = new StringBuilder();
        var computerStates = _a11y.Map("states")!.Entries().Select(e => (e.Key, (string?)null));
        Enum(b, "Role", "What an element is: the roles of the computer harness.", _a11y.Map("roles")!.Entries().Select(e => (e.Key, (string?)null)));
        Enum(b, "State", "What is so of an element: the states of the computer harness.", computerStates);
        Enum(b, "AccessClass", "What an action or a command may touch. A setting allows or refuses each.", _v.Map("access")!.Map("classes")!.Entries().Select(e => (e.Key, e.Value.Str("means"))));
        Enum(b, "BrowserAction", "HPD's own actions.", _v.Map("actions")!.Entries().Select(e => (e.Key, (string?)null)));
        Enum(b, "ElementCheck", "What is checked before an action, in this order. The first that fails refuses it.", _v.Map("checks")!.Entries().Select(e => (e.Key, e.Value.Str("when"))));
        var computerProofs = ComputerProofs();
        Enum(b, "Proof", "What shows that an action had its effect.", computerProofs.Concat(_v.Map("proofs")!.Entries().Select(e => (e.Key, ((YamlScalarNode)e.Value).Value))));
        Enum(b, "PageFunction", "What our script in the page can do.", Texts(_v.Map("page_script")!.Map("functions")));
        Enum(b, "HarnessWork", "A step the harness does itself.", Texts(_v.Map("harness_steps")));
        Enum(b, "StepCondition", "When a step is taken. The harness decides it.", Texts(_v.Map("conditions")));
        Enum(b, "StepRepeat", "For each of what a step is sent. Neighbours with the same one go round together.", Texts(_v.Map("repeats")));
        Enum(b, "SessionWork", "What connects to a browser, its contexts and its tabs.", SessionWork().Select(w => (w.Name, (string?)null)));
        Enum(b, "BrowserEvent", "What happened in the browser. It says that something may have changed; the page is then read.", _v.Map("events")!.Map("kinds")!.Entries().Select(e => (e.Key, e.Value.Str("note"))));
        Enum(b, "WaitKind", "What can be waited for.", _v.Map("waits")!.Entries().Select(e => (e.Key, e.Value.Str("note"))));
        Enum(b, "Refusal", "Why something was not done, or not known to be done.", Refusals());

        b.AppendLine("/// <summary>The words as the vocabulary writes them.</summary>\ninternal static partial class BrowserWords\n{");
        foreach (var name in _enums.Keys.Order(StringComparer.Ordinal))
        {
            b.AppendLine($"    public static string Token(this {name} value) => value switch\n    {{");
            foreach (var t in _enums[name]) b.AppendLine($"        {name}.{Pascal(t)} => {Q(t)},");
            b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(value)),\n    };\n");
        }
        b.AppendLine("    /// <summary>What a refusal tells the model.</summary>\n    public static string Explanation(this Refusal value) => value switch\n    {");
        foreach (var (k, text) in Refusals()) b.AppendLine($"        Refusal.{Pascal(k)} => {Q(text!)},");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(value)),\n    };\n");
        b.AppendLine("    /// <summary>Whether a class is allowed when no setting says so. <c>ask</c> is a refusal until something can ask.</summary>\n    public static bool AllowedByDefault(this AccessClass value) => value switch\n    {");
        foreach (var (k, c) in _v.Map("access")!.Map("classes")!.Entries()) b.AppendLine($"        AccessClass.{Pascal(k)} => {(c.Str("default") == "allow" ? "true" : "false")},");
        b.AppendLine("        _ => false,\n    };\n");
        b.AppendLine("    /// <summary>The refusal a BiDi error means, or <see cref=\"Refusal.BrowserError\"/>.</summary>\n    public static Refusal FromBidiError(string error) => error switch\n    {");
        foreach (var (k, to) in Texts(_v.Map("errors")!.Map("bidi"))) b.AppendLine($"        {Q(k)} => {Ref("Refusal", to!)},");
        b.AppendLine("        _ => Refusal.BrowserError,\n    };\n");
        b.AppendLine("    /// <summary>The refusal a CDP error code means, or <see cref=\"Refusal.BrowserError\"/>.</summary>\n    public static Refusal FromCdpError(int code) => code switch\n    {");
        foreach (var (k, to) in Texts(_v.Map("errors")!.Map("cdp")!.Map("codes"))) b.AppendLine($"        {k} => {Ref("Refusal", to!)},");
        b.AppendLine("        _ => Refusal.BrowserError,\n    };\n}\n");

        b.AppendLine("/// <summary>How long things take. Guesses until measured.</summary>\ninternal static class BrowserTiming\n{");
        foreach (var (k, value) in Texts(_v.Map("timing")))
            b.AppendLine(k.EndsWith("_ms", StringComparison.Ordinal)
                ? $"    public static readonly TimeSpan {Pascal(k[..^3])} = TimeSpan.FromMilliseconds({value});"
                : $"    public const int {Pascal(k)} = {value};");
        return b.AppendLine("}").ToString();
    }

    private IEnumerable<(string, string?)> Refusals()
    {
        var texts = _physical.Map("refusals")!;
        foreach (var k in _v.Map("refusals")!.List("shared"))
            yield return (k, texts.Map(k)?.Str("meaning") ?? throw new InvalidOperationException($"The computer harness has no refusal '{k}'."));
        foreach (var (k, text) in Texts(_v.Map("refusals")!.Map("own"))) yield return (k, text);
    }

    /// <summary>The proofs of the computer harness that an action here uses.</summary>
    private IEnumerable<(string, string?)> ComputerProofs()
    {
        var theirs = new HashSet<string>(StringComparer.Ordinal);
        void Find(YamlNode node)
        {
            if (node.Str("proof") is { } p) theirs.Add(p);
            foreach (var (_, child) in node.Entries()) Find(child);
            foreach (var child in node.Items()) Find(child);
        }
        Find(_a11y);
        var own = _v.Map("proofs")!.Entries().Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var p in _v.Map("actions")!.Entries().Select(a => a.Value.Map("proof")!.Str("proof")!).Distinct(StringComparer.Ordinal).Where(p => !own.Contains(p)))
            yield return theirs.Contains(p) ? (p, null) : throw new InvalidOperationException($"No proof '{p}', here or in the computer harness.");
    }

    // ------------------------------------------------------------------ actions

    private IEnumerable<(string Name, YamlNode Steps)> SessionWork()
    {
        var session = _v.Map("session")!;
        foreach (var n in new[] { "connect", "open_context", "close_context", "prepare_tab" }) yield return (n, session.Map(n)!);
        foreach (var n in new[] { "follow", "read", "hold", "unhold", "let_go", "refuse" }) yield return (n + "_sending", session.Map("sending")!.Map(n)!);
        foreach (var n in new[] { "denied", "allowed" }) yield return ("downloads_" + n, session.Map("downloads")!.Map(n)!);
        yield return ("call_page", _v.Map("page_script")!.Map("call")!);
        yield return ("find_element", _v.Map("page_script")!.Map("element")!);
        yield return ("frame_of", _v.Map("page_script")!.Map("frame_of")!);
        yield return ("closed_shadow_roots", _v.Map("page_script")!.Map("closed_shadow_roots")!);
        yield return ("browsers_own_tree", _v.Map("reading")!.Map("compare")!);
    }

    private string Actions()
    {
        var b = new StringBuilder("""
            /// <summary>What an action touches, what is checked before it and proved after it, and its steps in each protocol.</summary>
            internal static class BrowserActions
            {
                public static ActionRule For(BrowserAction action) => action switch
                {

            """);
        foreach (var (name, a) in _v.Map("actions")!.Entries()) b.AppendLine($"        BrowserAction.{Pascal(name)} => {Pascal(name)},");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(action)),\n    };\n");
        b.AppendLine("    /// <summary>The steps of connecting, contexts, tabs and the page's script. Empty: the protocol needs none, or has none.</summary>\n    public static Step[] For(SessionWork work, BrowserProtocol protocol) => (work, protocol) switch\n    {");
        foreach (var (name, _) in SessionWork())
            foreach (var p in new[] { "Cdp", "Bidi" }) b.AppendLine($"        (SessionWork.{Pascal(name)}, BrowserProtocol.{p}) => {Pascal(name)}{p},");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(work)),\n    };\n");
        b.AppendLine("    /// <summary>What an element must be for a check to pass, who looks, and the refusal when it is not.</summary>\n    public static (Refusal Refusal, PageFunction Function) For(ElementCheck check) => check switch\n    {");
        foreach (var (name, c) in _v.Map("checks")!.Entries()) b.AppendLine($"        ElementCheck.{Pascal(name)} => ({Ref("Refusal", c.Str("refusal")!)}, {Ref("PageFunction", c.Str("function")!)}),");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(check)),\n    };");

        foreach (var (name, a) in _v.Map("actions")!.Entries())
        {
            var proof = a.Map("proof")!;
            b.AppendLine($"\n    private static readonly ActionRule {Pascal(name)} = new()\n    {{");
            b.AppendLine($"        Access = {Ref("AccessClass", a.Str("access")!)},");
            b.AppendLine($"        Checks = [{string.Join(", ", a.List("checks").Select(c => Ref("ElementCheck", c)))}],");
            b.AppendLine($"        Proof = {Ref("Proof", proof.Str("proof")!)},");
            if (proof.Str("state") is { } state) b.AppendLine($"        ProofState = {Ref("State", state)},");
            if (a.Str("then") is { } then) b.AppendLine($"        Then = {Ref("WaitKind", then)},");
            b.AppendLine("        Routes =\n        [");
            foreach (var (route, way) in a.Map("routes")?.Entries() ?? [("", a)])
            {
                b.AppendLine("            new()\n            {");
                if (way.Str("css") is { } css) b.AppendLine($"                Css = {Q(css)},");
                if (way.Str("uses") is { } uses) b.AppendLine($"                Uses = {Ref("BrowserAction", uses)},");
                else
                    foreach (var p in new[] { "Cdp", "Bidi" }) b.AppendLine($"                {p} ={Steps(way.Map(p.ToLowerInvariant()), "                ")},");
                b.AppendLine("            },");
            }
            b.AppendLine("        ],\n    };");
        }
        foreach (var (name, w) in SessionWork())
            foreach (var p in new[] { "Cdp", "Bidi" }) b.AppendLine($"\n    private static readonly Step[] {Pascal(name)}{p} ={Steps(w.Map(p.ToLowerInvariant()), "        ")};");
        return b.AppendLine("}").ToString();
    }

    private string Steps(YamlNode? side, string indent)
    {
        var steps = side?.Get("steps").Items().ToList() ?? [];
        if (steps.Count == 0) return " []";
        var b = new StringBuilder("\n" + indent + "[\n");
        foreach (var s in steps)
        {
            var more = (s.Str("if") is { } when ? $" If = {Ref("StepCondition", when)}," : "") + (s.Str("repeat") is { } repeat ? $" Repeat = {Ref("StepRepeat", repeat)}," : "");
            var step = s.Str("page") is { } page ? $"new PageStep({Ref("PageFunction", page)})"
                : s.Str("harness") is { } work ? $"new HarnessStep({Ref("HarnessWork", work)})"
                : s.Str("uses") is { } uses ? $"new ActionStep({Ref("BrowserAction", uses)})"
                : $"new SendStep({Q(s.Str("send")!)}, {(s.Get("params") is { } p ? "\"\"\"" + Json(p)!.ToJsonString(Relaxed) + "\"\"\"" : "\"{}\"")}, StepTarget.{Pascal(s.Str("to") ?? "tab")})";
            b.Append(indent).Append("    ").Append(step).Append(more.Length > 0 ? " {" + more.TrimEnd(',') + " }" : "").Append(",\n");
        }
        return b.Append(indent).Append(']').ToString();
    }

    // ------------------------------------------------------------------ events and waits

    private string Events()
    {
        var kinds = _v.Map("events")!.Map("kinds")!.Entries().ToList();
        var b = new StringBuilder("/// <summary>Where the browser says that something happened.</summary>\ninternal static class BrowserEvents\n{\n");
        b.AppendLine("    /// <summary>The protocol's own events for a kind. Empty: the protocol has none.</summary>\n    public static NativeEvent[] Sources(BrowserEvent kind, BrowserProtocol protocol) => (kind, protocol) switch\n    {");
        foreach (var (k, e) in kinds)
            foreach (var p in new[] { "Cdp", "Bidi" }) b.AppendLine($"        (BrowserEvent.{Pascal(k)}, BrowserProtocol.{p}) => {Pascal(k)}{p},");
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(kind)),\n    };\n");
        b.AppendLine("    /// <summary>What an event of the protocol can mean. More than one: <see cref=\"NativeEvent.Field\"/> tells them apart.</summary>\n    public static BrowserEvent[] Kinds(BrowserProtocol protocol, string method) => (protocol, method) switch\n    {");
        foreach (var p in new[] { "Cdp", "Bidi" })
            foreach (var g in kinds.SelectMany(k => k.Value.Get(p.ToLowerInvariant()).Items().Select(e => (k.Key, Method: e.Str("event")!))).GroupBy(x => x.Method, StringComparer.Ordinal))
                b.AppendLine($"        (BrowserProtocol.{p}, {Q(g.Key)}) => [{string.Join(", ", g.Select(x => $"BrowserEvent.{Pascal(x.Key)}"))}],");
        b.AppendLine("        _ => [],\n    };\n");
        b.AppendLine("    /// <summary>The access class an event needs before the agent is told of it.</summary>\n    public static AccessClass Access(BrowserEvent kind) => kind switch\n    {");
        foreach (var (k, e) in kinds.Where(k => k.Value.Str("access") is not null)) b.AppendLine($"        BrowserEvent.{Pascal(k)} => {Ref("AccessClass", e.Str("access")!)},");
        b.AppendLine("        _ => AccessClass.Page,\n    };\n");
        b.AppendLine("    public static WaitRule For(WaitKind wait) => wait switch\n    {");
        foreach (var (k, w) in _v.Map("waits")!.Entries())
        {
            string Time(string name) => $"BrowserTiming.{Pascal((w.Str(name) ?? throw new InvalidOperationException($"waits.{k} has no {name}."))[..^3])}";
            string List(string name) => $"[{string.Join(", ", w.List(name).Select(e => Ref("BrowserEvent", e)))}]";
            b.AppendLine($"        WaitKind.{Pascal(k)} => new({List("events")}, {List("or")}, {(w.Str("function") is { } f ? Ref("PageFunction", f) : "null")}, {Time("timeout")}, {(w.Str("quiet") is null ? "TimeSpan.Zero" : Time("quiet"))}),");
        }
        b.AppendLine("        _ => throw new ArgumentOutOfRangeException(nameof(wait)),\n    };\n");
        foreach (var (k, e) in kinds)
            foreach (var p in new[] { "Cdp", "Bidi" })
            {
                var sources = e.Get(p.ToLowerInvariant()).Items().Select(s =>
                {
                    var where = s.Map("where")?.Entries().Select(w => (w.Key, ((YamlScalarNode)w.Value).Value!)).ToList() ?? [];
                    if (where.Count > 1) throw new InvalidOperationException($"events.{k}: one field tells an event apart, not {where.Count}.");
                    return $"new({Q(s.Str("event")!)}, {(s.Str("from") == "browser" ? "true" : "false")}{(where.Count == 1 ? $", {Q(where[0].Key)}, {Q(where[0].Item2)}" : "")})";
                });
                b.AppendLine($"    private static readonly NativeEvent[] {Pascal(k)}{p} = [{string.Join(", ", sources)}];");
            }
        return b.AppendLine("}").ToString();
    }

    // ------------------------------------------------------------------ keys

    private string Keys()
    {
        var keys = _v.Map("keys")!;
        var codes = File.ReadAllLines(Path.Combine(schema, "bidi", "webdriver-keys.txt")).Select(l => l.Split(' ', 2)[0]).ToHashSet(StringComparer.Ordinal);
        string Code(string hex) => codes.Contains(hex) ? $"'\\u{hex}'" : throw new InvalidOperationException($"WebDriver has no key {hex}.");
        string Key(YamlNode k) => $"new({Q(k.Map("cdp")!.Str("key")!)}, {Q(k.Map("cdp")!.Str("code")!)}, {k.Map("cdp")!.Str("vk")}, {Code(k.Str("bidi")!)}, {(k.Map("cdp")!.Str("text") is { } t ? Q(t) : "null")})";

        var b = new StringBuilder("/// <summary>A key held while another is pressed. The values are the bits of CDP's <c>modifiers</c>.</summary>\n[Flags]\ninternal enum KeyModifiers\n{\n    None = 0,\n");
        var modifiers = keys.Map("modifiers")!.Entries().ToList();
        foreach (var (k, m) in modifiers) b.AppendLine($"    {Pascal(k)} = {m.Map("cdp")!.Str("bit")},");
        b.AppendLine("}\n\n/// <summary>Keys by the computer harness's names, and the characters of a US keyboard.</summary>\ninternal static class BrowserKeys\n{");
        b.AppendLine("    /// <summary>The modifiers, in the order they are pressed.</summary>\n    public static readonly (KeyModifiers Modifier, string Name, NativeKey Key)[] Modifiers =\n    [");
        foreach (var (k, m) in modifiers) b.AppendLine($"        (KeyModifiers.{Pascal(k)}, {Q(k)}, {Key(m)}),");
        b.AppendLine("    ];\n\n    public static NativeKey? Named(string name) => name switch\n    {");
        foreach (var (k, n) in keys.Map("named")!.Entries()) b.AppendLine($"        {Q(k)} => {Key(n)},");
        var f = keys.Map("function_keys")!;
        var range = f.Str("range")!.Split('-').Select(int.Parse).ToArray();
        for (var x = range[0]; x <= range[1]; x++)
        {
            string Filled(string name) => f.Map("cdp")!.Str(name)!.Replace("{x}", x.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            var hex = (Convert.ToInt32(f.Str("bidi_from"), 16) + x - range[0]).ToString("X4", CultureInfo.InvariantCulture);
            b.AppendLine($"        \"f{x}\" => new({Q(Filled("key"))}, {Q(Filled("code"))}, {int.Parse(f.Map("cdp")!.Str("vk_from")!, CultureInfo.InvariantCulture) + x - range[0]}, {Code(hex)}, null),");
        }
        b.AppendLine("        _ => null,\n    };\n");

        b.AppendLine("    /// <summary>The key that prints a character, and whether with shift. None: it goes as text.</summary>\n    public static (NativeKey Key, bool Shift)? Printing(char character) => character switch\n    {");
        var characters = keys.Map("characters")!;
        foreach (var line in File.ReadAllLines(Path.Combine(schema, "bidi", "webdriver-codes.txt")).Select(l => l.Split(' ')))
        {
            var (code, plain, shifted) = (line[0], line[1], characters.Map("shifted")?.Str(line[0]) ?? line[2]);
            if (characters.List("left_out").Contains(code)) continue;
            var vk = characters.Map("vk")!.Str(code) ?? (code.StartsWith("Key", StringComparison.Ordinal) || code.StartsWith("Digit", StringComparison.Ordinal)
                ? ((int)char.ToUpperInvariant(plain[0])).ToString(CultureInfo.InvariantCulture) : throw new InvalidOperationException($"keys.characters has no vk for {code}."));
            foreach (var (c, shift) in new[] { (plain, "false"), (shifted, "true") }) b.AppendLine($"        {C(c[0])} => (new({Q(c)}, {Q(code)}, {vk}, {C(c[0])}, {Q(c)}), {shift}),");
        }
        b.AppendLine("        _ => null,\n    };\n");
        b.AppendLine("    /// <summary>What CDP must be told to do for a shortcut with meta, where Chrome runs on macOS.</summary>\n    public static string? MacCommand(string chord) => chord switch\n    {");
        foreach (var (k, command) in Texts(keys.Map("mac_commands"))) b.AppendLine($"        {Q(k)} => {Q(command!)},");
        return b.AppendLine("        _ => null,\n    };\n}").ToString();
    }

    // ------------------------------------------------------------------ the page script's tables

    private string PageTables()
    {
        var reading = _v.Map("reading")!;
        var aria = File.ReadAllLines(Path.Combine(schema, "aria-roles.txt"));
        var map = reading.Map("roles")!.Map("aria")!;
        foreach (var r in aria)
            if (!_enums["Role"].Contains(r) && map.Get(r) is null) throw new InvalidOperationException($"ARIA's role '{r}' has no word here.");
        foreach (var (_, to) in Texts(map)) if (to is not null) Ref("Role", to);
        foreach (var row in reading.Map("roles")!.Get("html").Items())
        {
            if (Word(row.Get("role")) is { } role) Ref("Role", role);
            if (row.Str("if") is { } when) Ref("StepCondition", when);
        }
        foreach (var (s, _) in reading.Map("states")!.Entries()) Ref("State", s);
        var view = reading.Map("view")!;
        foreach (var list in new[] { "areas", "in_line", "fold" })
            foreach (var item in view.Get(list).Items()) Ref("Role", Word(item)!);

        var tables = new JsonObject
        {
            ["roles"] = new JsonArray([.. _enums["Role"].Select(r => (JsonNode)r)]),
            ["ariaRoles"] = new JsonArray([.. aria.Select(r => (JsonNode)r)]),
            ["aria"] = Json(map),
            ["html"] = new JsonArray([.. reading.Map("roles")!.Get("html").Items().Select(row => Json(row, "css", "role", "if", "property"))]),
            ["states"] = new JsonObject(reading.Map("states")!.Entries().Where(s => s.Value.Str("css") is not null).Select(s => KeyValuePair.Create<string, JsonNode?>(s.Key, s.Value.Str("css")))),
            ["contents"] = Json(reading.Map("name")!.Get("contents")!),
            ["fold"] = Json(view.Get("fold")!),
            ["areas"] = Json(view.Get("areas")!),
            ["inLine"] = Json(view.Get("in_line")!),
            ["nameChars"] = int.Parse(view.Str("max_name_chars")!, CultureInfo.InvariantCulture),
            ["frontPercent"] = int.Parse(view.Str("front_percent")!, CultureInfo.InvariantCulture),
        };
        var b = new StringBuilder("/// <summary>What the page script reads with.</summary>\ninternal static class PageTables\n{\n");
        b.AppendLine("    /// <summary>Roles of elements and of ARIA, states, and what has its name from its contents, for the script as JSON.</summary>\n    public const string Json = \"\"\"\n        {");
        b.AppendLine(string.Join(",\n", tables.SelectMany(t => t.Key is "html" or "states" ? Lines(t.Key, t.Value!) : [$"        {Q(t.Key)}:{t.Value!.ToJsonString(Relaxed)}"])));
        b.AppendLine("        }\n        \"\"\";\n");
        b.AppendLine($"    public const int MaxCharacters = {view.Str("max_chars")};\n    public const int FrameDepth = {view.Str("frame_depth")};\n}}");
        return b.ToString();

        static IEnumerable<string> Lines(string key, JsonNode value)
        {
            var items = value is JsonArray a ? a.Select(x => x!.ToJsonString(Relaxed)).ToList() : value.AsObject().Select(p => $"{Q(p.Key)}:{p.Value!.ToJsonString(Relaxed)}").ToList();
            var (open, close) = value is JsonArray ? ("[", "]") : ("{", "}");
            yield return $"        {Q(key)}:{open}\n            {string.Join(",\n            ", items)}\n        {close}";
        }
    }

    // ------------------------------------------------------------------ raw commands

    private string Commands(string name, string protocol, CommandTables.Table table)
    {
        var b = new StringBuilder($"/// <summary>Every command of {protocol}, in the schema language CommandCatalog reads. One text for each domain, read when first asked for.</summary>\ninternal static class {name}Commands\n{{\n");
        var domains = table.Commands.GroupBy(c => c.Name[..c.Name.LastIndexOf('.')], StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        b.AppendLine($"    public static readonly string[] Domains = [{string.Join(", ", domains.Select(d => Q(d.Key)))}];\n");
        b.AppendLine("    public static ReadOnlySpan<byte> Domain(string name) => name switch\n    {");
        foreach (var d in domains)
            b.AppendLine($"        {Q(d.Key)} => \"\"\"\n            {{\n" + string.Join(",\n", d.OrderBy(c => c.Name, StringComparer.Ordinal).Select(c => "            " + Q(c.Name[(d.Key.Length + 1)..]) + ":" + Row(c).ToJsonString(Relaxed))) + "\n            }\n            \"\"\"u8,");
        b.AppendLine("        _ => default,\n    };\n");
        b.AppendLine("    /// <summary>The types the commands name.</summary>\n    public static ReadOnlySpan<byte> Types => \"\"\"\n        {");
        b.AppendLine(string.Join(",\n", table.Types.Select(t => $"        {Q(t.Key)}:{t.Value.ToJsonString(Relaxed)}")));
        return b.AppendLine("        }\n        \"\"\"u8;\n}").ToString();

        JsonObject Row(CommandTables.Command c)
        {
            Ref("AccessClass", c.Access);
            var row = new JsonObject { ["access"] = c.Access };
            if (c.Experimental) row["experimental"] = true;
            if (c.Deprecated) row["deprecated"] = true;
            if (c.Owned) row["owned"] = true;
            if (c.Scope is not null) row["scope"] = c.Scope;
            if (c.Limits.Count > 0) row["limits"] = new JsonObject(c.Limits.Select(l => KeyValuePair.Create<string, JsonNode?>(l.Key, l.Value)));
            row["params"] = c.Params.DeepClone();
            return row;
        }
    }

    // ------------------------------------------------------------------ helpers

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };

    private void Enum(StringBuilder b, string name, string summary, IEnumerable<(string Token, string? Text)> members)
    {
        var all = members.ToList();
        _enums[name] = new(all.Select(m => m.Token), StringComparer.Ordinal);
        b.AppendLine($"/// <summary>{Xml(summary)}</summary>\ninternal enum {name}\n{{");
        foreach (var (token, text) in all)
        {
            if (!string.IsNullOrEmpty(text)) b.AppendLine($"    /// <summary>{Xml(text)}</summary>");
            b.AppendLine($"    {Pascal(token)},");
        }
        b.AppendLine("}\n");
    }

    /// <summary>A member of a generated enum; refuses a word the vocabulary does not have.</summary>
    private string Ref(string name, string token) =>
        _enums[name].Contains(token) ? $"{name}.{Pascal(token)}" : throw new InvalidOperationException($"'{token}' is not one of {name}.");

    private static string? Word(YamlNode? node) => Yaml.Strings(node).FirstOrDefault();

    private static IEnumerable<(string Key, string? Text)> Texts(YamlNode? map) => map.Entries().Select(e => (e.Key, Word(e.Value)));

    /// <summary>A node as JSON, with the plain scalars of YAML's core schema. With names: only those of a map.</summary>
    private static JsonNode? Json(YamlNode? node, params string[] only) => node switch
    {
        YamlMappingNode m => new JsonObject(m.Entries().Where(e => only.Length == 0 || only.Contains(e.Key)).Select(e => KeyValuePair.Create(e.Key, Json(e.Value)))),
        YamlSequenceNode s => new JsonArray([.. s.Children.Select(c => Json(c))]),
        YamlScalarNode { Style: not ScalarStyle.Plain } s => JsonValue.Create(s.Value),
        YamlScalarNode { Value: null or "" or "null" or "~" } => null,
        YamlScalarNode { Value: "true" or "false" } s => JsonValue.Create(s.Value == "true"),
        YamlScalarNode s when int.TryParse(s.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i) => JsonValue.Create(i),
        YamlScalarNode s => JsonValue.Create(s.Value),
        _ => throw new InvalidOperationException($"YAML node {node} is not supported."),
    };

    private static string Q(string s) => "\"" + JavaScriptEncoder.UnsafeRelaxedJsonEscaping.Encode(s) + "\"";
    private static string C(char c) => c switch { '\'' => "'\\''", '\\' => "'\\\\'", _ => $"'{c}'" };
    private static string Xml(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").ReplaceLineEndings(" ");

    // Canonical tokens are lowercase run-together words (ARIA style); these splits give the C# names the computer harness has.
    private static readonly Dictionary<string, string> Splits = new(StringComparer.Ordinal)
    {
        ["alertdialog"] = "AlertDialog", ["columnheader"] = "ColumnHeader", ["rowheader"] = "RowHeader", ["menubar"] = "MenuBar", ["menubutton"] = "MenuButton",
        ["menuitem"] = "MenuItem", ["tablist"] = "TabList", ["tabpanel"] = "TabPanel", ["radiogroup"] = "RadioGroup", ["listbox"] = "ListBox", ["listitem"] = "ListItem",
        ["combobox"] = "ComboBox", ["scrollarea"] = "ScrollArea", ["scrollbar"] = "ScrollBar", ["progressbar"] = "ProgressBar", ["spinbutton"] = "SpinButton",
        ["textbox"] = "TextBox", ["treeitem"] = "TreeItem", ["webarea"] = "WebArea", ["contentinfo"] = "ContentInfo", ["haspopup"] = "HasPopup", ["readonly"] = "ReadOnly",
        ["multiselectable"] = "MultiSelectable",
    };

    private static string Pascal(string token) => string.Concat(token.Split('_').Select(p => Splits.TryGetValue(p, out var s) ? s : char.ToUpperInvariant(p[0]) + p[1..]));
}
