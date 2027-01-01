namespace HPD.Environment.Runtime;

using System.Collections;
using HPD.Environment.Contracts;

/// <summary>Named definitions, filled where the environment is created: <c>Folders = { ["docs"] = "./docs" }</c>.</summary>
public sealed class EnvironmentParts<TDefinition> : IEnumerable<KeyValuePair<string, TDefinition>>
    where TDefinition : EnvironmentPartDefinition
{
    private readonly Dictionary<string, TDefinition> _parts = new(StringComparer.Ordinal);
    private readonly Action<string, TDefinition> _check;
    private bool _closed;

    internal EnvironmentParts(Action<string, TDefinition> check) => _check = check;

    public int Count => _parts.Count;

    public TDefinition this[string name]
    {
        get => _parts[name];
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (_closed)
                throw new InvalidOperationException("The environment is in use; its declared parts can no longer change.");
            _check(EnvironmentPartNames.Validate(name), value);
            _parts[name] = value;
        }
    }

    /// <summary>Takes a part out again, such as one the environment came with. Returns whether it was there.</summary>
    public bool Remove(string name)
    {
        if (_closed)
            throw new InvalidOperationException("The environment is in use; its declared parts can no longer change.");
        return _parts.Remove(name);
    }

    public IEnumerator<KeyValuePair<string, TDefinition>> GetEnumerator() => _parts.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal IReadOnlyDictionary<string, TDefinition> Close()
    {
        _closed = true;
        return _parts;
    }

    internal void AddUnchecked(string name, TDefinition definition) => _parts.Add(name, definition);
}
