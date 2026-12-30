using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent;

/// <summary>The wire description of a settings type: its schema and the nested whole-value record each member holds.</summary>
public sealed record SettingsDescription(Type Type, JsonObject Schema, IReadOnlyDictionary<string, Type> WholeValues);

/// <summary>
/// One run layer: its settings, the reset pointers it carries and the path used in errors. When a host stores the pointers with a
/// section prefix (<c>/toolOutputs/maxInlineResultBytes</c>), <paramref name="Resets"/> holds the pointers relative to this settings object,
/// <paramref name="ResetPrefix"/> is the prefix errors put back, and <paramref name="ResetLocation"/> is where errors say they were found.
/// </summary>
public readonly record struct SettingsLayer<T>(T Value, ImmutableArray<string> Resets = default, string Path = "run", string ResetPrefix = "", string? ResetLocation = null) where T : class;

/// <summary>The member a reset pointer names: the top-level entry plus the wire-name segments from it down through nested groups.</summary>
public sealed class SettingsReset<T> where T : class
{
    internal SettingsReset(SettingsMember<T> member, string[] segments) { Member = member; Segments = segments; Path = string.Join('.', segments); }

    /// <summary>Gets the top-level table entry the pointer starts at.</summary>
    public SettingsMember<T> Member { get; }

    /// <summary>Gets the decoded wire-name segments, outermost first.</summary>
    internal string[] Segments { get; }

    /// <summary>Gets the dotted wire path, such as <c>turn.completeSilence</c>.</summary>
    public string Path { get; }
}

/// <summary>
/// Table-driven runtime for <c>[AgentConfig]</c> records: layering, resets, strict JSON, schema, equality. It walks the generated
/// <see cref="ISettings{TSelf}.Members"/> table and uses no reflection.
/// </summary>
public static class Settings
{
    /// <summary>Creates the structured error every strict check throws.</summary>
    public static AgentRunConfigurationException Error(string code, string path, string message) => new(code, path, message);

    /// <summary>Returns whether the named member (wire name) was set on the instance.</summary>
    public static bool IsSet<T>(T settings, string member) where T : class, ISettings<T>
        => Find<T>(member)?.IsSet(settings) ?? throw new ArgumentException($"'{member}' is not a member of {typeof(T).Name}.", nameof(member));

    /// <summary>Returns the table entry with the given wire name, or null.</summary>
    public static SettingsMember<T>? Find<T>(string member) where T : class, ISettings<T>
    {
        foreach (var entry in T.Members) if (entry.OnWire && string.Equals(entry.Name, member, StringComparison.Ordinal)) return entry;
        return null;
    }

    /// <summary>
    /// Returns a copy with the named members returned to unset (not explicit null): the member reads as its default again and a run layer
    /// that carries the copy leaves it to the layer beneath. Members are named by property name (<c>nameof(Override)</c>), so a
    /// <see cref="ProcessLocalAttribute"/> member can be named too.
    /// </summary>
    public static T Unset<T>(T settings, params string[] properties) where T : class, ISettings<T>
    {
        var result = settings;
        foreach (var property in properties)
        {
            SettingsMember<T>? found = null;
            foreach (var entry in T.Members) if (string.Equals(entry.PropertyName, property, StringComparison.Ordinal)) { found = entry; break; }
            result = (found ?? throw new ArgumentException($"'{property}' is not a member of {typeof(T).Name}.", nameof(properties))).Clear(result);
        }
        return result;
    }

    /// <summary>
    /// Layers <paramref name="higher"/> over <paramref name="lower"/>: a member the higher layer sets is combined with the lower
    /// value by its <see cref="Combine"/> rule; a member it leaves unset keeps the lower value and presence.
    /// </summary>
    public static T Layer<T>(T lower, T higher, string path = "settings", string lowerLayer = "the lower layer", string higherLayer = "the higher layer")
        where T : class, ISettings<T>
    {
        if (higher is ISettingsLayering<T> layering && layering.LayerOver(lower, path) is { } replaced) return replaced;
        return LayerMembers(lower, higher, path, lowerLayer, higherLayer);
    }

