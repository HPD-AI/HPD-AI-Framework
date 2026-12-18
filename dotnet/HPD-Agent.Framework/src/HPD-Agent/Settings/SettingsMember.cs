using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HPD.Agent;

/// <summary>
/// One entry of a settings type's generated <c>Members</c> table: the member's wire name, combine rule, presence test and typed
/// accessors. The runtime (layering, resets, JSON, schema) walks these entries; it never uses reflection.
/// </summary>
public abstract class SettingsMember<T> where T : class
{
    internal SettingsMember(string name, string propertyName, bool runSettable, Combine combine, bool nullable)
    {
        Name = name; PropertyName = propertyName; RunSettable = runSettable; Combine = combine; Nullable = nullable;
    }

    /// <summary>Gets the camel-case wire name.</summary>
    public string Name { get; }

    /// <summary>Gets the C# property name.</summary>
    public string PropertyName { get; }

    /// <summary>Gets whether a run may set the member (it carries <c>[RunConfig]</c>).</summary>
    public bool RunSettable { get; }

    /// <summary>Gets the rule that combines a run's value with the value beneath it.</summary>
    public Combine Combine { get; }

    /// <summary>Gets whether explicit <c>null</c> is a valid value.</summary>
    public bool Nullable { get; }

    /// <summary>Gets the nested record type when the member holds a whole value (a <see cref="SettingsValueAttribute"/> record); otherwise null.</summary>
    public abstract Type? WholeValueType { get; }

    /// <summary>Returns whether the member has been set (a value or explicit null) on the instance.</summary>
    public abstract bool IsSet(T settings);

    internal abstract T Clear(T target);
    internal abstract T CopyFrom(T target, T source);
    internal abstract T SetNull(T target);
    internal abstract T Merge(T lower, T higher, string path, string lowerLayer, string higherLayer);
    internal abstract T ReadInto(T target, JsonElement json, string path);
    internal abstract void Write(T settings, Utf8JsonWriter writer);
    internal abstract bool ValueEquals(T a, T b);
    internal abstract int ValueHash(T settings);
    internal abstract JsonObject Schema();

    internal JsonObject PlainSchema()
    {
        var schema = Schema();
        if (Nullable) MakeNullable(schema);
        return schema;
    }

    internal JsonObject SchemaWithFlags()
    {
        var schema = PlainSchema();
        schema["x-runSettable"] = RunSettable;
        if (RunSettable) schema["x-combine"] = JsonNamingPolicy.CamelCase.ConvertName(Combine.ToString());
        return schema;
    }

    private static void MakeNullable(JsonObject schema)
    {
        if (schema["type"] is JsonValue type && type.TryGetValue<string>(out var name)) schema["type"] = new JsonArray(name, "null");
        if (schema["enum"] is JsonArray values) values.Add(null);
    }
}

/// <summary>Creates the typed entries the generator emits.</summary>
public static class SettingsMember
{
    /// <summary>An entry combined by replacement.</summary>
    public static SettingsMember<T> Value<T, V>(string name, string property, bool run, ulong bit, bool nullable,
        Func<T, V> get, Func<T, V, T> set, Func<T, T> clear, Func<T, bool> isSet, SettingsCodec<V> codec) where T : class
        => new TypedMember<T, V>(name, property, run, Combine.Replace, nullable, get, set, clear, isSet, codec, null);

    /// <summary>An <see cref="ImmutableArray{T}"/> entry combined by replacement, narrowing or subsetting.</summary>
    public static SettingsMember<T> List<T, U>(string name, string property, bool run, Combine combine, ulong bit,
        Func<T, ImmutableArray<U>> get, Func<T, ImmutableArray<U>, T> set, Func<T, T> clear, Func<T, bool> isSet, SettingsCodec<U> item) where T : class
        => new TypedMember<T, ImmutableArray<U>>(name, property, run, combine, false, get, set, clear, isSet, SettingsCodecs.List(item),
            combine == Combine.Replace ? null : ListRule<T, U>(combine, get),
            (x, y) => Items(x).SequenceEqual(Items(y)),
            x => { var hash = new HashCode(); foreach (var item in Items(x)) hash.Add(item); return hash.ToHashCode(); });

