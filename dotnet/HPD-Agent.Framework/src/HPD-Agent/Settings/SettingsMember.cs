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

    /// <summary>Gets whether a run may set the member only in code (<see cref="RunConfigAttribute.CodeOnly"/>).</summary>
    public bool CodeOnly { get; private set; }

    /// <summary>Marks the member as one a run may set only in code. For generated tables.</summary>
    public SettingsMember<T> OnlyInCode()
    {
        CodeOnly = true;
        return this;
    }

    /// <summary>Gets the rule that combines a run's value with the value beneath it.</summary>
    public Combine Combine { get; }

    /// <summary>Gets whether explicit <c>null</c> is a valid value.</summary>
    public bool Nullable { get; }

    /// <summary>
    /// Gets whether the member is part of the wire format. A <see cref="ProcessLocalAttribute"/> member is tracked and layered but is never read,
    /// written, described in the schema or named by a reset pointer.
    /// </summary>
    public virtual bool OnWire => true;

    /// <summary>
    /// Gets the nested record type when the member holds a whole value (a <see cref="SettingsValueAttribute"/> record or a JSON value) or a nested
    /// settings group; otherwise null. A schema exporter uses it to name the nested schema.
    /// </summary>
    public abstract Type? WholeValueType { get; }

    /// <summary>
    /// Gets whether the member is a nested settings group: a member whose type is itself an <see cref="AgentConfigAttribute"/> record. A group
    /// is layered member by member with its own <see cref="Combine"/> rules, and is run-settable when any member inside it is.
    /// </summary>
    public virtual bool IsGroup => false;

    /// <summary>
    /// Gets whether the member is off the wire but travels with a portable definition (see <see cref="ProcessLocalAttribute.OutOfBand"/>); such a member is
    /// not described or refused as process-local.
    /// </summary>
    public virtual bool OutOfBand => false;

    /// <summary>Returns whether the member has been set (a value or explicit null) on the instance.</summary>
    public abstract bool IsSet(T settings);

    /// <summary>Carries an off-wire member that <paramref name="source"/> sets to <paramref name="target"/>, as a copy through JSON drops it; a nested group is carried member by member.</summary>
    internal virtual T CopyOffWire(T target, T source) => target;

    /// <summary>Returns <paramref name="value"/> without the process-local members it sets (an out-of-band member stays); a nested group is cleared member by member.</summary>
    internal virtual T ClearProcessLocal(T value) => value;

    /// <summary>Adds each process-local member <paramref name="value"/> sets, by wire path; a nested group contributes the ones inside it.</summary>
    internal virtual void CollectProcessLocal(T value, string prefix, ICollection<ProcessLocalValue> into) { }

    /// <summary>Adds each member <paramref name="value"/> sets that a run may set only in code, by wire path.</summary>
    internal virtual void CollectCodeOnly(T value, string prefix, ICollection<ProcessLocalValue> into)
    {
        if (CodeOnly && IsSet(value)) into.Add(new ProcessLocalValue(prefix + Name, PropertyName, null));
    }

    internal abstract T Clear(T target);
    internal abstract T CopyFrom(T target, T source);
    internal abstract T SetNull(T target);
    internal abstract T Merge(T lower, T higher, string path, string lowerLayer, string higherLayer);
    internal abstract T ReadInto(T target, JsonElement json, string path, bool run);
    internal abstract void Write(T settings, Utf8JsonWriter writer);
    internal abstract bool ValueEquals(T a, T b);
    internal abstract int ValueHash(T settings);
    internal abstract JsonObject Schema();

    /// <summary>Adds the whole-value records this member holds, keyed by dotted wire path; a nested group contributes the ones inside it.</summary>
    internal virtual void CollectWholeValues(string prefix, IDictionary<string, Type> into)
    {
        if (OnWire && !IsGroup && WholeValueType is { } type) into[prefix + Name] = type;
    }

    // Path-addressed operations. A reset pointer names a member by wire names ("turn", "completeSilence"); a leaf member answers only for the
    // last segment, a group descends. segments[index] is this member's own name.
    internal virtual ResetCheck CheckReset(string[] segments, int index, out string leafPath)
    {
        leafPath = Name;
        if (index != segments.Length - 1) return ResetCheck.Unknown;
        return RunSettable ? ResetCheck.Ok : ResetCheck.NotRunSettable;
    }

    internal virtual bool AnySetAt(T layer, string[] segments, int index) => IsSet(layer);

    internal virtual T ResetAt(T result, T definition, string[] segments, int index)
        => IsSet(definition) ? CopyFrom(result, definition) : Clear(result);

    internal virtual T ClearAt(T value, string[] segments, int index) => Clear(value);

    internal virtual void CollectSet(T value, string prefix, ICollection<string> into)
    {
        if (OnWire && IsSet(value)) into.Add(prefix + Name);
    }

    internal virtual void CollectLeaves(string prefix, ICollection<SettingsLeaf> into)
    {
        if (OnWire) into.Add(new SettingsLeaf(prefix + Name, Combine != Combine.Replace, RunSettable));
    }

    internal virtual void ValidateRun(T layer, string path)
    {
        if (!RunSettable && IsSet(layer))
            throw Settings.Error("override_not_overridable", path + "." + Name, $"{path}.{Name} cannot be changed for a run.");
    }

    internal JsonObject PlainSchema()
    {
        var schema = Schema();
        if (Nullable) MakeNullable(schema);
        return schema;
    }

    internal JsonObject SchemaWithFlags()
    {
        var schema = PlainSchema();
        // The schema describes documents, and a document cannot set for a run what only code may.
        var runSettable = RunSettable && !CodeOnly;
        schema["x-runSettable"] = runSettable;
        if (runSettable && !IsGroup) schema["x-combine"] = JsonNamingPolicy.CamelCase.ConvertName(Combine.ToString());
        return schema;
    }

    private static void MakeNullable(JsonObject schema)
    {
        if (schema["type"] is JsonValue type && type.TryGetValue<string>(out var name)) schema["type"] = new JsonArray(name, "null");
        if (schema["enum"] is JsonArray values) values.Add(null);
    }
}

