using System.Collections.Immutable;

namespace HPD.Agent;

/// <summary>
/// The keyed store a definition, a run and sub-agent defaults keep for setting sections declared outside core: one settings record
/// per section name. Immutable, so a copy of its holder shares it safely, and equal when both hold equal records under the same names.
/// </summary>
internal sealed class SettingsEntries : IEquatable<SettingsEntries>
{
    private readonly ImmutableDictionary<string, object> _items;

    private SettingsEntries(ImmutableDictionary<string, object> items) => _items = items;

    /// <summary>Gets the store that holds nothing.</summary>
    internal static SettingsEntries Empty { get; } = new(ImmutableDictionary<string, object>.Empty.WithComparers(StringComparer.Ordinal));

    internal bool IsEmpty => _items.IsEmpty;

    internal bool TryGet(string name, out object value) => _items.TryGetValue(name, out value!);

    internal bool Contains(string name) => _items.ContainsKey(name);

    internal SettingsEntries With(string name, object value) => new(_items.SetItem(name, value));

    internal SettingsEntries Without(string name) => _items.ContainsKey(name) ? new(_items.Remove(name)) : this;

    /// <summary>Gets the entries in name order, so a written document does not depend on insertion order.</summary>
    internal IEnumerable<KeyValuePair<string, object>> Ordered() => _items.OrderBy(static pair => pair.Key, StringComparer.Ordinal);

    internal SettingsEntries Map(Func<string, object, object> map)
    {
        var builder = _items.ToBuilder();
        foreach (var pair in _items) builder[pair.Key] = map(pair.Key, pair.Value);
        return new(builder.ToImmutable());
    }

    public bool Equals(SettingsEntries? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || other._items.Count != _items.Count) return false;
        foreach (var pair in _items)
            if (!other._items.TryGetValue(pair.Key, out var value) || !pair.Value.Equals(value)) return false;
        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as SettingsEntries);

    public override int GetHashCode()
    {
        var hash = 0;
        foreach (var pair in _items) hash ^= HashCode.Combine(pair.Key, pair.Value);
        return hash;
    }
}