    /// <summary>A non-nullable enum entry; <see cref="Combine.Narrow"/> compares by declaration order (loosest to strictest).</summary>
    public static SettingsMember<T> Enum<T, E>(string name, string property, bool run, Combine combine, ulong bit,
        Func<T, E> get, Func<T, E, T> set, Func<T, T> clear, Func<T, bool> isSet) where T : class where E : struct, Enum
        => new TypedMember<T, E>(name, property, run, combine, false, get, set, clear, isSet, SettingsCodecs.Enum<E>(),
            combine == Combine.Replace ? null : (lower, higher, path, lowerLayer, higherLayer) =>
            {
                var before = get(lower); var after = get(higher);
                if (Comparer<E>.Default.Compare(after, before) < 0)
                    throw Settings.Error("override_narrow_violation", path, $"{path} would drop \"{before}\" set by {lowerLayer}; {higherLayer} must keep it.");
            });

    private static Action<T, T, string, string, string> ListRule<T, U>(Combine combine, Func<T, ImmutableArray<U>> get) where T : class
        => (lower, higher, path, lowerLayer, higherLayer) =>
        {
            var low = Items(get(lower)); var high = Items(get(higher));
            if (combine == Combine.Narrow)
            {
                foreach (var item in low)
                    if (!high.Contains(item))
                        throw Settings.Error("override_narrow_violation", path, $"{path} would drop \"{item}\" set by {lowerLayer}; {higherLayer} must keep it.");
            }
            else
            {
                foreach (var item in high)
                    if (!low.Contains(item))
                        throw Settings.Error("override_subset_violation", path, $"{path} would add \"{item}\", which {lowerLayer} does not allow; {higherLayer} cannot add it.");
            }
        };

    internal static ImmutableArray<U> Items<U>(ImmutableArray<U> value) => value.IsDefault ? ImmutableArray<U>.Empty : value;

    private sealed class TypedMember<T, V> : SettingsMember<T> where T : class
    {
        private readonly Func<T, V> _get; private readonly Func<T, V, T> _set; private readonly Func<T, T> _clear; private readonly Func<T, bool> _isSet;
        private readonly SettingsCodec<V> _codec; private readonly Action<T, T, string, string, string>? _rule;
        private readonly Func<V, V, bool> _equals; private readonly Func<V, int> _hash;

        public TypedMember(string name, string property, bool run, Combine combine, bool nullable, Func<T, V> get, Func<T, V, T> set,
            Func<T, T> clear, Func<T, bool> isSet, SettingsCodec<V> codec, Action<T, T, string, string, string>? rule,
            Func<V, V, bool>? equals = null, Func<V, int>? hash = null)
            : base(name, property, run, combine, nullable)
        {
            _get = get; _set = set; _clear = clear; _isSet = isSet; _codec = codec; _rule = rule;
            _equals = equals ?? EqualityComparer<V>.Default.Equals;
            _hash = hash ?? (x => x is null ? 0 : EqualityComparer<V>.Default.GetHashCode(x));
        }

        public override Type? WholeValueType => _codec.WholeValueType;
        public override bool IsSet(T settings) => _isSet(settings);
        internal override T Clear(T target) => _clear(target);
        internal override T CopyFrom(T target, T source) => _set(target, _get(source));
        internal override T SetNull(T target) => _set(target, default!);
        internal override T Merge(T lower, T higher, string path, string lowerLayer, string higherLayer)
        {
            _rule?.Invoke(lower, higher, path, lowerLayer, higherLayer);
            return _set(lower, _get(higher));
        }
        internal override T ReadInto(T target, JsonElement json, string path) => _set(target, _codec.Read(json, path));
        internal override void Write(T settings, Utf8JsonWriter writer)
        {
            var value = _get(settings);
            if (value is null) writer.WriteNullValue(); else _codec.Write(writer, value);
        }
        internal override bool ValueEquals(T a, T b) => _equals(_get(a), _get(b));
        internal override int ValueHash(T settings) => _hash(_get(settings));
        internal override JsonObject Schema() => _codec.Schema();
    }
}