/// <summary>The outcome of checking where a reset pointer lands.</summary>
internal enum ResetCheck { Ok, Unknown, NotRunSettable }

/// <summary>One leaf member of a settings type (nested groups flattened): its dotted wire path, whether its rule only tightens, and whether a run may set it.</summary>
internal readonly record struct SettingsLeaf(string Path, bool Tightens, bool RunSettable);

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
            combine == Combine.Replace ? null : ListRule<T, U>(combine, get, isSet),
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

    /// <summary>An entry combined by <see cref="Combine.Limit"/>; <paramref name="lesser"/> gets the lower value, the higher value and the path.</summary>
    public static SettingsMember<T> Limit<T, V>(string name, string property, bool run, ulong bit,
        Func<T, V> get, Func<T, V, T> set, Func<T, T> clear, Func<T, bool> isSet, SettingsCodec<V> codec, Func<V, V, string, V> lesser) where T : class
        => new TypedMember<T, V>(name, property, run, Combine.Limit, true, get, set, clear, isSet, codec, null, lesser: lesser);

    private static Action<T, T, string, string, string> ListRule<T, U>(Combine combine, Func<T, ImmutableArray<U>> get, Func<T, bool> isSet) where T : class
        => (lower, higher, path, lowerLayer, higherLayer) =>
        {
            // A Subset member that no lower layer set is unrestricted, so the higher list is accepted as it is and becomes the bound for
            // the layers above it. An allow list that was set empty is set, and allows nothing.
            if (combine == Combine.Subset && !isSet(lower)) return;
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

    /// <summary>
    /// An entry for a <see cref="ProcessLocalAttribute"/> member: a live object or out-of-band payload of any type that is tracked and combined
    /// by replacement but is not part of the wire format.
    /// </summary>
    public static SettingsMember<T> ProcessLocal<T, V>(string name, string property, bool run, ulong bit, bool nullable,
        Func<T, V> get, Func<T, V, T> set, Func<T, T> clear, Func<T, bool> isSet, bool outOfBand = false) where T : class
        => new ProcessLocalMember<T, V>(name, property, run, nullable, get, set, clear, isSet, outOfBand);

    /// <summary>A nested settings group (an <see cref="AgentConfigAttribute"/> record held by a member), layered member by member.</summary>
    public static SettingsMember<T> Group<T, G>(string name, string property, bool run, Func<T, G> get, Func<T, G, T> set)
        where T : class where G : class, ISettings<G>, new()
        => new GroupMember<T, G>(name, property, run, get, set);

    /// <summary>A nullable <see cref="ImmutableDictionary{TKey, TValue}"/> of names to scalar values, combined by replacement.</summary>
    public static SettingsMember<T> Map<T, V>(string name, string property, bool run, ulong bit, Func<T, ImmutableDictionary<string, V>?> get,
        Func<T, ImmutableDictionary<string, V>?, T> set, Func<T, T> clear, Func<T, bool> isSet, SettingsCodec<V> value) where T : class
        => new TypedMember<T, ImmutableDictionary<string, V>?>(name, property, run, Combine.Replace, true, get, set, clear, isSet, SettingsCodecs.Map(value), null,
            (x, y) => MapEquals(x, y),
            x => { if (x is null) return 0; var hash = 0; foreach (var pair in x) hash ^= HashCode.Combine(pair.Key, pair.Value); return hash; });

    /// <summary>A nullable <see cref="ImmutableDictionary{TKey, TValue}"/> of string to object entry combined by replacement.</summary>
    public static SettingsMember<T> ObjectMap<T>(string name, string property, bool run, ulong bit, Func<T, ImmutableDictionary<string, object>?> get,
        Func<T, ImmutableDictionary<string, object>?, T> set, Func<T, T> clear, Func<T, bool> isSet) where T : class
        => new TypedMember<T, ImmutableDictionary<string, object>?>(name, property, run, Combine.Replace, true, get, set, clear, isSet, SettingsCodecs.ObjectMap, null,
            (x, y) => ObjectMapEquals(x, y),
            x => { if (x is null) return 0; var hash = 0; foreach (var pair in x) hash ^= HashCode.Combine(pair.Key, pair.Value); return hash; });

    private static bool ObjectMapEquals(ImmutableDictionary<string, object>? x, ImmutableDictionary<string, object>? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null || x.Count != y.Count) return false;
        foreach (var pair in x)
            if (!y.TryGetValue(pair.Key, out var other) || !Equals(pair.Value, other)) return false;
        return true;
    }

    private static bool MapEquals<V>(ImmutableDictionary<string, V>? x, ImmutableDictionary<string, V>? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null || x.Count != y.Count) return false;
        foreach (var pair in x)
            if (!y.TryGetValue(pair.Key, out var other) || !EqualityComparer<V>.Default.Equals(pair.Value, other)) return false;
        return true;
    }

    internal static ImmutableArray<U> Items<U>(ImmutableArray<U> value) => value.IsDefault ? ImmutableArray<U>.Empty : value;

    private sealed class GroupMember<T, G> : SettingsMember<T> where T : class where G : class, ISettings<G>, new()
    {
        private readonly Func<T, G> _get; private readonly Func<T, G, T> _set;

        public GroupMember(string name, string property, bool run, Func<T, G> get, Func<T, G, T> set)
            : base(name, property, run, Combine.Replace, false) { _get = get; _set = set; }

        public override Type? WholeValueType => typeof(G);
        public override bool IsGroup => true;
        public override bool IsSet(T settings) => Settings.AnySet(_get(settings));
        internal override T Clear(T target) => _set(target, new G());
        internal override T CopyFrom(T target, T source) => _set(target, _get(source));
        internal override T SetNull(T target) => throw new InvalidOperationException($"{Name} is a settings group and cannot be null.");
        internal override T Merge(T lower, T higher, string path, string lowerLayer, string higherLayer)
            => _set(lower, Settings.Layer(_get(lower), _get(higher), path, lowerLayer, higherLayer));
        internal override T ReadInto(T target, JsonElement json, string path, bool run) => _set(target, Settings.FromJson<G>(json, path, run));
        internal override void Write(T settings, Utf8JsonWriter writer) => Settings.WriteJson(writer, _get(settings));
        internal override bool ValueEquals(T a, T b) => Settings.AreEqual(_get(a), _get(b));
        internal override int ValueHash(T settings) => Settings.Hash(_get(settings));
        internal override JsonObject Schema() => Settings.JsonSchema<G>();

        internal override ResetCheck CheckReset(string[] segments, int index, out string leafPath)
        {
            leafPath = Name;
            if (index == segments.Length - 1) return RunSettable ? ResetCheck.Ok : ResetCheck.NotRunSettable;
            var child = Settings.Find<G>(segments[index + 1]);
            if (child is null) return ResetCheck.Unknown;
            var check = child.CheckReset(segments, index + 1, out var inner);
            leafPath = Name + "." + inner;
            return check;
        }

        internal override bool AnySetAt(T layer, string[] segments, int index)
            => index == segments.Length - 1 ? IsSet(layer) : Settings.Find<G>(segments[index + 1])?.AnySetAt(_get(layer), segments, index + 1) ?? false;

        internal override T ResetAt(T result, T definition, string[] segments, int index)
            => index == segments.Length - 1
                ? _set(result, _get(definition))
                : _set(result, Settings.Find<G>(segments[index + 1])!.ResetAt(_get(result), _get(definition), segments, index + 1));

        internal override T ClearAt(T value, string[] segments, int index)
            => index == segments.Length - 1
                ? _set(value, new G())
                : _set(value, Settings.Find<G>(segments[index + 1])!.ClearAt(_get(value), segments, index + 1));

        internal override void CollectWholeValues(string prefix, IDictionary<string, Type> into)
        {
            foreach (var member in G.Members) member.CollectWholeValues(prefix + Name + ".", into);
        }

        internal override void CollectSet(T value, string prefix, ICollection<string> into)
        {
            foreach (var member in G.Members) member.CollectSet(_get(value), prefix + Name + ".", into);
        }

        internal override T CopyOffWire(T target, T source) => _set(target, Settings.CopyOffWire(_get(target), _get(source)));
        internal override T ClearProcessLocal(T value) => _set(value, Settings.ClearProcessLocal(_get(value)));
        internal override void CollectProcessLocal(T value, string prefix, ICollection<ProcessLocalValue> into)
        {
            foreach (var member in G.Members) member.CollectProcessLocal(_get(value), prefix + Name + ".", into);
        }

        internal override void CollectCodeOnly(T value, string prefix, ICollection<ProcessLocalValue> into)
        {
            foreach (var member in G.Members) member.CollectCodeOnly(_get(value), prefix + Name + ".", into);
        }

        internal override void CollectLeaves(string prefix, ICollection<SettingsLeaf> into)
        {
            foreach (var member in G.Members) member.CollectLeaves(prefix + Name + ".", into);
        }

        internal override void ValidateRun(T layer, string path) => Settings.ValidateRun(_get(layer), path + "." + Name);
    }

    private sealed class ProcessLocalMember<T, V> : SettingsMember<T> where T : class
    {
        private readonly Func<T, V> _get; private readonly Func<T, V, T> _set; private readonly Func<T, T> _clear; private readonly Func<T, bool> _isSet;

        private readonly bool _outOfBand;

        public ProcessLocalMember(string name, string property, bool run, bool nullable, Func<T, V> get, Func<T, V, T> set, Func<T, T> clear, Func<T, bool> isSet, bool outOfBand)
            : base(name, property, run, Combine.Replace, nullable)
        { _get = get; _set = set; _clear = clear; _isSet = isSet; _outOfBand = outOfBand; }

        public override bool OutOfBand => _outOfBand;
        internal override T CopyOffWire(T target, T source) => _isSet(source) ? _set(target, _get(source)) : target;
        internal override T ClearProcessLocal(T value) => !_outOfBand && _isSet(value) ? _clear(value) : value;
        internal override void CollectProcessLocal(T value, string prefix, ICollection<ProcessLocalValue> into)
        {
            if (!_outOfBand && _isSet(value)) into.Add(new ProcessLocalValue(prefix + Name, PropertyName, _get(value)));
        }

        public override Type? WholeValueType => null;
        public override bool OnWire => false;
        public override bool IsSet(T settings) => _isSet(settings);
        internal override T Clear(T target) => _clear(target);
        internal override T CopyFrom(T target, T source) => _set(target, _get(source));
        internal override T SetNull(T target) => _set(target, default!);
        internal override T Merge(T lower, T higher, string path, string lowerLayer, string higherLayer) => _set(lower, _get(higher));
        internal override T ReadInto(T target, JsonElement json, string path, bool run)
            => throw Settings.Error("override_unknown_member", path, $"{path} is not a known setting; it is set in code and is not part of the wire format.");
        internal override void Write(T settings, Utf8JsonWriter writer) { }
        internal override bool ValueEquals(T a, T b) => EqualityComparer<V>.Default.Equals(_get(a), _get(b));
        internal override int ValueHash(T settings) => _get(settings) is { } value ? EqualityComparer<V>.Default.GetHashCode(value) : 0;
        internal override JsonObject Schema() => new();
        internal override ResetCheck CheckReset(string[] segments, int index, out string leafPath) { leafPath = Name; return ResetCheck.Unknown; }
    }

    private sealed class TypedMember<T, V> : SettingsMember<T> where T : class
    {
        private readonly Func<T, V> _get; private readonly Func<T, V, T> _set; private readonly Func<T, T> _clear; private readonly Func<T, bool> _isSet;
        private readonly SettingsCodec<V> _codec; private readonly Action<T, T, string, string, string>? _rule;
        private readonly Func<V, V, bool> _equals; private readonly Func<V, int> _hash; private readonly Func<V, V, string, V>? _lesser;

        public TypedMember(string name, string property, bool run, Combine combine, bool nullable, Func<T, V> get, Func<T, V, T> set,
            Func<T, T> clear, Func<T, bool> isSet, SettingsCodec<V> codec, Action<T, T, string, string, string>? rule,
            Func<V, V, bool>? equals = null, Func<V, int>? hash = null, Func<V, V, string, V>? lesser = null)
            : base(name, property, run, combine, nullable)
        {
            _lesser = lesser;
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
            return _set(lower, _lesser is null ? _get(higher) : _lesser(_get(lower), _get(higher), path));
        }
        internal override T ReadInto(T target, JsonElement json, string path, bool run) => _set(target, _codec.Read(json, path));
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

/// <summary>A process-local member a settings value sets: its wire-style path, its C# name, and the live value.</summary>
internal readonly record struct ProcessLocalValue(string Path, string Member, object? Value);
