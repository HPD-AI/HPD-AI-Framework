using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ComputerUse.CodeGen;
using YamlDotNet.RepresentationModel;

namespace HPD.Agent.Browser.CodeGen;

/// <summary>
/// Every command of both protocols in one small schema language, which CommandCatalog in the harness reads:
///   "string" "integer" "number" "boolean" "null" "any"  a basic type
///   {"ref":"Page.FrameId"}                              a type of the same protocol's table
///   {"enum":["a","b"]}                                  one of these texts
///   {"const":1}                                         this value
///   {"list":T,"filled":true}                            a list, not empty when filled
///   {"tuple":[T,T]}                                     a list of exactly these
///   {"fields":{"a":T,"b?":T},"open":true}               an object; ? may be left out; open: other names too
///   {"any":[T,T]}                                       one of these
///   {"range":[low,high],"whole":true}                   a number between, null for no limit; whole: without a fraction
/// </summary>
internal sealed class CommandTables(string schema, YamlMappingNode raw)
{
    internal sealed record Command(string Name, string Access, JsonNode Params)
    {
        public bool Experimental { get; init; }
        public bool Deprecated { get; init; }
        public bool Owned { get; init; }
        public string? Scope { get; init; }
        public Dictionary<string, string> Limits { get; init; } = [];
    }
    internal sealed record Table(List<Command> Commands, SortedDictionary<string, JsonNode> Types);

    private string Access(string protocol, string command)
    {
        var dot = command.LastIndexOf('.');
        var given = raw.Map(protocol)!.Get(command[..dot]) ?? throw new InvalidOperationException($"raw.{protocol} has no access class for {command}.");
        if (given is YamlScalarNode s) return s.Value!;
        return given.Map("except")!.Entries().FirstOrDefault(e => Yaml.Strings(e.Value).Contains(command[(dot + 1)..])).Key ?? given.Str("default")!;
    }

    private bool Owned(string protocol, string command) => raw.Map("harness_owned")!.List(protocol).Contains(command);

    private static JsonNode Ref(string name) => new JsonObject { ["ref"] = name };

    // ------------------------------------------------------------------ CDP

    public Table Cdp()
    {
        var domains = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var file in new[] { "browser_protocol.json", "js_protocol.json" })
            foreach (var d in JsonDocument.Parse(File.ReadAllText(Path.Combine(schema, "cdp", file))).RootElement.GetProperty("domains").EnumerateArray())
                domains.Add(d.GetProperty("domain").GetString()!, d);
        var types = new SortedDictionary<string, JsonNode>(StringComparer.Ordinal);
        var limits = raw.Get("parameters").Items().ToList();
        var commands = new List<Command>();
        foreach (var (domain, d) in domains)
        {
            if (!d.TryGetProperty("commands", out var all)) continue;
            foreach (var c in all.EnumerateArray())
            {
                var name = $"{domain}.{c.GetProperty("name").GetString()}";
                commands.Add(new(name, Access("cdp", name), Fields(c, "parameters", domain))
                {
                    Experimental = Flag(c, "experimental") || Flag(d, "experimental"),
                    Deprecated = Flag(c, "deprecated") || Flag(d, "deprecated"),
                    Owned = Owned("cdp", name),
                    Limits = limits.Where(l => l.Str("command") == name).ToDictionary(l => l.Str("parameter")!, l => l.Str("class")!),
                });
            }
        }
        return new(commands, types);

        static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.GetBoolean();

        JsonNode Fields(JsonElement of, string property, string domain)
        {
            var fields = new JsonObject();
            if (of.TryGetProperty(property, out var list))
                foreach (var p in list.EnumerateArray()) fields[p.GetProperty("name").GetString() + (Flag(p, "optional") ? "?" : "")] = Type(p, domain);
            return new JsonObject { ["fields"] = fields };
        }