    /// <summary>
    /// Layers member by member only, without asking <see cref="ISettingsLayering{TSelf}"/>: each member the higher layer sets is combined with
    /// the lower value by its rule. For code that has already decided the two layers belong together (provider resolution).
    /// </summary>
    public static T LayerMembers<T>(T lower, T higher, string path = "settings", string lowerLayer = "the lower layer", string higherLayer = "the higher layer")
        where T : class, ISettings<T>
    {
        var result = lower;
        foreach (var member in T.Members)
            if (member.IsSet(higher)) result = member.Merge(result, higher, path + "." + member.Name, lowerLayer, higherLayer);
        return result;
    }

    /// <summary>Refuses a run layer that sets a definition-only member.</summary>
    public static void ValidateRun<T>(T layer, string path = "run") where T : class, ISettings<T>
    {
        foreach (var member in T.Members) member.ValidateRun(layer, path);
    }

    /// <summary>Returns the wire name of the first <see cref="ProcessLocalAttribute"/> member the instance sets, or null; such a member has no wire form.</summary>
    public static string? FirstProcessLocalSet<T>(T settings) where T : class, ISettings<T>
    {
        foreach (var member in T.Members) if (!member.OnWire && member.IsSet(settings)) return member.PropertyName;
        return null;
    }

    /// <summary>Lists each process-local member the instance sets, at any depth of nested groups, by <c>path.member</c>; out-of-band members are not listed.</summary>
    internal static IReadOnlyList<ProcessLocalValue> ProcessLocalValues<T>(T settings, string path) where T : class, ISettings<T>
    {
        var found = new List<ProcessLocalValue>();
        foreach (var member in T.Members) member.CollectProcessLocal(settings, path + ".", found);
        return found;
    }

    /// <summary>Lists each member the instance sets that a run may set only in code (<see cref="RunConfigAttribute.CodeOnly"/>), by <c>path.member</c>.</summary>
    internal static IReadOnlyList<ProcessLocalValue> CodeOnlyValues<T>(T settings, string path) where T : class, ISettings<T>
    {
        var found = new List<ProcessLocalValue>();
        foreach (var member in T.Members) member.CollectCodeOnly(settings, path + ".", found);
        return found;
    }

    /// <summary>Returns the instance without its process-local members, at any depth of nested groups; out-of-band members stay.</summary>
    internal static T ClearProcessLocal<T>(T settings) where T : class, ISettings<T>
    {
        foreach (var member in T.Members) settings = member.ClearProcessLocal(settings);
        return settings;
    }

    /// <summary>Carries every off-wire member <paramref name="source"/> sets to <paramref name="target"/>; the way a copy made through JSON gets back what JSON cannot hold.</summary>
    internal static T CopyOffWire<T>(T target, T source) where T : class, ISettings<T>
    {
        foreach (var member in T.Members) target = member.CopyOffWire(target, source);
        return target;
    }

    /// <summary>Returns whether any member of the instance, at any depth of nested groups, is set.</summary>
    public static bool AnySet<T>(T settings) where T : class, ISettings<T>
    {
        foreach (var member in T.Members) if (member.IsSet(settings)) return true;
        return false;
    }

