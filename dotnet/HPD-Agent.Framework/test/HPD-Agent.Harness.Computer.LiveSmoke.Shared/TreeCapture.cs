using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A walked window, saved whole: every node's canonical facts (role, states, name, description, bounds, properties,
/// identity, each with its evidence) and its native facts (role, subrole, detail). The live smokes write it from a real
/// app; unit tests load it back as the <see cref="ObservedTree"/> a backend returned, to replay role mapping and the
/// presentation of the tree (TreeDistillation.Proposal.md section 6). One format for both.
/// </summary>
internal static class TreeCapture
{
    public const string Format = "hpd-tree-capture/1";

    /// <summary>What a capture says about where it came from.</summary>
    public sealed record Header(string App, string Toolkit, AccessibilityPlatform Platform, string? Title, string Source, long WalkMs);

    public static async Task SaveAsync(string path, Header header, ObservedTree tree)
    {
        var nodes = new JsonArray();
        foreach (var n in tree.Nodes)
        {
            var node = new JsonObject
            {
                ["index"] = n.Index,
                ["parent"] = n.Parent,
                ["depth"] = n.Depth,
                ["role"] = RoleInfo.Token(n.Role.Role),
                ["variant"] = n.Role.Variant,
                ["matched"] = n.Role.Matched,
                ["present"] = Strings(n.States.Present.Select(StateInfo.Token).Order(StringComparer.Ordinal)),
                ["unknown"] = Strings(n.States.Unknown.Select(StateInfo.Token).Order(StringComparer.Ordinal)),
                ["hooks"] = Strings(n.States.Hooks.Select(StateInfo.Token).Order(StringComparer.Ordinal)),
                ["name"] = Write(n.Name, v => v),
                ["description"] = Write(n.Description, v => v),
                ["bounds"] = Write(n.Bounds, r => new JsonArray(r.X, r.Y, r.Width, r.Height)),
                ["native_id"] = n.Identity.NativeId,
                ["fields"] = new JsonObject(n.Identity.Fields.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => KeyValuePair.Create(f.Key, (JsonNode?)f.Value))),
                ["native_role"] = n.NativeRole,
                ["native_subrole"] = n.NativeSubrole,
                ["unwalked"] = n.Unwalked is { } cut ? new JsonObject { ["kind"] = cut.Kind, ["children"] = cut.Children, ["detail"] = cut.Detail } : null,
                ["detail"] = new JsonObject(n.NativeDetail.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => KeyValuePair.Create(d.Key, (JsonNode?)Strings(d.Value)))),
                ["properties"] = new JsonObject(n.Properties.OrderBy(p => PropertyInfo.Token(p.Key), StringComparer.Ordinal)
                    .Select(p => KeyValuePair.Create(PropertyInfo.Token(p.Key), (JsonNode?)Write(p.Value, v => v)))),
            };
            nodes.Add((JsonNode)node);
        }
        var doc = new JsonObject
        {
            ["format"] = Format,
            ["app"] = header.App,
            ["toolkit"] = header.Toolkit,
            ["platform"] = header.Platform.ToString(),
            ["title"] = header.Title,
            ["source"] = header.Source,
            ["walk_ms"] = header.WalkMs,
            ["window"] = tree.Window.Value,
            ["complete"] = tree.Complete,
            ["incomplete_reason"] = tree.IncompleteReason,
            ["node_count"] = tree.Nodes.Count,
            ["nodes"] = nodes,
        };
        await File.WriteAllTextAsync(path, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    public static (Header Header, ObservedTree Tree) Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (root.GetProperty("format").GetString() != Format) throw new InvalidDataException($"{path} is not a {Format} capture");
        var header = new Header(root.GetProperty("app").GetString()!, root.GetProperty("toolkit").GetString()!,
            Enum.Parse<AccessibilityPlatform>(root.GetProperty("platform").GetString()!), Str(root, "title"), root.GetProperty("source").GetString()!,
            root.GetProperty("walk_ms").GetInt64());
        var window = new WindowId(root.GetProperty("window").GetString()!);
        var nodes = new List<ObservedNode>();
        foreach (var n in root.GetProperty("nodes").EnumerateArray())
        {
            RoleInfo.TryParse(n.GetProperty("role").GetString()!, out var role);
            nodes.Add(new ObservedNode(
                n.GetProperty("index").GetInt32(),
                n.GetProperty("parent").ValueKind == JsonValueKind.Null ? null : n.GetProperty("parent").GetInt32(),
                n.GetProperty("depth").GetInt32(),
                new RoleResolution(role, Str(n, "variant"), n.GetProperty("matched").GetBoolean(), false, false),
                new StateResolution(States(n, "present"), States(n, "unknown"), States(n, "hooks")),
                ReadEvidence(n.GetProperty("name"), e => e.GetString()!),
                ReadEvidence(n.GetProperty("description"), e => e.GetString()!),
                ReadEvidence(n.GetProperty("bounds"), e => new Rect(e[0].GetDouble(), e[1].GetDouble(), e[2].GetDouble(), e[3].GetDouble())),
                new ElementIdentity(window, n.GetProperty("native_id").GetString()!,
                    n.GetProperty("fields").EnumerateObject().ToDictionary(f => f.Name, f => f.Value.GetString()!, StringComparer.Ordinal)),
                Str(n, "native_role"), Str(n, "native_subrole"),
                n.GetProperty("detail").EnumerateObject().ToDictionary(d => d.Name, d => (IReadOnlyList<string>)d.Value.EnumerateArray().Select(v => v.GetString()!).ToList(), StringComparer.Ordinal),
                n.GetProperty("properties").EnumerateObject().Where(p => PropertyInfo.TryParse(p.Name, out _))
                    .ToDictionary(p => { PropertyInfo.TryParse(p.Name, out var prop); return prop; }, p => ReadEvidence(p.Value, e => e.GetString()!)))
            { Unwalked = n.TryGetProperty("unwalked", out var u) && u.ValueKind == JsonValueKind.Object
                ? new WalkCut(u.GetProperty("kind").GetString()!, u.GetProperty("children").ValueKind == JsonValueKind.Number ? u.GetProperty("children").GetInt32() : null, u.GetProperty("detail").GetString()!)
                : null });
        }
        return (header, new ObservedTree(window, nodes, root.GetProperty("complete").GetBoolean(), Str(root, "incomplete_reason")));
    }

    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)v).ToArray());

    private static JsonObject Write<T>(Evidence<T> e, Func<T, JsonNode?> value) => e.Kind switch
    {
        EvidenceKind.Known => new JsonObject { ["known"] = value(e.Value!) },
        EvidenceKind.Absent => new JsonObject { ["absent"] = e.Reason },
        _ => new JsonObject { ["unknown"] = e.Reason },
    };

    private static Evidence<T> ReadEvidence<T>(JsonElement e, Func<JsonElement, T> value) =>
        e.TryGetProperty("known", out var k) ? Evidence<T>.Known(value(k))
        : e.TryGetProperty("absent", out var a) ? Evidence<T>.Absent(a.ValueKind == JsonValueKind.Null ? null : a.GetString())
        : Evidence<T>.Unknown(e.TryGetProperty("unknown", out var u) && u.ValueKind != JsonValueKind.Null ? u.GetString() : null);

    private static HashSet<State> States(JsonElement n, string key) =>
        n.GetProperty(key).EnumerateArray().Select(s => StateInfo.TryParse(s.GetString()!, out var st) ? st : (State?)null).OfType<State>().ToHashSet();

    private static string? Str(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A capture's file name: platform, toolkit and app, lower-case.</summary>
    public static string FileName(Header h) => string.Create(CultureInfo.InvariantCulture, $"{h.Platform.ToString().ToLowerInvariant()}-{h.Toolkit}-{h.App}.tree.json");
}
