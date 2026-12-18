using System.Collections;
using System.Text.Json;

namespace HPD.Agent;

/// <summary>
/// Not for direct use: the JSON contract needs this type to be visible. The JSON extension-data view of a holder's <see cref="SettingsEntries"/>. System.Text.Json hands every member it cannot map to a core
/// property to this dictionary; each one is read at once by the registered section of that name, strictly, so an unknown section or a bad
/// member is an error with its path and nothing is kept as untyped data. Writing enumerates the held records through their own writers.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed class ExtensionSettingsJson : IDictionary<string, JsonElement>
{
    private readonly Func<SettingsEntries>? _get;
    private readonly Action<SettingsEntries>? _set;
    private readonly bool _run;

    /// <summary>Required by the JSON contract; the holder's accessor always supplies an attached view.</summary>
    public ExtensionSettingsJson() { }

    internal ExtensionSettingsJson(Func<SettingsEntries> get, Action<SettingsEntries> set, bool run) { _get = get; _set = set; _run = run; }

    private SettingsEntries Entries => _get?.Invoke() ?? SettingsEntries.Empty;

    public JsonElement this[string key]
    {
        get => Entries.TryGet(key, out var value) ? ExtensionSections.Get(key).Write(value) : throw new KeyNotFoundException(key);
        set => Read(key, value);
    }

    private void Read(string key, JsonElement json)
    {
        if (_set is null) throw new InvalidOperationException("This view is not attached to a configuration.");
        var section = ExtensionSections.TryGet(key)
            ?? throw new JsonException($"The JSON property '{key}' could not be mapped: unknown section '{key}'; no loaded library registers a setting section with that name.");
        if (_run && !section.RunSettable)
            throw Settings.Error("override_section_not_run_settable", key, $"{key}: this section has no member a run may change, so it cannot appear in a run.");
        if (Entries.Contains(key))
            throw Settings.Error("override_duplicate_member", key, $"{key} is given more than once.");
        _set(Entries.With(key, section.Read(json, _run)));
    }

    public ICollection<string> Keys => Entries.Ordered().Select(static pair => pair.Key).ToArray();
    public ICollection<JsonElement> Values => Entries.Ordered().Select(static pair => ExtensionSections.Get(pair.Key).Write(pair.Value)).ToArray();
    public int Count => Entries.Ordered().Count();
    public bool IsReadOnly => false;
    public void Add(string key, JsonElement value) => Read(key, value);
    public void Add(KeyValuePair<string, JsonElement> item) => Read(item.Key, item.Value);
    public void Clear() => throw new NotSupportedException();
    public bool Contains(KeyValuePair<string, JsonElement> item) => false;
    public bool ContainsKey(string key) => Entries.Contains(key);
    public void CopyTo(KeyValuePair<string, JsonElement>[] array, int arrayIndex)
    {
        foreach (var pair in this) array[arrayIndex++] = pair;
    }

    public IEnumerator<KeyValuePair<string, JsonElement>> GetEnumerator()
    {
        foreach (var pair in Entries.Ordered())
            yield return new(pair.Key, ExtensionSections.Get(pair.Key).Write(pair.Value));
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public bool Remove(string key) => throw new NotSupportedException();
    public bool Remove(KeyValuePair<string, JsonElement> item) => throw new NotSupportedException();

    public bool TryGetValue(string key, out JsonElement value)
    {
        if (Entries.TryGet(key, out var held)) { value = ExtensionSections.Get(key).Write(held); return true; }
        value = default;
        return false;
    }
}