    /// <summary>
    /// Parses a reset pointer (RFC 6901, relative to this settings object) to the member it names. A pointer has one camel-case segment per
    /// level: <c>/readAloud</c> names a member, <c>/turn/completeSilence</c> a member of the nested group <c>turn</c>, and <c>/turn</c> the
    /// whole group, which returns to the definition's value.
    /// </summary>
    public static SettingsReset<T> ParseReset<T>(string? pointer, string path = "run", string pointerPrefix = "", string? resetLocation = null) where T : class, ISettings<T>
    {
        var location = resetLocation ?? path + ".resets";
        var shown = pointerPrefix + pointer;
        if (string.IsNullOrEmpty(pointer))
            throw Error("override_reset_invalid", location, $"{location}: the root pointer is not a valid reset; name a member.");
        if (pointer[0] != '/')
            throw Error("override_reset_invalid", location, $"{location}: '{shown}' is not an RFC 6901 pointer.");
        var text = pointer.Substring(1);
        if (text.Length == 0 || text.Contains("//") || text.EndsWith('/'))
            throw Error("override_reset_invalid", location, $"{location}: '{shown}' is not a valid non-root RFC 6901 pointer.");
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '~' && (i + 1 >= text.Length || text[i + 1] is not ('0' or '1')))
                throw Error("override_reset_invalid", location, $"{location}: '{shown}' is not a valid non-root RFC 6901 pointer.");
        var segments = text.Split('/').Select(static part => part.Replace("~1", "/").Replace("~0", "~")).ToArray();
        var member = Find<T>(segments[0]);
        if (member is null)
            throw Error("override_reset_unknown", location, $"{location}: '{shown}' does not name a member of this setting.");
        switch (member.CheckReset(segments, 0, out var leaf))
        {
            case ResetCheck.Unknown:
                throw Error("override_reset_unknown", location, $"{location}: '{shown}' does not name a member of this setting.");
            case ResetCheck.NotRunSettable:
                throw Error("override_not_overridable", path + "." + leaf, $"{path}.{leaf} cannot be changed for a run, so it cannot be reset.");
        }
        return new SettingsReset<T>(member, segments);
    }

    private static IEnumerable<string> SetPaths<T>(T value) where T : class, ISettings<T>
    {
        var paths = new List<string>();
        foreach (var member in T.Members) member.CollectSet(value, "", paths);
        return paths;
    }

    private static bool Under(string path, string target) => path == target || path.StartsWith(target + ".", StringComparison.Ordinal);

    /// <summary>The first set member under the reset's path whose rule only tightens, or null.</summary>
    private static string? TightenedUnder<T>(SettingsReset<T> reset, IEnumerable<string> setPaths) where T : class, ISettings<T>
    {
        var leaves = Leaves<T>();
        foreach (var path in setPaths)
            if (Under(path, reset.Path) && leaves.TryGetValue(path, out var leaf) && leaf.Tightens) return path;
        return null;
    }

    private static Dictionary<string, SettingsLeaf> Leaves<T>() where T : class, ISettings<T>
    {
        var leaves = new List<SettingsLeaf>();
        foreach (var member in T.Members) member.CollectLeaves("", leaves);
        return leaves.ToDictionary(static leaf => leaf.Path, StringComparer.Ordinal);
    }

    /// <summary>
    /// The effective settings of a run: the definition layered with each run layer in order. A reset pointer returns its member to
    /// the definition's value (not the library default), undoing the layers beneath. A reset cannot loosen a <see cref="Combine.Narrow"/>,
    /// <see cref="Combine.Subset"/> or <see cref="Combine.Limit"/> member a lower run layer changed, and a layer cannot both set and reset a member.
    /// </summary>
    public static T Resolve<T>(T definition, IEnumerable<SettingsLayer<T>> layers) where T : class, ISettings<T>
    {
        var result = definition; var touched = new HashSet<string>(StringComparer.Ordinal); var lowerName = "the definition";
        foreach (var layer in layers)
        {
            ValidateRun(layer.Value, layer.Path);
            var resets = layer.Resets.IsDefault ? ImmutableArray<string>.Empty : layer.Resets;
            foreach (var pointer in resets)
            {
                var reset = ParseReset<T>(pointer, layer.Path, layer.ResetPrefix, layer.ResetLocation);
                var location = layer.Path + "." + reset.Path;
                if (reset.Member.AnySetAt(layer.Value, reset.Segments, 0))
                    throw Error("override_reset_conflict", location, $"{location} is both given a value and reset in the same layer.");
                if (TightenedUnder(reset, touched) is { } tightened)
                {
                    var where = layer.Path + "." + tightened;
                    throw Error("override_narrow_violation", where, $"{where} would drop what {lowerName} set; {layer.Path} cannot reset a member that only tightens.");
                }
                result = reset.Member.ResetAt(result, definition, reset.Segments, 0);
                touched.RemoveWhere(path => Under(path, reset.Path));
            }
            result = Layer(result, layer.Value, layer.Path, lowerName, layer.Path);
            foreach (var path in SetPaths(layer.Value)) touched.Add(path);
            lowerName = layer.Path;
        }
        return result;
    }

    /// <summary>
    /// Stacks two run layers into one layer that resolves the same way: the higher layer's resets clear the member from the lower value
    /// and are kept (they must still restore the definition's value), its set members are layered over the lower value, and a reset the
    /// higher layer then supersedes with a value is dropped. A higher reset of a <see cref="Combine.Narrow"/>, <see cref="Combine.Subset"/> or <see cref="Combine.Limit"/>
    /// member the lower layer changed is refused, exactly as <see cref="Resolve{T}"/> refuses it.
    /// </summary>
    public static (T Value, ImmutableArray<string> Resets) Compose<T>(T lower, ImmutableArray<string> lowerResets, T higher, ImmutableArray<string> higherResets,
        string path = "run", string pointerPrefix = "", string? resetLocation = null) where T : class, ISettings<T>
    {
        var kept = new List<(string Pointer, SettingsReset<T> Reset)>();
        void Keep(SettingsReset<T> reset, string pointer) { if (!kept.Any(entry => entry.Reset.Path == reset.Path)) kept.Add((pointer, reset)); }
        foreach (var pointer in lowerResets.IsDefault ? ImmutableArray<string>.Empty : lowerResets) Keep(ParseReset<T>(pointer, path, pointerPrefix, resetLocation), pointer);
        var value = lower;
        foreach (var pointer in higherResets.IsDefault ? ImmutableArray<string>.Empty : higherResets)
        {
            var reset = ParseReset<T>(pointer, path, pointerPrefix, resetLocation);
            var location = path + "." + reset.Path;
            if (reset.Member.AnySetAt(higher, reset.Segments, 0))
                throw Error("override_reset_conflict", location, $"{location} is both given a value and reset in the same layer.");
            if (TightenedUnder(reset, SetPaths(value)) is { } tightened)
            {
                var where = path + "." + tightened;
                throw Error("override_narrow_violation", where, $"{where} would drop what the lower layer set; {path} cannot reset a member that only tightens.");
            }
            value = reset.Member.ClearAt(value, reset.Segments, 0);
            Keep(reset, pointer);
        }
        value = Layer(value, higher, path, "the lower layer", path);

        // A reset the higher layer then supersedes with a value is dropped (a layer cannot both set and reset a member). A reset of a whole
        // group the higher layer partly sets becomes a reset of each remaining member, so the unset members still return to the definition.
        var higherSet = SetPaths(higher).ToHashSet(StringComparer.Ordinal);
        var resets = new List<string>();
        foreach (var (pointer, reset) in kept)
        {
            if (higherSet.Contains(reset.Path)) continue;
            if (!higherSet.Any(set => Under(set, reset.Path))) { if (!resets.Contains(pointer)) resets.Add(pointer); continue; }
            foreach (var leaf in Leaves<T>().Values)
            {
                if (!Under(leaf.Path, reset.Path) || !leaf.RunSettable || higherSet.Contains(leaf.Path)) continue;
                var expanded = "/" + string.Join("/", leaf.Path.Split('.').Select(static part => part.Replace("~", "~0").Replace("/", "~1")));
                if (!resets.Contains(expanded)) resets.Add(expanded);
            }
        }
        return (value, resets.ToImmutableArray());
    }

    /// <summary>Reads settings strictly. With <paramref name="run"/> true, a definition-only member is refused.</summary>
    public static T FromJson<T>(JsonElement json, string path = "settings", bool run = false) where T : class, ISettings<T>, new()
    {
        if (json.ValueKind != JsonValueKind.Object)
            throw Error("override_invalid_type", path, $"{path}: expected an object.");
        var result = new T(); var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in json.EnumerateObject())
        {
            var location = path + "." + property.Name;
            if (!seen.Add(property.Name))
                throw Error("override_duplicate_member", location, $"{location} is given more than once.");
            var member = Find<T>(property.Name)
                ?? throw Error("override_unknown_member", location, $"{location} is not a known setting; names are case-sensitive.");
            if (run && !member.RunSettable)
                throw Error("override_not_overridable", location, $"{location} cannot be changed for a run.");
            if (run && member.CodeOnly)
                throw Error("override_not_overridable", location, $"{location} can only be chosen in code, not by a run configuration that is sent or stored.");
            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                if (!member.Nullable) throw Error("override_null_not_allowed", location, $"{location} cannot be null.");
                result = member.SetNull(result);
            }
            else result = member.ReadInto(result, property.Value, location, run);
        }
        return result;
    }

    /// <summary>Writes only the members that are set, so a round trip keeps presence.</summary>
    public static void WriteJson<T>(Utf8JsonWriter writer, T settings) where T : class, ISettings<T>
    {
        writer.WriteStartObject();
        foreach (var member in T.Members)
        {
            if (!member.OnWire || !member.IsSet(settings)) continue;
            writer.WritePropertyName(member.Name);
            member.Write(settings, writer);
        }
        writer.WriteEndObject();
    }

    /// <summary>Returns the settings as a JSON object holding only the set members.</summary>
    public static JsonElement ToJson<T>(T settings) where T : class, ISettings<T>
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) WriteJson(writer, settings);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    /// <summary>Describes the wire shape as a JSON schema: camel-case names, run-settable flags, no presence member.</summary>
    public static JsonObject JsonSchema<T>() where T : class, ISettings<T>
    {
        var properties = new JsonObject();
        foreach (var member in T.Members) if (member.OnWire) properties[member.Name] = member.SchemaWithFlags();
        return new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
    }

    /// <summary>Describes a whole value's wire shape: camel-case members, no run flags (a run never sets a member inside it).</summary>
    internal static JsonObject ValueSchema<T>() where T : class, ISettings<T>
    {
        var properties = new JsonObject();
        foreach (var member in T.Members) if (member.OnWire) properties[member.Name] = member.PlainSchema();
        return new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
    }

    /// <summary>
    /// Describes a settings type to a schema exporter: its schema and, for each whole-value member, the nested record type so the
    /// exporter can name it. Uses the generated table only.
    /// </summary>
    public static SettingsDescription Describe<T>() where T : class, ISettings<T> => Describe<T>(JsonSchema<T>());

    /// <summary>Describes a <see cref="SettingsValueAttribute"/> record: like <see cref="Describe{T}()"/> without the run flags.</summary>
    public static SettingsDescription DescribeValue<T>() where T : class, ISettings<T> => Describe<T>(ValueSchema<T>());

    private static SettingsDescription Describe<T>(JsonObject schema) where T : class, ISettings<T>
    {
        var whole = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var member in T.Members) member.CollectWholeValues("", whole);   // a group is described in place, run flags and all; the whole values inside it are keyed by dotted path
        return new SettingsDescription(typeof(T), schema, whole);
    }

    /// <summary>Value equality that treats an unset member as equal only to another unset member.</summary>
    public static bool AreEqual<T>(T? a, T? b) where T : class, ISettings<T>
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        foreach (var member in T.Members)
        {
            var set = member.IsSet(a);
            if (set != member.IsSet(b)) return false;
            if (set && !member.ValueEquals(a, b)) return false;
        }
        return true;
    }

    /// <summary>Hash code consistent with <see cref="AreEqual{T}"/>.</summary>
    public static int Hash<T>(T settings) where T : class, ISettings<T>
    {
        var hash = new HashCode();
        foreach (var member in T.Members)
        {
            var set = member.IsSet(settings);
            hash.Add(set);
            if (set) hash.Add(member.ValueHash(settings));
        }
        return hash.ToHashCode();
    }
}