        JsonNode Type(JsonElement t, string domain)
        {
            if (t.TryGetProperty("$ref", out var r))
            {
                var name = r.GetString()!;
                if (!name.Contains('.')) name = $"{domain}.{name}";
                if (types.TryAdd(name, "any"))       // before its own type is read: a type can hold itself
                {
                    var owner = name[..name.IndexOf('.')];
                    types[name] = Type(domains[owner].GetProperty("types").EnumerateArray().First(x => $"{owner}.{x.GetProperty("id").GetString()}" == name), owner);
                }
                return Ref(name);
            }
            if (t.TryGetProperty("enum", out var values)) return new JsonObject { ["enum"] = new JsonArray([.. values.EnumerateArray().Select(v => (JsonNode)v.GetString()!)]) };
            return t.GetProperty("type").GetString() switch
            {
                "array" => new JsonObject { ["list"] = Type(t.GetProperty("items"), domain) },
                "object" => t.TryGetProperty("properties", out _) ? Fields(t, "properties", domain) : new JsonObject { ["fields"] = new JsonObject(), ["open"] = true },
                "binary" => "string",
                var basic and ("string" or "integer" or "number" or "boolean" or "any") => basic,
                var other => throw new InvalidOperationException($"CDP type '{other}' is not supported."),
            };
        }
    }

    // ------------------------------------------------------------------ BiDi

    public Table Bidi()
    {
        var cddl = new CddlRules();
        cddl.Add(File.ReadAllText(Path.Combine(schema, "bidi", "remote.cddl")), "remote.cddl");
        foreach (var file in Directory.GetFiles(Path.Combine(schema, "bidi"), "*.cddl").Order(StringComparer.Ordinal))
            if (Path.GetFileName(file) is not ("remote.cddl" or "local.cddl")) cddl.Add(File.ReadAllText(file), Path.GetFileName(file));
        var listed = File.ReadAllLines(Path.Combine(schema, "bidi-commands.txt")).Select(l => l.Split(' ')[0]).ToHashSet(StringComparer.Ordinal);
        var methods = cddl.Methods().Where(m => listed.Contains(m.Method)).ToDictionary(m => m.Method, m => m.Params, StringComparer.Ordinal);
        if (listed.FirstOrDefault(n => !methods.ContainsKey(n)) is { } missing) throw new InvalidOperationException($"{missing} is listed, and has no definition in the pinned CDDL.");

        var types = new SortedDictionary<string, JsonNode>(StringComparer.Ordinal);
        var scopes = raw.Map("scope")!.Entries().SelectMany(s => Yaml.Strings(s.Value).Select(c => (Command: c, Scope: s.Key))).ToDictionary(s => s.Command, s => s.Scope, StringComparer.Ordinal);
        return new(methods.Select(m => new Command(m.Key, Access("bidi", m.Key), Object(m.Value)) { Owned = Owned("bidi", m.Key), Scope = scopes.GetValueOrDefault(m.Key) }).ToList(), types);

        JsonNode Object(CddlType type)
        {
            var shapes = cddl.Members(type).Select(JsonNode (members) =>
            {
                var fields = new JsonObject();
                foreach (var (k, (optional, t)) in members) if (k != CddlRules.AnyKey) fields[k + (optional ? "?" : "")] = Type(t);
                var shape = new JsonObject { ["fields"] = fields };
                if (members.ContainsKey(CddlRules.AnyKey)) shape["open"] = true;
                return shape;
            }).DistinctBy(s => s.ToJsonString()).ToList();
            return Any(shapes);
        }

        static JsonNode Any(List<JsonNode> options)
        {
            if (options.Count == 1) return options[0];
            if (options.All(o => o is JsonObject e && e.ContainsKey("enum")))
                return new JsonObject { ["enum"] = new JsonArray([.. options.SelectMany(o => o["enum"]!.AsArray()).Select(v => (JsonNode)v!.GetValue<string>())]) };
            return new JsonObject { ["any"] = new JsonArray([.. options]) };
        }

        JsonNode Type(CddlType type)
        {
            switch (type)
            {
                case CddlType.Text t: return new JsonObject { ["enum"] = new JsonArray(t.Value) };
                case CddlType.Number n: return new JsonObject { ["const"] = JsonNode.Parse(n.Raw) };
                case CddlType.Or or: return Any(or.Options.Select(Type).ToList());
                case CddlType.Range or CddlType.AtLeast:
                    var (low, high) = type is CddlType.Range range ? (range.Low, (CddlType?)range.High) : (((CddlType.AtLeast)type).Low, null);
                    return new JsonObject { ["range"] = new JsonArray(Limit(low), high is null ? null : Limit(high)) };
                case CddlType.Group { Open: '[' } list:
                    if (list.Choices is [{ Count: > 1 } each] && each.All(e => e is { Key: null, Occurs: ' ' })) return new JsonObject { ["tuple"] = new JsonArray([.. each.Select(e => Type(e.Type))]) };
                    if (list.Choices is not [[{ Key: null } of]]) throw new InvalidOperationException($"CDDL list {list} is not supported.");
                    var items = new JsonObject { ["list"] = Type(of.Type) };
                    if (of.Occurs == '+') items["filled"] = true;
                    return items;
                case CddlType.Group { Open: '(' } g when g.Choices.All(c => c.All(e => e.Key is null)):   // parentheses around types
                    return Any(g.Choices.SelectMany(c => c).Select(e => Type(e.Type)).ToList());
                case CddlType.Group: return Object(type);
                case CddlType.Ref r:
                    switch (r.Name)
                    {
                        case "text" or "tstr": return "string";
                        case "bool": return "boolean";
                        case "true" or "false": return new JsonObject { ["const"] = r.Name == "true" };
                        case "float" or "number": return "number";
                        case "int" or "uint": return "integer";
                        case "null" or "any": return r.Name;
                    }
                    if (!cddl.Rules.TryGetValue(r.Name, out var rule)) throw new InvalidOperationException($"CDDL type '{r.Name}' is not in the pinned files.");
                    // js-int and js-uint are ranges of whole numbers.
                    if (r.Name is "js-int" or "js-uint") return r.Name == "js-int" ? "integer" : new JsonObject { ["range"] = new JsonArray(0, null), ["whole"] = true };
                    if (types.TryAdd(r.Name, "any")) types[r.Name] = Type(rule);
                    return Ref(r.Name);
                default: throw new InvalidOperationException($"CDDL type {type} is not supported.");
            }
        }

        static JsonNode Limit(CddlType t) => t is CddlType.Number n ? JsonNode.Parse(n.Raw)! : throw new InvalidOperationException($"CDDL limit {t} is not a number.");
    }
}
