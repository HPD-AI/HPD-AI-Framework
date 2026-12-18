using System.Buffers;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent;

/// <summary>One run layer: its settings, the reset pointers it carries and the path used in errors.</summary>
public readonly record struct SettingsLayer<T>(T Value, ImmutableArray<string> Resets = default, string Path = "run") where T : class;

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
        foreach (var entry in T.Members) if (string.Equals(entry.Name, member, StringComparison.Ordinal)) return entry;
        return null;
    }

    /// <summary>
    /// Layers <paramref name="higher"/> over <paramref name="lower"/>: a member the higher layer sets is combined with the lower
    /// value by its <see cref="Combine"/> rule; a member it leaves unset keeps the lower value and presence.
    /// </summary>
    public static T Layer<T>(T lower, T higher, string path = "settings", string lowerLayer = "the lower layer", string higherLayer = "the higher layer")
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
        foreach (var member in T.Members)
            if (!member.RunSettable && member.IsSet(layer))
                throw Error("override_not_overridable", path + "." + member.Name, $"{path}.{member.Name} cannot be changed for a run.");
    }

    /// <summary>Parses a reset pointer (RFC 6901, relative to this settings object, one camel-case member name) to its entry.</summary>
    public static SettingsMember<T> ParseReset<T>(string? pointer, string path = "run") where T : class, ISettings<T>
    {
        var location = path + ".resets";
        if (string.IsNullOrEmpty(pointer))
            throw Error("override_reset_invalid", location, $"{location}: the root pointer is not a valid reset; name a member.");
        if (pointer[0] != '/')
            throw Error("override_reset_invalid", location, $"{location}: '{pointer}' is not an RFC 6901 pointer.");
        var segment = pointer.Substring(1);
        if (segment.Length == 0 || segment.Contains("//"))
            throw Error("override_reset_invalid", location, $"{location}: '{pointer}' is not a valid non-root RFC 6901 pointer.");
        for (var i = 0; i < segment.Length; i++)
            if (segment[i] == '~' && (i + 1 >= segment.Length || segment[i + 1] is not ('0' or '1')))
                throw Error("override_reset_invalid", location, $"{location}: '{pointer}' is not a valid non-root RFC 6901 pointer.");
        var name = segment.Replace("~1", "/").Replace("~0", "~");
        var member = Find<T>(name);
        if (member is null)
            throw Error("override_reset_unknown", location, $"{location}: '{pointer}' does not name a member of this setting.");
        if (!member.RunSettable)
            throw Error("override_not_overridable", path + "." + member.Name, $"{path}.{member.Name} cannot be changed for a run, so it cannot be reset.");
        return member;
    }

    /// <summary>
    /// The effective settings of a run: the definition layered with each run layer in order. A reset pointer returns its member to
    /// the definition's value (not the library default), undoing the layers beneath. A reset cannot loosen a <see cref="Combine.Narrow"/>
    /// or <see cref="Combine.Subset"/> member a lower run layer changed, and a layer cannot both set and reset a member.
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
                var member = ParseReset<T>(pointer, layer.Path);
                var location = layer.Path + "." + member.Name;
                if (member.IsSet(layer.Value))
                    throw Error("override_reset_conflict", location, $"{location} is both given a value and reset in the same layer.");
                if (member.Combine != Combine.Replace && touched.Contains(member.Name))
                    throw Error("override_narrow_violation", location, $"{location} would drop what {lowerName} set; {layer.Path} cannot reset a member that only tightens.");
                result = member.IsSet(definition) ? member.CopyFrom(result, definition) : member.Clear(result);
                touched.Remove(member.Name);
            }
            result = Layer(result, layer.Value, layer.Path, lowerName, layer.Path);
            foreach (var member in T.Members) if (member.IsSet(layer.Value)) touched.Add(member.Name);
            lowerName = layer.Path;
        }
        return result;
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
            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                if (!member.Nullable) throw Error("override_null_not_allowed", location, $"{location} cannot be null.");
                result = member.SetNull(result);
            }
            else result = member.ReadInto(result, property.Value, location);
        }
        return result;
    }

    /// <summary>Writes only the members that are set, so a round trip keeps presence.</summary>
    public static void WriteJson<T>(Utf8JsonWriter writer, T settings) where T : class, ISettings<T>
    {
        writer.WriteStartObject();
        foreach (var member in T.Members)
        {
            if (!member.IsSet(settings)) continue;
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
        foreach (var member in T.Members) properties[member.Name] = member.SchemaWithFlags();
        return new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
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
